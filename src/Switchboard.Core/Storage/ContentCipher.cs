using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Switchboard.Storage;

/// <summary>
/// Encrypts message content at rest with AES-256-GCM. Every value gets a fresh random 96-bit nonce and is stored as
/// <c>enc1:&lt;key id&gt;:&lt;base64(nonce | ciphertext | tag)&gt;</c>, so encrypted and plain values can live side by side
/// in the same column and a value names the key that sealed it. The key id is derived from the key itself (the first
/// four bytes of its SHA-256, in hex), which keeps configuration down to the keys alone.
/// </summary>
/// <remarks>
/// A cipher without a current key only decrypts: that is how encryption is turned off again, by keeping the old key
/// as a previous key until every row has been rewritten in plain text.
/// <para>Plain content that happens to begin like a sealed value (anyone who can post to a source can send
/// <c>enc1:...</c>) is stored behind an <c>enc0:</c> marker, so it is never read as ciphertext.</para>
/// </remarks>
public sealed partial class ContentCipher
{
    public const string Prefix = "enc1:";
    public const string PlainPrefix = "enc0:";
    public const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[]? _current;
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public ContentCipher(byte[]? currentKey, IEnumerable<byte[]>? previousKeys = null)
    {
        foreach (var key in previousKeys ?? []) Add(key);
        if (currentKey is not null)
        {
            CurrentKeyId = Add(currentKey);
            _current = currentKey;
        }
    }

    /// <summary>Builds a cipher from base64 keys as they appear in configuration. Blank entries are ignored.</summary>
    public static ContentCipher FromBase64(string? currentKey, IEnumerable<string?>? previousKeys = null) =>
        new(string.IsNullOrWhiteSpace(currentKey) ? null : Decode(currentKey, "Key"),
            (previousKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select((k, i) => Decode(k!, $"PreviousKeys:{i}")).ToList());

    /// <summary>Id of the key new values are sealed with; null when this cipher only decrypts.</summary>
    public string? CurrentKeyId { get; }

    /// <summary>True when new content is encrypted.</summary>
    public bool Encrypts => _current is not null;

    public IReadOnlyCollection<string> KeyIds => _keys.Keys;

    public static string KeyId(ReadOnlySpan<byte> key) => Convert.ToHexStringLower(SHA256.HashData(key)[..4]);

    /// <summary>True for a value in the <c>enc1:</c> format (it may still fail to decrypt).</summary>
    public static bool IsEncrypted(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal) && HeaderRegex().IsMatch(value);

    /// <summary>Seals a value with the current key. Without one the value stays plain (see <see cref="EscapePlain"/>).</summary>
    public string Encrypt(string plaintext)
    {
        if (_current is null) return EscapePlain(plaintext);
        var header = Prefix + CurrentKeyId + ":";
        var input = Encoding.UTF8.GetBytes(plaintext);
        var blob = new byte[NonceSize + input.Length + TagSize];
        var nonce = blob.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(_current, TagSize))
            aes.Encrypt(nonce, input, blob.AsSpan(NonceSize, input.Length), blob.AsSpan(NonceSize + input.Length), Encoding.ASCII.GetBytes(header));
        return header + Convert.ToBase64String(blob);
    }

    /// <summary>Opens a sealed value; plain values are returned as they were written.</summary>
    /// <exception cref="ContentDecryptionException">The key is unknown or the value was modified.</exception>
    public string Decrypt(string value)
    {
        if (!IsEncrypted(value)) return UnescapePlain(value);
        var keyId = value.Substring(Prefix.Length, 8);
        if (!_keys.TryGetValue(keyId, out var key))
            throw new ContentDecryptionException($"Stored content is encrypted with key {keyId}, which is not configured. Add that key to Switchboard:Encryption:PreviousKeys.");
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(value[(Prefix.Length + 9)..]);
        }
        catch (FormatException)
        {
            throw new ContentDecryptionException($"Stored content encrypted with key {keyId} is not valid base64: it was modified or truncated.");
        }
        if (blob.Length < NonceSize + TagSize)
            throw new ContentDecryptionException($"Stored content encrypted with key {keyId} is too short: it was modified or truncated.");
        var length = blob.Length - NonceSize - TagSize;
        var output = new byte[length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            // the header is authenticated too, so a value cannot be relabelled with another key id
            aes.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize, length), blob.AsSpan(NonceSize + length), output,
                Encoding.ASCII.GetBytes(value[..(Prefix.Length + 9)]));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new ContentDecryptionException($"Stored content encrypted with key {keyId} failed its integrity check: it was modified or corrupted.");
        }
        return Encoding.UTF8.GetString(output);
    }

    /// <summary>True when a stored value is not in the form this cipher would write now: plain while encryption is on,
    /// sealed with a previous key, or sealed while encryption is being turned off.</summary>
    public bool NeedsRewrite(string value)
    {
        if (!IsEncrypted(value)) return Encrypts;
        return !Encrypts || !string.Equals(value.Substring(Prefix.Length, 8), CurrentKeyId, StringComparison.Ordinal);
    }

    /// <summary>Stores a plain value so that it cannot be mistaken for a sealed one.</summary>
    public static string EscapePlain(string value) =>
        IsEncrypted(value) || value.StartsWith(PlainPrefix, StringComparison.Ordinal) ? PlainPrefix + value : value;

    /// <summary>Reverses <see cref="EscapePlain"/> for a value that is not sealed.</summary>
    public static string UnescapePlain(string value) =>
        value.StartsWith(PlainPrefix, StringComparison.Ordinal) ? value[PlainPrefix.Length..] : value;

    private string Add(byte[] key)
    {
        if (key.Length != KeySize) throw new ArgumentException($"Encryption keys must be {KeySize} bytes.", nameof(key));
        var id = KeyId(key);
        _keys[id] = key;
        return id;
    }

    private static byte[] Decode(string base64, string setting)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"Switchboard:Encryption:{setting} is not valid base64. Generate a key with 'openssl rand -base64 32'.");
        }
        return key.Length == KeySize ? key
            : throw new InvalidOperationException($"Switchboard:Encryption:{setting} must decode to {KeySize} bytes, not {key.Length}. Generate a key with 'openssl rand -base64 32'.");
    }

    [GeneratedRegex("^enc1:[0-9a-f]{8}:")]
    private static partial Regex HeaderRegex();
}

/// <summary>Stored content could not be decrypted: a missing key, or a value that was tampered with.</summary>
public sealed class ContentDecryptionException(string message) : CryptographicException(message);
