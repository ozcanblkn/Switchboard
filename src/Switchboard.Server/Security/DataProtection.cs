using System.Security.Claims;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Privacy;
using Switchboard.Storage;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Server.Security;

/// <summary>Switchboard:Encryption. Keys are base64 of 32 random bytes, usually passed in the environment
/// (Switchboard__Encryption__Key) rather than written to appsettings.json.</summary>
public sealed class EncryptionOptions
{
    /// <summary>Encrypts new content. Unset: new content is stored in plain text.</summary>
    public string? Key { get; set; }

    /// <summary>Retired keys, kept so content they sealed stays readable until it is re-encrypted or pruned.</summary>
    public List<string> PreviousKeys { get; set; } = [];
}

/// <summary>Switchboard:Masking. The lists are null until configured so a configured list replaces the default
/// instead of being appended to it (which is what configuration binding does to pre-filled lists).</summary>
public sealed class MaskingOptions
{
    public static readonly string[] DefaultRoles = [Security.Roles.Viewer];
    public static readonly string[] DefaultFields = ["PID-5", "PID-7", "PID-11", "PID-13", "PID-14", "PID-19", "NK1-2", "NK1-4", "NK1-5"];
    // FHIR resources carry the same data as the PID fields above under these names
    public static readonly string[] DefaultJsonPaths =
    [
        "$..name", "$..birthDate", "$..address", "$..telecom",
        // dicom messages: the headline keys and the matching attribute keywords under tags
        "$..patientName", "$..patientBirthDate", "$..PatientName", "$..PatientBirthDate", "$..PatientAddress",
        "$..PatientTelephoneNumbers", "$..OtherPatientNames", "$..PatientBirthName", "$..PatientMotherBirthName",
    ];
    public static readonly string[] DefaultXPaths =
        ["//*[local-name()='name' or local-name()='birthDate' or local-name()='birthTime' or local-name()='address' or local-name()='addr' or local-name()='telecom']"];

    public bool Enabled { get; set; } = true;
    public List<string>? Roles { get; set; }
    public List<string>? Fields { get; set; }
    public List<string>? JsonPaths { get; set; }
    public List<string>? XPaths { get; set; }
}

/// <summary>What the console needs to know about encryption: it changes what the search box can find.</summary>
public sealed record EncryptionState(bool Enabled, string? KeyId, int PreviousKeys);

public static class DataProtectionSetup
{
    /// <summary>
    /// Registers encryption and masking. Keys and masking rules are checked here, so a typo stops the server at
    /// startup instead of surfacing on the first request. Returns the cipher for the message store.
    /// </summary>
    public static ContentCipher? AddDataProtection(this WebApplicationBuilder builder, SwitchboardOptions settings)
    {
        var cipher = CreateCipher(settings.Encryption);
        builder.Services.AddSingleton(new EncryptionState(cipher?.Encrypts == true, cipher?.CurrentKeyId, settings.Encryption.PreviousKeys.Count(k => !string.IsNullOrWhiteSpace(k))));
        builder.Services.AddSingleton(CreateMasker(settings.Masking));
        builder.Services.AddSingleton<MaskingPolicy>();

        // Request logs carry query strings (a searched patient name) and HTTP client logs carry destination URLs,
        // which templates can fill with message fields: keep both out of the Information level.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        return cipher;
    }

    public static ContentCipher? CreateCipher(EncryptionOptions options) =>
        string.IsNullOrWhiteSpace(options.Key) && options.PreviousKeys.All(string.IsNullOrWhiteSpace)
            ? null
            : ContentCipher.FromBase64(options.Key, options.PreviousKeys);

    public static MaskingRules CreateMasker(MaskingOptions options)
    {
        if (!options.Enabled) return new MaskingRules(null, new HashSet<string>());
        try
        {
            var masker = new ContentMasker(options.Fields ?? [.. MaskingOptions.DefaultFields], options.JsonPaths ?? [.. MaskingOptions.DefaultJsonPaths],
                options.XPaths ?? [.. MaskingOptions.DefaultXPaths]);
            return new MaskingRules(masker, new HashSet<string>(options.Roles ?? [.. MaskingOptions.DefaultRoles], StringComparer.OrdinalIgnoreCase));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"Switchboard:Masking: {ex.Message}", ex);
        }
    }

    /// <summary><c>Switchboard.Server reencrypt</c>: rewrites stored content for the configured keys, then exits.</summary>
    public static async Task<int> ReencryptAsync(SwitchboardOptions settings)
    {
        var cipher = CreateCipher(settings.Encryption);
        if (cipher is null)
        {
            Console.Error.WriteLine("No keys configured. Set Switchboard:Encryption:Key, and list retired keys under Switchboard:Encryption:PreviousKeys.");
            return 1;
        }
        using var store = new SqliteMessageStore(Path.Combine(settings.DataDirectory, "messages.db"), cipher);
        await store.InitializeAsync(CancellationToken.None);
        ReencryptResult result;
        try
        {
            result = await store.ReencryptAsync(CancellationToken.None);
        }
        catch (ContentDecryptionException ex)
        {
            // batches already committed stay rewritten; running again after fixing the keys finishes the job
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        int attachments;
        try
        {
            attachments = await new AttachmentStore(Path.Combine(settings.DataDirectory, "attachments"), cipher).ReencryptAsync(CancellationToken.None);
        }
        catch (ContentDecryptionException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        var target = cipher.Encrypts ? $"encrypted with key {cipher.CurrentKeyId}" : "decrypted";
        Console.WriteLine($"Rewrote {result.Messages} messages, {result.Destinations} destination records and {attachments} attachments; all stored content is now {target}.");
        return 0;
    }
}

/// <summary>The validated masking configuration. A null masker means masking is off.</summary>
public sealed record MaskingRules(ContentMasker? Masker, IReadOnlySet<string> Roles);

/// <summary>
/// Masks what the API returns to the roles listed in Switchboard:Masking. It runs on the server, on every response
/// that carries message content, because anything sent to the browser can be read there.
/// </summary>
public sealed class MaskingPolicy(MaskingRules rules, ChannelEngine engine, ChannelRepository repository)
{
    public bool AppliesTo(ClaimsPrincipal user) =>
        rules.Masker is not null && user.FindAll(ClaimTypes.Role).Any(c => rules.Roles.Contains(c.Value));

    public MessagePage Page(MessagePage page)
    {
        var columns = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        return page with { Items = [.. page.Items.Select(m => Summary(m, columns))] };
    }

    public MessageDetail Detail(MessageDetail d)
    {
        var scope = rules.Masker!.Begin();
        // all content first: the values it hides are what the maps, logs and errors below are scrubbed of
        var raw = scope.Content(d.Raw);
        var transformed = scope.Content(d.Transformed);
        var response = scope.Content(d.Response);
        var destinations = d.Destinations.Select(x => x with { Encoded = scope.Content(x.Encoded), Response = scope.Content(x.Response) }).ToList();
        return d with
        {
            Message = Summary(d.Message, new Dictionary<string, IReadOnlySet<string>?>()) with { Error = scope.Text(d.Message.Error) },
            Raw = raw,
            Transformed = transformed,
            Response = response,
            SourceMap = scope.Map(d.SourceMap),
            ChannelMap = scope.Map(d.ChannelMap),
            Log = [.. d.Log.Select(e => e with { Text = scope.Text(e.Text) ?? "" })],
            Destinations = [.. destinations.Select(x => x with { Error = scope.Text(x.Error), ChannelMap = x.ChannelMap is null ? null : scope.Map(x.ChannelMap) })],
        };
    }

    public TestResult Test(TestResult r)
    {
        var scope = rules.Masker!.Begin();
        TestStage? Content(TestStage? s) => s is null ? null : s with { Output = scope.Content(s.Output) };
        TestStage? Text(TestStage? s) => s is null ? null : s with { Error = scope.Text(s.Error) };
        var source = Content(r.Source);
        var destinations = r.Destinations.Select(s => Content(s)!).ToList();
        var response = scope.Content(r.Response);
        return r with
        {
            ParseError = scope.Text(r.ParseError),
            Source = Text(source),
            Destinations = [.. destinations.Select(s => Text(s)!)],
            Response = response,
            ChannelMap = scope.Map(r.ChannelMap),
            Log = [.. r.Log.Select(e => e with { Text = scope.Text(e.Text) ?? "" })],
        };
    }

    public ProcessResult Result(ProcessResult r)
    {
        var scope = rules.Masker!.Begin();
        var response = scope.Content(r.Response);
        return r with { Response = response, Error = scope.Text(r.Error) };
    }

    /// <summary>A masked user may not filter on a sensitive column: matching values one guess at a time would reveal them.</summary>
    public string? RefuseQuery(MessageQuery query)
    {
        if (query.Metadata is null) return null;
        var sensitive = SensitiveColumnNames(query.ChannelId);
        var refused = query.Metadata.Keys.FirstOrDefault(sensitive.Contains);
        return refused is null ? null : $"The {refused} column holds patient data, which your role cannot search.";
    }

    /// <summary>
    /// Narrows the search box to the control id for a masked user. Full-text search reaches the content behind the
    /// mask, so matching a name would list the messages about that patient next to their unmasked MRN column; the same
    /// guessing that <see cref="RefuseQuery"/> stops for sensitive columns.
    /// </summary>
    public static MessageQuery RestrictSearch(MessageQuery query) =>
        query.Text is not { } text ? query : query with { Text = null, CorrelationId = query.CorrelationId ?? text.Trim() };

    private MessageSummary Summary(MessageSummary m, Dictionary<string, IReadOnlySet<string>?> cache)
    {
        if (m.Metadata is not { Count: > 0 } metadata) return m;
        if (!cache.TryGetValue(m.ChannelId, out var sensitive)) cache[m.ChannelId] = sensitive = SensitiveColumns(m.ChannelId);
        // a channel whose definition is gone cannot say which columns are sensitive, so all of them are masked
        return m with { Metadata = metadata.ToDictionary(kv => kv.Key, kv => sensitive is null || sensitive.Contains(kv.Key) ? ContentMasker.Mask : kv.Value) };
    }

    private IReadOnlySet<string>? SensitiveColumns(string channelId) =>
        Definition(channelId)?.Metadata.Where(IsSensitive).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A column marked sensitive, or one that reads a masked field: forgetting the flag must not leak a name.</summary>
    private bool IsSensitive(MetadataColumn column) => column.Sensitive || rules.Masker?.Reads(column.Field) == true;

    private HashSet<string> SensitiveColumnNames(string? channelId)
    {
        var channels = channelId is null ? engine.Channels.Select(c => c.Definition).ToList() : Definition(channelId) is { } one ? [one] : [];
        return channels.SelectMany(c => c.Metadata).Where(IsSensitive).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private ChannelDefinition? Definition(string channelId)
    {
        if (engine.Find(channelId) is { } runtime) return runtime.Definition;
        try
        {
            return repository.Load(channelId);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or IOException or ArgumentException)
        {
            return null;
        }
    }
}
