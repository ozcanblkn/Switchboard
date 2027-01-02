using System.Globalization;
using System.Xml.Linq;
using Switchboard.Channels;

namespace Switchboard.Migration;

internal sealed partial class MirthChannelConverter
{
    private const string DicomMessage = "${DICOMMESSAGE}";

    private DicomSource DicomListener(XElement? props, string element)
    {
        var listener = props?.Element("listenerConnectorProperties");
        DicomTls(props, element);
        if (_dataType != DataType.Dicom)
        {
            Warn(element, $"The channel's data type was {_dataType.ToString().ToLowerInvariant()}. A DICOM listener needs the dicom data type, which it now has; check the filters and steps.");
            _dataType = DataType.Dicom;
        }
        var ae = Text(props, "applicationEntity")?.Trim() ?? "";
        if (ae.Length == 0) Info(element, "Mirth accepted any called AE title; so does the converted listener (aeTitle is empty). Set one to refuse peers that call another AE.");
        return new DicomSource
        {
            Host = Text(listener, "host") is { Length: > 0 } host && !host.Contains("${", StringComparison.Ordinal) ? host : "0.0.0.0",
            Port = Port(Text(listener, "port"), element),
            AeTitle = ae,
        };
    }

    private DicomDestination? DicomSender(XElement? props, string name, string element)
    {
        DicomTls(props, element);
        if (_dataType != DataType.Dicom)
        {
            Manual(element, $"The DICOM sender sends the object of a dicom message, and this channel's data type is {_dataType.ToString().ToLowerInvariant()}. Switchboard cannot build a DICOM object from other data; the destination was left out.");
            return null;
        }
        if (Text(props, "template") is { } template && template.Trim() is not ("" or DicomMessage))
            Warn(element, $"Mirth sent a custom template ({Shorten(template)}). Switchboard sends the object as it was received.");
        if (Bool(props, "stgcmt")) Warn(element, "Mirth asked for storage commitment. Switchboard sends C-STORE only; the peer's Success is the confirmation.");
        if (Text(props, "username") is { Length: > 0 }) Warn(element, "Mirth sent a user identity with the association. Switchboard does not; set the peer to accept the calling AE title instead.");
        var host = Text(props, "host") ?? "";
        if (host.Contains("${", StringComparison.Ordinal)) Warn(element, $"The host {host} is a Mirth variable; replace it with the host name.");
        var called = Text(props, "applicationEntity")?.Trim() ?? "";
        if (called.Length == 0)
        {
            Manual(element, "Mirth called the peer without an AE title of its own choosing. Set calledAeTitle to the AE title the receiving system expects.");
            called = "ANY-SCP";
        }
        return new DicomDestination
        {
            Name = name,
            Host = host,
            Port = Port(Text(props, "port"), element),
            CalledAeTitle = called,
            CallingAeTitle = Text(props, "localApplicationEntity")?.Trim() is { Length: > 0 } calling ? calling : "SWITCHBOARD",
            TimeoutSeconds = Seconds(props, "rspTo") ?? 30,
        };
    }

    private void DicomTls(XElement? props, string element)
    {
        if (Text(props, "tls") is { Length: > 0 } tls && !tls.Equals("notls", StringComparison.OrdinalIgnoreCase))
            Manual(element, $"Mirth used TLS ({tls}). Switchboard's DICOM connectors do not encrypt yet; put a TLS tunnel (stunnel or a VPN) in front, or keep the link on a trusted network.");
    }

    private DocumentDestination DocumentWriter(XElement? props, string name, string element)
    {
        var type = (Text(props, "documentType") ?? "pdf").ToLowerInvariant();
        if (type != "pdf") Warn(element, $"Mirth wrote {type.ToUpperInvariant()} documents. Switchboard writes PDF, HTML or text; the destination writes PDF.");
        if (Bool(props, "encrypt")) Warn(element, "Mirth protected the PDF with a password. Switchboard does not encrypt documents; protect the folder instead.");
        var output = (Text(props, "output") ?? "file").ToLowerInvariant();
        if (output != "file") Warn(element, $"Mirth's output was '{output}'. Switchboard writes the document to the folder only; it is not attached to the message.");
        var directory = Text(props, "host") ?? "";
        if (directory.Length == 0) Manual(element, "The export has no output folder. Set directory.");

        var template = Text(props, "template");
        string? converted = null;
        if (!string.IsNullOrWhiteSpace(template))
        {
            converted = Template(template.Replace(EncodedData, "${message}", StringComparison.Ordinal)
                .Replace("${message.rawData}", "${message}", StringComparison.Ordinal), element);
            Info(element, "The HTML template was kept. PDF output renders it as text: line breaks follow paragraphs, rows and <br>, and styling, images and tables' borders are not drawn. Choose HTML output to keep the layout.");
        }
        return new DocumentDestination
        {
            Name = name,
            Directory = directory,
            FileName = Template(Text(props, "outputPattern") is { Length: > 0 } p ? p : "${messageId}.pdf", element),
            Format = DocumentFormat.Pdf,
            Template = converted,
            HtmlTemplate = converted is not null,
            PageSize = PageSizeOf(props, element),
        };
    }

    /// <summary>Mirth's page width and height as the nearest of A4 and Letter.</summary>
    private PageSize PageSizeOf(XElement? props, string element)
    {
        if (!double.TryParse(Text(props, "pageWidth"), NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
            || !double.TryParse(Text(props, "pageHeight"), NumberStyles.Float, CultureInfo.InvariantCulture, out var height))
            return PageSize.A4;
        var mm = (Text(props, "pageUnit") ?? "INCHES").ToUpperInvariant() switch
        {
            "MM" => 1.0,
            "CM" => 10.0,
            "TWIPS" => 25.4 / 1440,
            _ => 25.4,
        };
        (width, height) = (width * mm, height * mm);
        static bool Near(double w, double h, double pw, double ph) => Math.Abs(w - pw) < 3 && Math.Abs(h - ph) < 3;
        if (Near(width, height, 215.9, 279.4)) return PageSize.Letter;
        if (Near(width, height, 210, 297)) return PageSize.A4;
        Warn(element, string.Create(CultureInfo.InvariantCulture, $"Mirth's page was {width:0} x {height:0} mm. Switchboard writes A4 or Letter pages; A4 is used."));
        return PageSize.A4;
    }
}
