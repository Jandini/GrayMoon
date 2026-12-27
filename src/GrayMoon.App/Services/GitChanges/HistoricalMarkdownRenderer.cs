using System.Security.Cryptography;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// The Preview of a markdown file between two commits. Each side is rendered on its own and gets its images from its own
/// commit and path before the two are compared: an image that was replaced under the same name is a difference, and a
/// deleted one is shown as it was. Nothing in the result makes the browser load anything.
/// </summary>
public sealed class HistoricalMarkdownRenderer
{
    private readonly IReviewSource reader;
    private readonly MarkdownProseDiffService prose;

    public HistoricalMarkdownRenderer(IHistoricalChangesReadService reader, MarkdownProseDiffService prose) : this(prose, reader)
    {
    }

    private HistoricalMarkdownRenderer(MarkdownProseDiffService prose, IReviewSource reader) => (this.prose, this.reader) = (prose, reader);

    /// <summary>One of its own that takes the images from there, and only from there. The links it marks are its own too.</summary>
    public HistoricalMarkdownRenderer ReadingFrom(IReviewSource source) => new(prose, source);

    /// <summary>
    /// Part of what this renderer writes into a document, so that a document can neither choose the side of a link nor name an
    /// image as the renderer does. Two, because the mark of a link is in the page for all to see.
    /// </summary>
    private readonly string _linkSecret = NewSecret();
    private readonly string _imageSecret = NewSecret();

    private static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// Marks a link of the side before in a document that shows both. The browser reports only the text of a link, and
    /// <see cref="MarkdownLinkResolver"/> ignores a query, so the mark cannot change what the link points at.
    /// </summary>
    private string BeforeMark => "gm-before=" + _linkSecret;
    private string TokenPrefix => $"gm-image-{_imageSecret}-";

    /// <param name="href">Of a document this renderer made.</param>
    public bool IsBeforeLink(string href)
    {
        var path = href.Split('#', 2)[0];
        var query = path.IndexOf('?');
        return query >= 0 && path[(query + 1)..].Split('&').Contains(BeforeMark);
    }

    /// <summary>One mode of the Preview of a changed file.</summary>
    public async Task<MarkdownProseDiffResult> RenderAsync(
        HistoricalMoment moment, HistoricalFile file, GitDiffDocument document, MarkdownProsePreviewMode mode, CancellationToken cancellationToken)
    {
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        var before = mode == MarkdownProsePreviewMode.After ? Empty : await RenderSideAsync(moment, file.Before, document.OriginalContent, images, cancellationToken);
        if (!before.Success)
            return before;
        var after = mode == MarkdownProsePreviewMode.Before ? Empty : await RenderSideAsync(moment, file.After, document.ModifiedContent, images, cancellationToken);
        if (!after.Success)
            return after;

        return Finish(mode switch
        {
            MarkdownProsePreviewMode.Before => before.Html!,
            MarkdownProsePreviewMode.After => after.Html!,
            _ => MarkBeforeLinks(prose.DiffRendered(before.Html!, after.Html!)),
        }, images);
    }

    /// <summary>A document of one commit that is shown on its own.</summary>
    public async Task<MarkdownProseDiffResult> RenderAsync(HistoricalMoment moment, HistoricalSide side, string markdown, CancellationToken cancellationToken)
    {
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = await RenderSideAsync(moment, side, markdown, images, cancellationToken);
        return result.Success ? Finish(result.Html!, images) : result;
    }

    private static MarkdownProseDiffResult Empty => new() { Success = true, Html = string.Empty };

    /// <summary>The HTML of one side with short names for its images. Not for the browser before <see cref="Finish"/>.</summary>
    private async Task<MarkdownProseDiffResult> RenderSideAsync(
        HistoricalMoment moment, HistoricalSide? side, string? markdown, Dictionary<string, string> images, CancellationToken cancellationToken)
    {
        if (side is null)
            return Empty;
        var result = prose.Render(null, markdown, MarkdownProsePreviewMode.After);
        return result.Success
            ? new MarkdownProseDiffResult
            {
                Success = true,
                Html = await RevisionImageEmbedder.EmbedSideAsync(
                    result.Html ?? string.Empty, side.Path, new RevisionAssetSource(reader, moment, side), TokenPrefix, images, cancellationToken),
            }
            : result;
    }

    /// <summary>
    /// The one way out, and the sanitizer is all of it. It has the rules of the preview of working changes and is stricter with
    /// addresses: an image is one of <paramref name="images"/>, by its whole name, and gets its data while the sanitizer writes
    /// it. Nothing else has an address but a link.
    /// </summary>
    internal MarkdownProseDiffResult Finish(string html, Dictionary<string, string> images)
    {
        var sanitizer = MarkdownProseDiffService.CreateSanitizer();
        sanitizer.AllowedSchemes.Remove("data");
        sanitizer.FilterUrl += (_, url) =>
        {
            if (url.Tag?.LocalName != "a")
                url.SanitizedUrl = url.Tag?.LocalName == "img" ? images.GetValueOrDefault(url.OriginalUrl) : null;
        };
        return new() { Success = true, Html = sanitizer.Sanitize(html) };
    }

    /// <summary>A deleted link, and a link whose whole text is deleted because only its address changed, is one of the side before.</summary>
    private string MarkBeforeLinks(string html)
    {
        if (!html.Contains("<a ", StringComparison.Ordinal))
            return html;

        const string Deleted = "del.diffdel, del.diffmod";
        var body = new HtmlParser().ParseDocument("<body>" + html).Body!;
        foreach (var link in body.QuerySelectorAll("a[href]"))
        {
            var isBefore = link.Closest(Deleted + ", .markdown-diff-all-del") is not null
                || (link.QuerySelector(Deleted) is not null
                    && link.ChildNodes.All(n => (n is IElement e && e.Matches(Deleted)) || (n is IText && string.IsNullOrWhiteSpace(n.TextContent))));
            var href = link.GetAttribute("href")!.Trim();
            if (!isBefore || MarkdownLinkResolver.Resolve(string.Empty, href).Kind is MarkdownLinkKind.External or MarkdownLinkKind.Heading)
                continue;

            var parts = href.Split('#', 2);
            link.SetAttribute("href", $"{parts[0]}{(parts[0].Contains('?') ? '&' : '?')}{BeforeMark}{(parts.Length > 1 ? "#" + parts[1] : "")}");
        }

        return body.InnerHtml;
    }
}
