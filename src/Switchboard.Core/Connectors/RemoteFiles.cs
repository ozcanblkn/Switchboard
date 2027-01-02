using System.Text.RegularExpressions;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

/// <summary>Path handling shared by the SFTP, FTP and S3 connectors, which all use '/' whatever the local platform.</summary>
internal static class RemoteFiles
{
    /// <summary>A shell glob (<c>*.hl7</c>, <c>ORU_??.txt</c>) as an anchored regex.</summary>
    public static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static string Join(string directory, string name) => directory.TrimEnd('/') + "/" + name;

    /// <summary>Renders a file name template. Values are sanitised so a field cannot add path separators; the template
    /// itself may use '/' for subdirectories, but not '..', empty segments or an absolute path.</summary>
    public static string? RenderName(string template, MessageContext context, out string name)
    {
        name = Template.Render(template, context, v => Regex.Replace(v, @"[/\\:*?""<>|\x00-\x1f]", "_", RegexOptions.None, TimeSpan.FromMilliseconds(100)));
        return name.Split('/').Any(part => part is ".." or "") || name.StartsWith('/') ? $"File name '{name}' leaves the target directory." : null;
    }

    /// <summary>A name next to <paramref name="name"/> that carries a timestamp, for moving a file where one of the same name already exists.</summary>
    public static string Stamped(string name) =>
        $"{Path.GetFileNameWithoutExtension(name)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}{Path.GetExtension(name)}";
}
