using System.Security.Cryptography;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Marks the links of the side before in a document that shows both. The browser reports only the text of a link, and
/// <see cref="MarkdownLinkResolver"/> ignores a query, so the mark cannot change what the link points at. A document cannot choose the side of
/// a link, because it does not know the secret of who renders it.
/// </summary>
internal sealed class MarkdownBeforeLinks
{
    private const string Deleted = "del.diffdel, del.diffmod";
    private readonly string _mark = "gm-before=" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <param name="href">Of a document that <see cref="Mark"/> went over.</param>
    public bool IsBefore(string href)
    {
        var path = href.Split('#', 2)[0];
        var query = path.IndexOf('?');
        return query >= 0 && path[(query + 1)..].Split('&').Contains(_mark);
    }

    /// <summary>A deleted link, and a link whose whole text is deleted because only its address changed, is one of the side before. The sanitizer runs after this.</summary>
    public string Mark(string html)
    {
        if (!html.Contains("<a ", StringComparison.Ordinal))
            return html;

        var body = new HtmlParser().ParseDocument("<body>" + html).Body!;
        foreach (var link in body.QuerySelectorAll("a[href]"))
        {
            var isBefore = IsInDeleted(link)
                || (link.QuerySelector(Deleted) is not null
                    && link.ChildNodes.All(n => (n is IElement e && e.Matches(Deleted)) || (n is IText && string.IsNullOrWhiteSpace(n.TextContent))));
            var href = link.GetAttribute("href")!.Trim();
            if (!isBefore || MarkdownLinkResolver.Resolve(string.Empty, href).Kind is MarkdownLinkKind.External or MarkdownLinkKind.Heading)
                continue;

            var parts = href.Split('#', 2);
            link.SetAttribute("href", $"{parts[0]}{(parts[0].Contains('?') ? '&' : '?')}{_mark}{(parts.Length > 1 ? "#" + parts[1] : "")}");
        }

        return body.InnerHtml;
    }

    private static bool IsInDeleted(IElement element) => element.Closest(Deleted + ", .markdown-diff-all-del") is not null;

    /// <summary>
    /// Names the images of the side before so that they are found from where the document is now. One that was outside the repository loses its
    /// address, because from here the same text can name another image. The sanitizer runs after this.
    /// </summary>
    /// <param name="from">The path of the document before.</param>
    /// <param name="to">The path that the images are looked up from.</param>
    public static string PlaceImages(string html, string from, string to)
    {
        var (folder, here) = (MarkdownLinkResolver.DirectoryOf(from), MarkdownLinkResolver.DirectoryOf(to));
        if (folder == here || !html.Contains("<img", StringComparison.Ordinal))
            return html;

        var toRoot = string.Concat(here.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(_ => "../"));
        var body = new HtmlParser().ParseDocument("<body>" + html).Body!;
        foreach (var image in body.QuerySelectorAll("img[src]").Where(IsInDeleted))
        {
            var src = image.GetAttribute("src")!.Trim();
            if (src.StartsWith('/') || MarkdownLinkResolver.Resolve(from, src).Kind is MarkdownLinkKind.External or MarkdownLinkKind.Heading)
                continue;

            if (MarkdownLinkResolver.CombinePath(folder, src.Split('#', '?')[0].Replace('\\', '/')) is { } path)
                image.SetAttribute("src", toRoot + path);
            else
                image.RemoveAttribute("src");
        }

        return body.InnerHtml;
    }
}
