using System.Xml.Linq;
using Switchboard.Channels;

namespace Switchboard.Migration;

internal sealed partial class MirthChannelConverter
{
    // ---------------------------------------------------------------- delimited and X12 data types, batch splitting

    /// <summary>Reads the HL7 v2 data type's response generation properties into <c>source.ack</c>. Only settings that
    /// differ from what Switchboard does anyway are kept; Mirth's stock MSA-3 texts are not copied.</summary>
    private AckSettings? AckOf(XElement? inbound)
    {
        var props = inbound?.Element("responseGenerationProperties");
        if (props is null) return null;
        static string? Code(XElement p, string name) => Text(p, name)?.Trim().ToUpperInvariant() is { Length: > 0 } c ? c : null;
        static string? Message(XElement p, string name, string stock) => Text(p, name) is { Length: > 0 } t && t != stock ? t : null;
        var ack = new AckSettings
        {
            AcceptCode = Code(props, "successfulACKCode") ?? "AA",
            ErrorCode = Code(props, "errorACKCode") ?? "AE",
            RejectCode = Code(props, "rejectedACKCode") ?? "AR",
            AcceptText = Message(props, "successfulACKMessage", ""),
            ErrorText = Message(props, "errorACKMessage", "An Error Occurred Processing Message."),
            RejectText = Message(props, "rejectedACKMessage", "Message Rejected."),
            UseMsh15 = Bool(props, "msh15ACKAccept"),
        };
        if (ack == new AckSettings()) return null;
        if (ack.AcceptCode.Contains("${", StringComparison.Ordinal) || ack.ErrorCode.Contains("${", StringComparison.Ordinal) || ack.RejectCode.Contains("${", StringComparison.Ordinal))
            Manual("source.ack", "Mirth built an ACK code from a variable. Switchboard needs fixed codes; set them, or build the ACK in a script with ack().");
        return ack;
    }

    /// <summary>Mirth's "use strict validation" on the HL7 v2 data type becomes <c>hl7Validation</c>. HAPI's strict
    /// validation and Switchboard's checks overlap without being the same, which the finding says.</summary>
    private Hl7Validation? ValidationOf(XElement? inbound, ResponseMode response)
    {
        const string element = "HL7 v2 data type";
        var props = inbound?.Element("serializationProperties");
        if (!Bool(props, "useStrictValidation")) return null;
        if (response == ResponseMode.OnReceive)
        {
            Manual(element, "Mirth validated messages strictly, but the channel answers before processing, when nothing has been validated yet. Answer after processing and add hl7Validation to reject invalid messages.");
            return null;
        }
        Warn(element, "Mirth validated messages with HAPI's strict rules. Switchboard's hl7Validation checks MSH-9, MSH-10 and MSH-12, segment ids and the segments common message types need; add versions, a field length limit or profiles for what else the feed must carry.");
        return new Hl7Validation { ConvertLineBreaks = !string.Equals(Text(props, "convertLineBreaks"), "false", StringComparison.OrdinalIgnoreCase) };
    }

    /// <summary>Reads the delimited data type's serialisation properties. Mirth writes separators escaped (\t, \n), which
    /// is the form Switchboard reads too, so they are copied as they are.</summary>
    private DelimitedSettings? DelimitedOf(XElement? inbound)
    {
        const string element = "delimited data type";
        var props = inbound?.Element("serializationProperties");
        if (props is null) return null;
        if (Text(props, "columnWidths") is { Length: > 0 })
        {
            Manual(element, "The data type reads fixed-width columns. Switchboard reads separated columns only; cut the fields in a script step.");
            return null;
        }
        if (Text(props, "escapeWithDoubleQuote") == "false")
            Warn(element, $"Mirth escaped quotes inside values with '{Text(props, "quoteEscapeToken")}'. Switchboard escapes a quote by doubling it.");
        if (Bool(props, "numberedRows")) Info(element, "Mirth numbered the rows in its XML. Switchboard addresses records by position, e.g. row[2].name.");

        var names = (Text(props, "columnNames") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var skip = Int(inbound?.Element("batchProperties"), "batchSkipRecords") ?? 0;
        if (skip > 1) Warn(element, $"Mirth skipped the first {skip} records. Switchboard treats one header record at most; remove the others in the preprocessor.");
        return new DelimitedSettings
        {
            ColumnSeparator = Text(props, "columnDelimiter") is { Length: > 0 } column ? column : ",",
            RecordSeparator = Text(props, "recordDelimiter") is { Length: > 0 } record ? record : "\\n",
            Quote = Text(props, "quoteToken") ?? "\"",
            Header = skip > 0,
            ColumnNames = names,
        };
    }

    private void X12Of(XElement? inbound)
    {
        var props = inbound?.Element("serializationProperties");
        if (props is not null && Text(props, "inferX12Delimiters") == "false")
            Info("X12 data type", "Mirth used fixed delimiters. Switchboard always reads them from the ISA segment, which gives the same result for a well-formed interchange.");
    }

    /// <summary>Maps Mirth's "process batch" option. HL7 files keep the file reader's own splitting (splitBatch).</summary>
    private BatchSettings? BatchOf(XElement sourceConnector, bool fileBased)
    {
        var element = $"source ({Text(sourceConnector, "transportName") ?? "unknown"})";
        if (!Bool(sourceConnector.Element("properties")?.Element("sourceConnectorProperties"), "processBatch")) return null;
        var batch = sourceConnector.Element("transformer")?.Element("inboundProperties")?.Element("batchProperties");
        var split = Text(batch, "splitType");
        if (split == "JavaScript")
        {
            Manual(element, "Mirth split batches with a JavaScript batch script, which reads the payload one message at a time. Switchboard's script splitter gets the whole payload as 'message' and returns an array of strings; rewrite the script as source.batch.code.");
            return null;
        }
        switch (_dataType)
        {
            case DataType.Hl7v2:
                return fileBased ? null : new BatchSettings { Split = BatchSplit.Hl7 };
            case DataType.Delimited when split is null or "Record":
                return new BatchSettings { Split = BatchSplit.Delimited };
            case DataType.Delimited:
                Manual(element, $"Mirth split delimited batches by {split}. Switchboard splits one record per message, or with a script splitter; set source.batch by hand.");
                return null;
            default:
                Manual(element, $"Mirth split {_dataType.ToString().ToLowerInvariant()} batches. Set source.batch by hand: jsonArray, x12 or a script splitter.");
                return null;
        }
    }
}
