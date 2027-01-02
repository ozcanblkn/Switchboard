using System.Text;
using System.Text.Json;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Storage;

/// <summary>What the console lists for an attachment; <see cref="Size"/> counts the bytes a download returns.</summary>
public sealed record AttachmentInfo(string Id, string MimeType, long Size, bool Base64);

/// <summary>
/// Attachments extracted from messages, one folder per message: <c>&lt;root&gt;/&lt;channel&gt;/&lt;message id&gt;/</c> holds
/// an <c>index.json</c> and one <c>&lt;id&gt;.dat</c> per attachment. With a cipher that encrypts, the content is sealed
/// like the message store's content columns; the index (media types and sizes) stays plain.
/// </summary>
public sealed class AttachmentStore(string root, ContentCipher? cipher = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private sealed record Index(DateTimeOffset ReceivedAt, List<Entry> Attachments);

    private sealed record Entry(string Id, string MimeType, long Size, bool Base64, bool Json);

    public string Root { get; } = Path.GetFullPath(root);

    public async Task SaveAsync(string channelId, long messageId, DateTimeOffset receivedAt, IReadOnlyList<ExtractedAttachment> attachments, CancellationToken ct)
    {
        if (attachments.Count == 0) return;
        var dir = Folder(channelId, messageId);
        Directory.CreateDirectory(dir);
        var index = await ReadIndexAsync(dir, ct).ConfigureAwait(false) ?? new Index(receivedAt, []);
        foreach (var a in attachments)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, a.Id + ".dat"), Seal(a.Content), ct).ConfigureAwait(false);
            index.Attachments.RemoveAll(e => e.Id == a.Id);
            index.Attachments.Add(new Entry(a.Id, a.MimeType, Pipeline.Attachments.Decode(a).LongLength, a.Base64, a.Json));
        }
        // the index goes last: an attachment is listed only once its content is on disk
        var temp = Path.Combine(dir, "index.json.tmp");
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(index, Json), ct).ConfigureAwait(false);
        File.Move(temp, Path.Combine(dir, "index.json"), overwrite: true);
    }

    public async Task<IReadOnlyList<AttachmentInfo>> ListAsync(string channelId, long messageId, CancellationToken ct) =>
        await ReadIndexAsync(Folder(channelId, messageId), ct).ConfigureAwait(false) is { } index
            ? [.. index.Attachments.Select(e => new AttachmentInfo(e.Id, e.MimeType, e.Size, e.Base64))]
            : [];

    /// <exception cref="ContentDecryptionException">The attachment was sealed with a key that is not configured.</exception>
    public async Task<ExtractedAttachment?> ReadAsync(string channelId, long messageId, string id, CancellationToken ct)
    {
        if (!Pipeline.Attachments.IsAttachmentId(id)) return null;
        var dir = Folder(channelId, messageId);
        var entry = (await ReadIndexAsync(dir, ct).ConfigureAwait(false))?.Attachments.FirstOrDefault(e => e.Id == id);
        var file = Path.Combine(dir, id + ".dat");
        if (entry is null || !File.Exists(file)) return null;
        return new ExtractedAttachment(id, Open(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)), entry.MimeType, entry.Base64, entry.Json);
    }

    /// <summary>Loads every attachment a text refers to, for <see cref="Pipeline.Attachments.Reinsert"/>.</summary>
    public async Task<IReadOnlyDictionary<string, ExtractedAttachment>> ReadAllAsync(string channelId, long messageId, string text, CancellationToken ct)
    {
        var found = new Dictionary<string, ExtractedAttachment>(StringComparer.Ordinal);
        foreach (var id in Pipeline.Attachments.TokenIds(text))
            if (await ReadAsync(channelId, messageId, id, ct).ConfigureAwait(false) is { } a) found[id] = a;
        return found;
    }

    /// <summary>Gives a reprocessed message its own copy of the attachments its content refers to, so each message
    /// owns what it points at and retention can treat them alike.</summary>
    public async Task<int> CopyAsync(string channelId, long fromMessageId, long toMessageId, DateTimeOffset receivedAt, string text, CancellationToken ct)
    {
        var found = await ReadAllAsync(channelId, fromMessageId, text, ct).ConfigureAwait(false);
        await SaveAsync(channelId, toMessageId, receivedAt, [.. found.Values], ct).ConfigureAwait(false);
        return found.Count;
    }

    /// <summary>Deletes the folders of messages received before <paramref name="olderThan"/> for which
    /// <paramref name="exists"/> is false (the message, or its content, is gone). Asking the store keeps the two in
    /// step: it skips messages that are still queued.</summary>
    public async Task<int> PruneAsync(string channelId, DateTimeOffset olderThan, Func<long, CancellationToken, Task<bool>> exists, CancellationToken ct)
    {
        var channelDir = Path.Combine(Root, channelId);
        if (!ChannelValidator.IsValidId(channelId) || !Directory.Exists(channelDir)) return 0;
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(channelDir))
        {
            if (!long.TryParse(Path.GetFileName(dir), out var messageId)) continue;
            var index = await ReadIndexAsync(dir, ct).ConfigureAwait(false);
            // a folder without an index was left by a crash during the save; it is old once its files are
            var received = index?.ReceivedAt ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir));
            if (received >= olderThan || await exists(messageId, ct).ConfigureAwait(false)) continue;
            Directory.Delete(dir, recursive: true);
            removed++;
        }
        return removed;
    }

    /// <summary>Deletes a removed message's attachments.</summary>
    public void Delete(string channelId, long messageId)
    {
        var dir = Folder(channelId, messageId);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>Rewrites every attachment with the current key, or in plain text when the cipher only decrypts.</summary>
    public async Task<int> ReencryptAsync(CancellationToken ct)
    {
        if (!Directory.Exists(Root)) return 0;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(Root, "*.dat", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var rewritten = Seal(Open(text));
            if (rewritten == text) continue;
            var temp = file + ".tmp";
            await File.WriteAllTextAsync(temp, rewritten, ct).ConfigureAwait(false);
            File.Move(temp, file, overwrite: true);
            count++;
        }
        return count;
    }

    private string Folder(string channelId, long messageId) => ChannelValidator.IsValidId(channelId)
        ? Path.Combine(Root, channelId, messageId.ToString(System.Globalization.CultureInfo.InvariantCulture))
        : throw new ArgumentException($"'{channelId}' is not a valid channel id.", nameof(channelId));

    private static async Task<Index?> ReadIndexAsync(string dir, CancellationToken ct)
    {
        var path = Path.Combine(dir, "index.json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<Index>(await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false), Json);
    }

    private string Seal(string value) => cipher is null ? ContentCipher.EscapePlain(value) : cipher.Encrypt(value);

    private string Open(string value)
    {
        if (cipher is not null) return cipher.Decrypt(value);
        return ContentCipher.IsEncrypted(value)
            ? throw new ContentDecryptionException("The attachment is encrypted but no key is configured. Set Switchboard:Encryption:Key, or list the key under PreviousKeys.")
            : ContentCipher.UnescapePlain(value);
    }
}
