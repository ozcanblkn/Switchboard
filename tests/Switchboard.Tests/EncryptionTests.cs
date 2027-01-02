using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Switchboard.Scripting;
using Switchboard.Storage;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Tests;

public sealed class EncryptionTests : IDisposable
{
    private static readonly byte[] KeyA = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] KeyB = RandomNumberGenerator.GetBytes(32);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "switchboard-tests", Guid.NewGuid().ToString("N"));

    public EncryptionTests() => Directory.CreateDirectory(_dir);

    private string DbPath => Path.Combine(_dir, "messages.db");

    private async Task<SqliteMessageStore> StoreAsync(ContentCipher? cipher)
    {
        var store = new SqliteMessageStore(DbPath, cipher);
        await store.InitializeAsync(Ct);
        return store;
    }

    /// <summary>Stores a message the way a channel does: received, transformed, one destination queued.</summary>
    private static async Task<long> StoreMessageAsync(IMessageStore store, string controlId = "C-1")
    {
        var raw = Samples.Adt(controlId: controlId);
        var id = await store.InsertAsync(new NewMessage("adt", DateTimeOffset.UtcNow, raw, new Dictionary<string, object?> { ["remoteAddress"] = "10.0.0.7" }, true), Ct);
        await store.CompleteSourceAsync(id, new SourceResult
        {
            Status = MessageStatus.Transformed,
            Summary = "ADT^A01",
            CorrelationId = controlId,
            Transformed = raw.Replace("HIS", "EMR", StringComparison.Ordinal),
            Response = "MSH|^~\\&|EMR|NORTH|HIS|NORTH|20270101120000||ACK^A01|" + controlId + "|P|2.5\rMSA|AA|" + controlId + "\r",
            ChannelMap = new Dictionary<string, object?> { ["patient"] = "Doe^Jane" },
            Log = [new ScriptLogEntry(DateTimeOffset.UtcNow, "info", "admitting Doe^Jane")],
            Metadata = new Dictionary<string, string> { ["mrn"] = "MRN1" },
        }, true, Ct);
        await store.SaveDestinationAsync(new DestinationRecord
        {
            MessageId = id, ChannelId = "adt", Index = 0, Name = "emr", Status = MessageStatus.Queued,
            Encoded = raw, Response = "queued for Doe", ChannelMap = new Dictionary<string, object?> { ["patient"] = "Doe^Jane" },
        }, true, Ct);
        return id;
    }

    private async Task<List<string?>> StoredColumnsAsync(long id)
    {
        await using var c = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT m.raw, m.transformed, m.response, m.source_map, m.channel_map, m.log, d.encoded, d.response, d.channel_map
            FROM messages m JOIN destinations d ON d.message_id = m.id WHERE m.id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        return [.. Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetString(i))];
    }

    private async Task<long> IndexedMatchesAsync(string term)
    {
        await using var c = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM message_text WHERE message_text MATCH $t;";
        cmd.Parameters.AddWithValue("$t", term);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public void Cipher_round_trips_with_a_fresh_nonce_per_value()
    {
        var cipher = new ContentCipher(KeyA);
        var text = Samples.Adt(name: "Öztürk^Ayşe");

        var first = cipher.Encrypt(text);
        var second = cipher.Encrypt(text);

        Assert.StartsWith($"enc1:{ContentCipher.KeyId(KeyA)}:", first);
        Assert.NotEqual(first, second);
        var nonces = new[] { first, second }.Select(v => Convert.FromBase64String(v[14..])[..12]).ToList();
        Assert.False(nonces[0].SequenceEqual(nonces[1]));
        Assert.Equal(text, cipher.Decrypt(first));
        Assert.Equal(text, cipher.Decrypt(second));
        Assert.Equal("plain text stays plain", cipher.Decrypt("plain text stays plain"));
    }

    [Fact]
    public void Modified_ciphertext_or_key_id_fails_clearly()
    {
        var cipher = new ContentCipher(KeyA, [KeyB]);
        var sealedValue = cipher.Encrypt(Samples.Adt());
        var blob = Convert.FromBase64String(sealedValue[14..]);
        blob[20] ^= 0x01;
        var tampered = sealedValue[..14] + Convert.ToBase64String(blob);

        var ex = Assert.Throws<ContentDecryptionException>(() => cipher.Decrypt(tampered));
        Assert.Contains("failed its integrity check", ex.Message);

        // relabelling a value with another configured key id is caught too: the header is authenticated
        var relabelled = $"enc1:{ContentCipher.KeyId(KeyB)}:" + sealedValue[14..];
        Assert.Throws<ContentDecryptionException>(() => cipher.Decrypt(relabelled));

        var unknown = Assert.Throws<ContentDecryptionException>(() => new ContentCipher(KeyB).Decrypt(sealedValue));
        Assert.Contains($"key {ContentCipher.KeyId(KeyA)}, which is not configured", unknown.Message);
    }

    [Fact]
    public void Keys_from_configuration_are_validated()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ContentCipher.FromBase64(Convert.ToBase64String(new byte[16])));
        Assert.Contains("must decode to 32 bytes", ex.Message);
        Assert.Throws<InvalidOperationException>(() => ContentCipher.FromBase64("not base64!"));
        Assert.False(ContentCipher.FromBase64(null, [Convert.ToBase64String(KeyA)]).Encrypts);
    }

    [Fact]
    public async Task Store_encrypts_every_content_column_and_reads_them_back()
    {
        using var store = await StoreAsync(new ContentCipher(KeyA));
        var id = await StoreMessageAsync(store);

        var stored = await StoredColumnsAsync(id);
        Assert.All(stored, v => Assert.StartsWith("enc1:", v));
        Assert.DoesNotContain(stored, v => v!.Contains("Doe", StringComparison.Ordinal));

        var detail = (await store.GetAsync(id, Ct))!;
        Assert.Contains("Doe^Jane", detail.Raw);
        Assert.Contains("EMR", detail.Transformed);
        Assert.Contains("MSA|AA|C-1", detail.Response);
        Assert.Equal("10.0.0.7", detail.SourceMap["remoteAddress"]);
        Assert.Equal("Doe^Jane", detail.ChannelMap["patient"]);
        Assert.Equal("admitting Doe^Jane", detail.Log.Single().Text);
        Assert.Equal("MRN1", detail.Message.Metadata!["mrn"]);
        var queued = (await store.NextQueuedAsync("adt", "emr", rotate: false, Ct))!;
        Assert.Contains("Doe^Jane", queued.Encoded);
        Assert.Equal("Doe^Jane", queued.ChannelMap!["patient"]);
    }

    [Fact]
    public async Task Encrypted_content_is_not_indexed_but_control_id_and_type_stay_searchable()
    {
        using var store = await StoreAsync(new ContentCipher(KeyA));
        await StoreMessageAsync(store, "CTRL-42");

        Assert.Equal(0, await IndexedMatchesAsync("Doe"));
        Assert.Empty((await store.SearchAsync(new MessageQuery { Text = "Doe" }, Ct)).Items);
        Assert.Single((await store.SearchAsync(new MessageQuery { Text = "CTRL-42" }, Ct)).Items);
        Assert.Single((await store.SearchAsync(new MessageQuery { Text = "ADT" }, Ct)).Items);
        Assert.Single((await store.SearchAsync(new MessageQuery { Metadata = new Dictionary<string, string> { ["mrn"] = "MRN1" } }, Ct)).Items);
    }

    [Fact]
    public async Task Previous_keys_keep_old_rows_readable_and_reencrypt_moves_them_to_the_current_key()
    {
        long oldId;
        using (var before = await StoreAsync(new ContentCipher(KeyA))) oldId = await StoreMessageAsync(before, "OLD");

        using (var rotated = await StoreAsync(new ContentCipher(KeyB, [KeyA])))
        {
            Assert.Contains("Doe^Jane", (await rotated.GetAsync(oldId, Ct))!.Raw);
            var newId = await StoreMessageAsync(rotated, "NEW");
            Assert.All(await StoredColumnsAsync(newId), v => Assert.StartsWith($"enc1:{ContentCipher.KeyId(KeyB)}:", v));

            var result = await rotated.ReencryptAsync(Ct);
            Assert.Equal(new ReencryptResult(1, 1), result);
            Assert.Equal(new ReencryptResult(0, 0), await rotated.ReencryptAsync(Ct));
        }

        // the old key can now be dropped
        using var after = await StoreAsync(new ContentCipher(KeyB));
        Assert.Contains("Doe^Jane", (await after.GetAsync(oldId, Ct))!.Raw);
        Assert.All(await StoredColumnsAsync(oldId), v => Assert.StartsWith($"enc1:{ContentCipher.KeyId(KeyB)}:", v));
    }

    [Fact]
    public async Task Plain_rows_coexist_with_encrypted_ones_until_they_are_reencrypted()
    {
        long plainId;
        using (var plain = await StoreAsync(null)) plainId = await StoreMessageAsync(plain, "PLAIN");
        Assert.Equal(1, await IndexedMatchesAsync("Doe"));

        using var store = await StoreAsync(new ContentCipher(KeyA));
        var encryptedId = await StoreMessageAsync(store, "SEALED");
        Assert.Contains("Doe^Jane", (await store.GetAsync(plainId, Ct))!.Raw);
        Assert.Contains("Doe^Jane", (await store.GetAsync(encryptedId, Ct))!.Raw);
        // rows stored before encryption keep their index entries
        Assert.Equal(plainId, (await store.SearchAsync(new MessageQuery { Text = "Doe" }, Ct)).Items.Single().Id);

        await store.ReencryptAsync(Ct);

        Assert.Equal(0, await IndexedMatchesAsync("Doe"));
        Assert.All(await StoredColumnsAsync(plainId), v => Assert.StartsWith("enc1:", v));
        Assert.Contains("Doe^Jane", (await store.GetAsync(plainId, Ct))!.Raw);
    }

    [Fact]
    public async Task Reencrypt_without_a_current_key_turns_encryption_off_and_restores_search()
    {
        long id;
        using (var encrypted = await StoreAsync(new ContentCipher(KeyA))) id = await StoreMessageAsync(encrypted);

        using (var decrypting = await StoreAsync(new ContentCipher(null, [KeyA]))) await decrypting.ReencryptAsync(Ct);

        using var plain = await StoreAsync(null);
        Assert.Contains("Doe^Jane", (await plain.GetAsync(id, Ct))!.Raw);
        Assert.DoesNotContain(await StoredColumnsAsync(id), v => v!.StartsWith("enc1:", StringComparison.Ordinal));
        Assert.Single((await plain.SearchAsync(new MessageQuery { Text = "Doe" }, Ct)).Items);
    }

    [Fact]
    public async Task Reencrypt_command_encrypts_an_existing_database_with_the_configured_key()
    {
        long id;
        using (var plain = await StoreAsync(null)) id = await StoreMessageAsync(plain);
        var settings = new Switchboard.Server.Security.SwitchboardOptions { DataDirectory = _dir };
        Assert.Equal(1, await Switchboard.Server.Security.DataProtectionSetup.ReencryptAsync(settings));

        settings.Encryption.Key = Convert.ToBase64String(KeyA);
        Assert.Equal(0, await Switchboard.Server.Security.DataProtectionSetup.ReencryptAsync(settings));

        Assert.All(await StoredColumnsAsync(id), v => Assert.StartsWith($"enc1:{ContentCipher.KeyId(KeyA)}:", v));
    }

    [Fact]
    public async Task Encrypted_rows_without_a_key_fail_with_an_explanation()
    {
        long id;
        using (var encrypted = await StoreAsync(new ContentCipher(KeyA))) id = await StoreMessageAsync(encrypted);

        using var plain = await StoreAsync(null);
        var ex = await Assert.ThrowsAsync<ContentDecryptionException>(() => plain.GetAsync(id, Ct));
        Assert.Contains("no key is configured", ex.Message);
    }

    [Fact]
    public async Task Plain_content_that_looks_sealed_is_stored_so_it_reads_back_as_sent()
    {
        // anyone who can post to a source can send text in the sealed format; stored as is, it would read as
        // ciphertext with an unknown key and make the message, and every re-encrypt run, fail
        var lookalikes = new[] { $"enc1:{ContentCipher.KeyId(KeyB)}:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "enc0:already escaped" };
        var ids = new List<long>();
        using (var plain = await StoreAsync(null))
            foreach (var raw in lookalikes) ids.Add(await plain.InsertAsync(new NewMessage("adt", DateTimeOffset.UtcNow, raw, new Dictionary<string, object?>(), true), Ct));

        using (var plain = await StoreAsync(null))
            foreach (var (id, raw) in ids.Zip(lookalikes)) Assert.Equal(raw, (await plain.GetAsync(id, Ct))!.Raw);

        using (var encrypting = await StoreAsync(new ContentCipher(KeyA)))
        {
            Assert.Equal(lookalikes.Length, (await encrypting.ReencryptAsync(Ct)).Messages);
            foreach (var (id, raw) in ids.Zip(lookalikes)) Assert.Equal(raw, (await encrypting.GetAsync(id, Ct))!.Raw);
        }

        using (var decrypting = await StoreAsync(new ContentCipher(null, [KeyA]))) await decrypting.ReencryptAsync(Ct);
        using var after = await StoreAsync(null);
        foreach (var (id, raw) in ids.Zip(lookalikes)) Assert.Equal(raw, (await after.GetAsync(id, Ct))!.Raw);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
