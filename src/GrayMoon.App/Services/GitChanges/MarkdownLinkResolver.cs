using System.Text.RegularExpressions;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>What a link in the Git Changes markdown Preview points at.</summary>
public enum MarkdownLinkKind
{
    /// <summary>Empty, or a link with a scheme (<c>https:</c>, <c>mailto:</c>) or a host (<c>//host</c>). Never a repository file.</summary>
    External,

    /// <summary>Only a heading of the document it is in (<c>#setup</c>).</summary>
    Heading,

    /// <summary>A markdown file inside the repository.</summary>
    Markdown,

    /// <summary>A file inside the repository that is not markdown.</summary>
    NotMarkdown,

    /// <summary>A path that climbs above the repository root.</summary>
    OutsideRepository,
}

/// <param name="Kind">What the link points at.</param>
/// <param name="FilePath">Repository-relative path with forward slashes; set for <see cref="MarkdownLinkKind.Markdown"/> and <see cref="MarkdownLinkKind.NotMarkdown"/>.</param>
/// <param name="Fragment">Decoded heading id without the <c>#</c>; null when the link names none.</param>
public sealed record MarkdownLinkTarget(MarkdownLinkKind Kind, string? FilePath, string? Fragment);

/// <summary>
/// Resolves the links of a previewed markdown file to repository-relative paths. It only works on the text of the
/// link: whether the file exists, and that the path stays inside the repository on disk, is decided by the Worker.
/// </summary>
public static partial class MarkdownLinkResolver
{
    /// <summary>
    /// Extensions treated as markdown on Changes. Includes Cursor rules (<c>.mdc</c>) and the
    /// older aliases recognized by GitHub Linguist, VS Code, Pandoc, and Docusaurus.
    /// </summary>
    private static readonly HashSet<string> MarkdownExtensions = new(StringComparer.OrdinalIgnoreCase)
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

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*:")]
    private static partial Regex Scheme();

    public static bool IsMarkdownPath(string path) =>
        MarkdownExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Resolves <paramref name="href"/> as written in <paramref name="currentFilePath"/> (repository-relative).
    /// A relative path starts at the directory of that file; a path that starts with <c>/</c> starts at the
    /// repository root, as it does on GitHub.
    /// </summary>
    public static MarkdownLinkTarget Resolve(string currentFilePath, string? href)
    {
        var link = (href ?? string.Empty).Trim();
        if (link.Length == 0 || link.StartsWith("//", StringComparison.Ordinal) || Scheme().IsMatch(link))
        {
            return new MarkdownLinkTarget(MarkdownLinkKind.External, null, null);
        }

        string? fragment = null;
        var hash = link.IndexOf('#');
        if (hash >= 0)
        {
            fragment = Decode(link[(hash + 1)..]);
            link = link[..hash];
            if (fragment.Length == 0)
            {
                fragment = null;
            }
        }

        var query = link.IndexOf('?');
        if (query >= 0)
        {
            link = link[..query];
        }

        var path = Decode(link).Replace('\\', '/').Trim();
        if (path.Length == 0)
        {
            return new MarkdownLinkTarget(MarkdownLinkKind.Heading, null, fragment);
        }

        var directory = path.StartsWith('/')
            ? string.Empty
            : DirectoryOf(currentFilePath);

        var resolved = CombinePath(directory, path);
        if (resolved is null)
        {
            return new MarkdownLinkTarget(MarkdownLinkKind.OutsideRepository, null, fragment);
        }

        return new MarkdownLinkTarget(
            IsMarkdownPath(resolved) ? MarkdownLinkKind.Markdown : MarkdownLinkKind.NotMarkdown,
            resolved,
            fragment);
    }

    /// <summary>The repository-relative directory of a file, with forward slashes; empty for a file at the root.</summary>
    public static string DirectoryOf(string filePath)
    {
        var normalized = filePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? string.Empty : normalized[..slash];
    }

    /// <summary>
    /// Joins a repository-relative directory and a path and removes <c>.</c> and <c>..</c> segments. Null when the
    /// result is empty or climbs above the repository root.
    /// </summary>
    public static string? CombinePath(string directory, string path)
    {
        var combined = string.IsNullOrEmpty(directory)
            ? path
            : $"{directory.TrimEnd('/')}/{path}";

        var segments = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(part);
        }

        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    // A link is written percent-encoded ("My%20Notes.md"); text that is not valid encoding is kept as written.
    private static string Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
