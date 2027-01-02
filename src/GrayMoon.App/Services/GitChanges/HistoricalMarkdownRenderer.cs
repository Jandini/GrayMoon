using System.Security.Cryptography;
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

    private readonly MarkdownBeforeLinks _beforeLinks = new();

    /// <summary>
    /// Part of what this renderer writes into a document, so that a document cannot name an image as the renderer does. Not the one of the
    /// links, because the mark of a link is in the page for all to see.
    /// </summary>
    private readonly string _imageSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private string TokenPrefix => $"gm-image-{_imageSecret}-";

    /// <param name="href">Of a document this renderer made.</param>
    public bool IsBeforeLink(string href) => _beforeLinks.IsBefore(href);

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
            _ => _beforeLinks.Mark(prose.DiffRendered(before.Html!, after.Html!)),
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
}
