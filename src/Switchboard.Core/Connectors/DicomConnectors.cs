using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FellowOakDicom;
using FellowOakDicom.Network;
using FellowOakDicom.Network.Client;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Storage;

namespace Switchboard.Connectors;

/// <summary>
/// The message a DICOM listener builds from a stored object: headline attributes under stable camelCase names
/// (<c>patientId</c>, <c>studyInstanceUid</c>, <c>modality</c>...), every other top-level text attribute under
/// <c>tags.&lt;keyword&gt;</c>, and the Part 10 file as base64 in <c>object</c>. The object is taken out into the
/// attachment store before the message is stored, so pixel data never sits in the message text.
/// </summary>
public static class DicomMetadata
{
    public const string ObjectField = "object";
    public const string MimeType = "application/dicom";

    /// <summary>The handler every dicom channel uses unless it sets its own.</summary>
    public static readonly AttachmentSettings AttachmentHandler = new()
    {
        Type = Channels.AttachmentHandler.Json, Path = "$." + ObjectField, MimeType = MimeType, Base64 = true,
    };

    private const int MaxTagValueLength = 1024;

    private static readonly (string Key, DicomTag Tag)[] Headline =
    [
        ("patientId", DicomTag.PatientID), ("patientName", DicomTag.PatientName), ("patientBirthDate", DicomTag.PatientBirthDate),
        ("patientSex", DicomTag.PatientSex), ("accessionNumber", DicomTag.AccessionNumber), ("modality", DicomTag.Modality),
        ("studyInstanceUid", DicomTag.StudyInstanceUID), ("seriesInstanceUid", DicomTag.SeriesInstanceUID),
        ("sopInstanceUid", DicomTag.SOPInstanceUID), ("sopClassUid", DicomTag.SOPClassUID), ("studyId", DicomTag.StudyID),
        ("studyDate", DicomTag.StudyDate), ("studyTime", DicomTag.StudyTime), ("studyDescription", DicomTag.StudyDescription),
        ("seriesNumber", DicomTag.SeriesNumber), ("seriesDescription", DicomTag.SeriesDescription), ("instanceNumber", DicomTag.InstanceNumber),
        ("referringPhysicianName", DicomTag.ReferringPhysicianName), ("institutionName", DicomTag.InstitutionName),
        ("bodyPartExamined", DicomTag.BodyPartExamined),
    ];

    // binary values and sequences have no useful text form; pixel data is the reason the object is an attachment
    private static readonly HashSet<DicomVR> Skipped =
        [DicomVR.OB, DicomVR.OD, DicomVR.OF, DicomVR.OL, DicomVR.OV, DicomVR.OW, DicomVR.UN, DicomVR.SQ];

    /// <summary>The metadata document of <paramref name="file"/>, with <paramref name="part10"/> as the object when given.</summary>
    public static JsonObject Describe(DicomFile file, byte[]? part10)
    {
        var dataset = file.Dataset;
        var doc = new JsonObject();
        foreach (var (key, tag) in Headline) doc[key] = Text(dataset, tag) ?? "";
        if (dataset.TryGetSingleValue<DicomUID>(DicomTag.SOPClassUID, out var sopClass) && sopClass.Name is { Length: > 0 } name
            && !string.Equals(name, sopClass.UID, StringComparison.Ordinal))
            doc["sopClass"] = name;
        doc["transferSyntaxUid"] = file.FileMetaInfo?.TransferSyntax?.UID.UID ?? dataset.InternalTransferSyntax?.UID.UID ?? "";

        var tags = new JsonObject();
        foreach (var item in dataset)
        {
            if (item is not DicomElement element || Skipped.Contains(element.ValueRepresentation) || element.Tag.IsPrivate) continue;
            var keyword = element.Tag.DictionaryEntry.Keyword;
            if (string.IsNullOrEmpty(keyword) || tags.ContainsKey(keyword)) continue;
            if (Text(dataset, element.Tag) is { } value) tags[keyword] = value.Length > MaxTagValueLength ? value[..MaxTagValueLength] : value;
        }
        doc["tags"] = tags;
        if (part10 is not null) doc[ObjectField] = Convert.ToBase64String(part10);
        return doc;
    }

    /// <summary>The object as a DICOM Part 10 file (preamble, file meta information, data set).</summary>
    public static byte[] Encode(DicomFile file)
    {
        using var stream = new MemoryStream();
        file.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Reads the object out of a dicom message, or says why there is none.</summary>
    public static DicomFile? ReadObject(string content, out string? error)
    {
        error = null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            error = "The message is not a DICOM metadata document, so there is no object to send.";
            return null;
        }
        if (root is not JsonObject obj || obj[ObjectField] is not JsonValue value || !value.TryGetValue(out string? text) || text.Length == 0)
        {
            error = $"The message has no DICOM object in its '{ObjectField}' field. Send it from a DICOM channel with reattach left on.";
            return null;
        }
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(text));
            return DicomFile.Open(stream, FileReadOption.ReadAll);
        }
        catch (FormatException)
        {
            error = $"The '{ObjectField}' field is not base64.";
        }
        catch (DicomFileException ex)
        {
            error = $"The object is not a DICOM file: {ex.Message}";
        }
        return null;
    }

    private static string? Text(DicomDataset dataset, DicomTag tag)
    {
        try
        {
            return dataset.TryGetString(tag, out var value) ? value.TrimEnd('\0', ' ') : null;
        }
        catch (DicomDataException)
        {
            return null;
        }
    }
}

/// <summary>A C-STORE SCP: every stored object becomes a message, and C-ECHO is answered.</summary>
public sealed class DicomSourceConnector(DicomSource settings, ILogger logger) : ISourceConnector, IReportsActivity
{
    private IDicomServer? _server;
    private CancellationTokenSource? _cts;

    public string Endpoint => Describe(settings);

    public ConnectorActivity? Activity { get; set; }

    public static string Describe(DicomSource source) =>
        $"DICOM {(source.AeTitle.Length > 0 ? source.AeTitle : "any AE")} at {source.Host}:{source.Port}";

    public async Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = new CancellationTokenSource();
        var state = new DicomListenerState(settings, handler, logger, _cts.Token, Activity);
        var server = DicomServerFactory.Create<DicomStoreService>(settings.Host, settings.Port, logger: logger, userState: state,
            configure: o => o.MaxClientsAllowed = settings.MaxAssociations);
        _server = server;
        // the listener binds in the background; a taken port shows up as its exception
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!server.IsListening && server.Exception is null && DateTime.UtcNow < deadline)
            await Task.Delay(20, ct).ConfigureAwait(false);
        if (server.Exception is { } ex) throw new IOException($"Cannot listen on {settings.Host}:{settings.Port}: {ex.Message}", ex);
        if (!server.IsListening) throw new IOException($"The DICOM listener on {settings.Host}:{settings.Port} did not start.");
        Activity?.Listening(true, Endpoint);
    }

    public Task StopAsync(CancellationToken ct)
    {
        if (_cts is not null) _cts.Cancel();
        if (_server is not null)
        {
            _server.Stop();
            _server.Dispose();
            _server = null;
        }
        _cts?.Dispose();
        _cts = null;
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}

internal sealed record DicomListenerState(DicomSource Settings, MessageHandler Handler, ILogger Log, CancellationToken Token, ConnectorActivity? Activity = null);

/// <summary>One association. fo-dicom creates an instance per connection and hands it the listener state.</summary>
internal sealed class DicomStoreService(INetworkStream stream, Encoding fallbackEncoding, ILogger log, DicomServiceDependencies dependencies)
    : DicomService(stream, fallbackEncoding, log, dependencies), IDicomServiceProvider, IDicomCStoreProvider, IDicomCEchoProvider
{
    private static readonly DicomTransferSyntax[] VerificationSyntaxes =
        [DicomTransferSyntax.ExplicitVRLittleEndian, DicomTransferSyntax.ImplicitVRLittleEndian];

    private DicomListenerState State => (DicomListenerState)UserState;

    /// <summary>The accepted peer, for the connection log; null until an association is accepted.</summary>
    private string? _peer;

    public Task OnReceiveAssociationRequestAsync(DicomAssociation association)
    {
        var settings = State.Settings;
        if (settings.AeTitle.Trim() is { Length: > 0 } ae && !string.Equals(association.CalledAE.Trim(), ae, StringComparison.Ordinal))
        {
            State.Log.LogWarning("Refused an association from {Calling} at {Host}: called AE title {Called} is not {AeTitle}",
                association.CallingAE, association.RemoteHost, association.CalledAE, ae);
            return SendAssociationRejectAsync(DicomRejectResult.Permanent, DicomRejectSource.ServiceUser, DicomRejectReason.CalledAENotRecognized);
        }
        if (settings.AllowedCallingAeTitles.Count > 0 && !settings.AllowedCallingAeTitles.Any(t => string.Equals(t.Trim(), association.CallingAE.Trim(), StringComparison.Ordinal)))
        {
            State.Log.LogWarning("Refused an association from {Host}: calling AE title {Calling} is not allowed", association.RemoteHost, association.CallingAE);
            return SendAssociationRejectAsync(DicomRejectResult.Permanent, DicomRejectSource.ServiceUser, DicomRejectReason.CallingAENotRecognized);
        }
        foreach (var context in association.PresentationContexts)
        {
            if (context.AbstractSyntax == DicomUID.Verification) context.AcceptTransferSyntaxes(VerificationSyntaxes);
            else if (Accepts(settings, context.AbstractSyntax)) context.AcceptTransferSyntaxes([.. context.GetTransferSyntaxes()]); // whatever the peer proposes first
            else context.SetResult(DicomPresentationContextResult.RejectAbstractSyntaxNotSupported);
        }
        _peer = $"{association.CallingAE} at {association.RemoteHost}";
        State.Activity?.Connected(_peer);
        return SendAssociationAcceptAsync(association);
    }

    internal static bool Accepts(DicomSource settings, DicomUID sopClass) => settings.SopClasses.Count > 0
        ? settings.SopClasses.Contains(sopClass.UID, StringComparer.Ordinal)
        : sopClass.StorageCategory != DicomStorageCategory.None;

    public async Task<DicomCStoreResponse> OnCStoreRequestAsync(DicomCStoreRequest request)
    {
        var state = State;
        var file = request.File ?? new DicomFile(request.Dataset);
        byte[] part10;
        try
        {
            part10 = DicomMetadata.Encode(file);
        }
        catch (Exception ex) when (ex is DicomException or IOException)
        {
            state.Log.LogWarning("Could not encode the object from {Calling}: {Error}", Association.CallingAE, ex.Message);
            return new DicomCStoreResponse(request, DicomStatus.StorageCannotUnderstand);
        }
        if (part10.LongLength > state.Settings.MaxObjectMegabytes * 1024L * 1024L)
        {
            state.Log.LogWarning("Refused an object of {Bytes} bytes from {Calling}; the limit is {Limit} MB",
                part10.LongLength, Association.CallingAE, state.Settings.MaxObjectMegabytes);
            return new DicomCStoreResponse(request, DicomStatus.StorageStorageOutOfResources);
        }

        var doc = DicomMetadata.Describe(file, part10);
        doc["callingAe"] = Association.CallingAE;
        doc["calledAe"] = Association.CalledAE;
        var sourceMap = new Dictionary<string, object?>
        {
            ["remoteAddress"] = Association.RemoteHost,
            ["callingAe"] = Association.CallingAE,
            ["calledAe"] = Association.CalledAE,
            ["sopClassUid"] = doc["sopClassUid"]?.GetValue<string>(),
            ["sopInstanceUid"] = doc["sopInstanceUid"]?.GetValue<string>(),
        };
        var outcome = new InboundOutcome();
        try
        {
            await state.Handler(new InboundMessage(doc.ToJsonString(), sourceMap) { Outcome = outcome }, state.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            state.Log.LogError(ex, "Could not accept the object from {Calling}", Association.CallingAE);
            return new DicomCStoreResponse(request, DicomStatus.ProcessingFailure);
        }
        return new DicomCStoreResponse(request, outcome.Status == MessageStatus.Error ? DicomStatus.ProcessingFailure : DicomStatus.Success);
    }

    public Task OnCStoreRequestExceptionAsync(string tempFileName, Exception e)
    {
        State.Log.LogWarning(e, "A C-STORE request failed before it reached the channel");
        return Task.CompletedTask;
    }

    public Task<DicomCEchoResponse> OnCEchoRequestAsync(DicomCEchoRequest request) =>
        Task.FromResult(new DicomCEchoResponse(request, DicomStatus.Success));

    public Task OnReceiveAssociationReleaseRequestAsync() => SendAssociationReleaseResponseAsync();

    public void OnReceiveAbort(DicomAbortSource source, DicomAbortReason reason)
    {
    }

    public void OnConnectionClosed(Exception exception)
    {
        if (_peer is not null) State.Activity?.Disconnected(_peer, exception?.Message);
        _peer = null;
    }
}

/// <summary>A C-STORE SCU that sends the object a dicom message carries.</summary>
public sealed class DicomDestinationConnector(DicomDestination settings) : IDestinationConnector
{
    public string Endpoint => Describe(settings);

    public static string Describe(DicomDestination d) => $"DICOM {d.CalledAeTitle} at {d.Host}:{d.Port}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        if (DicomMetadata.ReadObject(message.Content, out var error) is not { } file) return SendResult.Permanent(error!);
        DicomStatus? status = null;
        var request = new DicomCStoreRequest(file) { OnResponseReceived = (_, response) => status = response.Status };
        var failure = await Dicom.RunAsync(settings.Host, settings.Port, settings.CallingAeTitle, settings.CalledAeTitle, settings.TimeoutSeconds, request, ct).ConfigureAwait(false);
        return failure ?? Dicom.Interpret("C-STORE", status);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Association handling shared by the C-STORE sender and the C-ECHO check.</summary>
public static class Dicom
{
    /// <summary>Sends a C-ECHO, for the console's connection check.</summary>
    public static async Task<SendResult> EchoAsync(string host, int port, string callingAe, string calledAe, int timeoutSeconds, CancellationToken ct)
    {
        DicomStatus? status = null;
        var request = new DicomCEchoRequest { OnResponseReceived = (_, response) => status = response.Status };
        var failure = await RunAsync(host, port, callingAe, calledAe, timeoutSeconds, request, ct).ConfigureAwait(false);
        return failure ?? Interpret("C-ECHO", status);
    }

    /// <summary>Opens an association, sends one request and releases it. Returns null when the exchange completed, so
    /// the caller reads the status the request's callback captured; otherwise the failure, always transient: a refused
    /// association or an unreachable peer is fixed on the other side, and the message waits in the queue.</summary>
    internal static async Task<SendResult?> RunAsync(string host, int port, string callingAe, string calledAe, int timeoutSeconds, DicomRequest request, CancellationToken ct)
    {
        var client = DicomClientFactory.Create(host, port, false, callingAe, calledAe);
        client.ClientOptions.ConnectionTimeoutInMs = timeoutSeconds * 1000;
        client.ClientOptions.AssociationRequestTimeoutInMs = timeoutSeconds * 1000;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await client.AddRequestAsync(request).ConfigureAwait(false);
            await client.SendAsync(timeout.Token, DicomClientCancellationMode.ImmediatelyAbortAssociation).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SendResult.Transient($"No answer from {calledAe} at {host}:{port} within {timeoutSeconds} s.");
        }
        catch (DicomAssociationRejectedException ex)
        {
            return SendResult.Transient($"{calledAe} at {host}:{port} refused the association: {ex.RejectReason} ({ex.RejectSource}). Check both AE titles.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SendResult.Transient($"{host}:{port}: {(ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message)}");
        }
    }

    /// <summary>Success and warnings deliver. Out of resources, processing failures and resource limits are worth
    /// retrying; anything else (SOP class not supported, data set does not match) will fail again.</summary>
    public static SendResult Interpret(string operation, DicomStatus? status)
    {
        if (status is null) return SendResult.Transient($"The peer closed the association without answering the {operation}.");
        var text = string.Create(CultureInfo.InvariantCulture, $"{operation} {status.Description} ({status.Code:X4})");
        if (status.State is DicomState.Success or DicomState.Warning) return SendResult.Ok(text);
        var retry = status.State is DicomState.Cancel or DicomState.Pending
            || (status.Code & 0xFF00) == 0xA700 || status.Code is 0x0110 or 0x0213;
        return retry ? SendResult.Transient(text, text) : SendResult.Permanent(text, text);
    }
}
