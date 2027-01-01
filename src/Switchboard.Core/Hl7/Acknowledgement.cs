using System.Globalization;

namespace Switchboard.Hl7;

/// <summary>MSA-1 acknowledgement codes, original (A*) and enhanced (C*) mode.</summary>
public static class AckCode
{
    public const string Accept = "AA";
    public const string Error = "AE";
    public const string Reject = "AR";

    public static bool IsPositive(string code) => code is "AA" or "CA";

    /// <summary>AR/CR means the receiver will never accept this message as sent: retrying cannot help.</summary>
    public static bool IsPermanentFailure(string code) => code is "AR" or "CR";
}

public static class Acknowledgement
{
    /// <summary>Builds an ACK for <paramref name="original"/>: sender and receiver swapped, MSA-2 echoing MSH-10,
    /// the trigger event echoed in MSH-9.2 and, for errors, an ERR segment carrying the text.</summary>
    public static Hl7Message Create(Hl7Message original, string code, string? text = null, DateTimeOffset? now = null)
    {
        var d = original.Delimiters;
        var ts = (now ?? DateTimeOffset.Now).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var msh = string.Join(d.Field,
            "MSH", d.EncodingCharacters,
            original.Get("MSH-5"), original.Get("MSH-6"), original.Get("MSH-3"), original.Get("MSH-4"),
            ts, "", $"ACK{d.Component}{original.Get("MSH-9.2")}{d.Component}ACK",
            "ACK" + Guid.NewGuid().ToString("N")[..16], original.Get("MSH-11").Length > 0 ? original.Get("MSH-11") : "P",
            original.Version.Length > 0 ? original.Version : "2.5");
        var ack = Hl7Message.Parse(msh);
        ack.AddSegment("MSA");
        ack.Set("MSA-1", code);
        ack.Set("MSA-2", original.ControlId);
        if (!string.IsNullOrEmpty(text))
        {
            ack.Set("MSA-3.1", Truncate(text, 80));
            if (!AckCode.IsPositive(code))
            {
                ack.AddSegment("ERR");
                ack.Set("ERR-3.1", code == AckCode.Reject ? "200" : "207"); // HL7 table 0357: unsupported / application internal error
                ack.Set("ERR-4", "E");
                ack.Set("ERR-8", text);
            }
        }
        return ack;
    }

    /// <summary>A minimal ACK when the inbound text could not even be parsed, so no original MSH is available.</summary>
    public static string CreateForUnparseable(string code, string text) =>
        $"MSH|^~\\&|||||{DateTimeOffset.Now:yyyyMMddHHmmss}||ACK|ACK{Guid.NewGuid():N}|P|2.5\rMSA|{code}||{Hl7Escaping.Escape(Truncate(text, 80), Hl7Delimiters.Default)}\r";

    /// <summary>Reads MSA-1 and MSA-3 from a response; returns null when the response is not an HL7 ACK.</summary>
    public static (string Code, string Text)? Read(string response)
    {
        if (!Hl7Message.TryParse(response, out var ack, out _) || ack!.Count("MSA") == 0) return null;
        var text = ack.Get("MSA-3");
        if (text.Length == 0) text = ack.Get("ERR-8");
        return (ack.Get("MSA-1"), text);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
