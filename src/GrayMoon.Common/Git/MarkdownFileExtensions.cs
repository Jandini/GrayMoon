namespace GrayMoon.Common.Git;

/// <summary>
/// The one list of file extensions GrayMoon treats as markdown: the Changes preview, the Documents catalog and
/// the link resolver all ask here. Includes Cursor rules (<c>.mdc</c>) and the older aliases recognized by
/// GitHub Linguist, VS Code, Pandoc and Docusaurus.
/// </summary>
public static class MarkdownFileExtensions
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md",
        ".markdown",
        ".mdown",
        ".mkdn",
        ".mkd",
        ".mdwn",
        ".mkdown",
        ".mdtxt",
        ".mdtext",
        ".markdn",
        ".mdc",
    };

    /// <summary>The extensions, each with its leading dot, lower case.</summary>
    public static IReadOnlyCollection<string> All => Extensions;

    /// <summary>True when the extension of <paramref name="path"/> is a markdown extension (case-insensitive).</summary>
    public static bool IsMarkdownPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        // Not Path.GetExtension: it throws on characters that are invalid on the App's OS but valid on the Worker's.
        var slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        var dot = path.LastIndexOf('.');
        return dot > slash && Extensions.Contains(path[dot..]);
    }
}
