using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// What the viewer reads of files at one stop: of the working tree, or of one commit and one comparison. Another stop is another source.
/// An exception is a failed read; the viewer catches and logs it.
/// </summary>
public interface IFileViewerSource
{
    /// <summary>Tells one stop from another: "Now", or the short id of the commit. Also for "shown as at", unless <see cref="ViewerDocument.StopName"/> says something else.</summary>
    string Name { get; }

    /// <summary>What a commit is compared with, as its button says. Null at Now.</summary>
    string? Comparison { get; }

    /// <summary>True for a commit: what was read there is not read again. Only a read that failed is, by Retry or after <see cref="Renewed"/>.</summary>
    bool IsFixed { get; }

    /// <summary>The repository with this id could not be read, and now somebody asked again and it could. Who adds a handler removes it in Dispose.</summary>
    event Action<int>? Renewed;

    /// <summary>
    /// The file as this stop has it: its diff, or its text when it did not change here. A file that was renamed here comes with its new
    /// path. <see cref="HistoricalOutcome.FileMissing"/> has for its error what the note says, without the end "shown as at".
    /// </summary>
    /// <param name="isRetry">The person asked again after a failure. What failed before is read again then, also when others share it.</param>
    Task<ViewerAnswer<ViewerDocument>> OpenAsync(ViewerFile file, bool isRetry, CancellationToken cancellationToken);

    /// <summary>What became of the uncommitted changes that the person reads. Always null for a commit, where nothing changes.</summary>
    /// <param name="readAt"><see cref="ViewerDocument.ReadAt"/> of the text on screen. Null has no news.</param>
    /// <returns>Null only when it is known that no commit took them until now.</returns>
    Task<ViewerNews?> FindNewsAsync(ViewerFile file, string? readAt, CancellationToken cancellationToken);
}

/// <summary>
/// One file as one stop has it. It renders itself and follows its own links, so that a text that stays on screen at a stop without the
/// file goes on working as what it is.
/// </summary>
public abstract class ViewerDocument
{
    public required ViewerFile File { get; init; }

    /// <summary>Both sides are the same text for a file that did not change.</summary>
    public required GitDiffDocument Diff { get; init; }

    /// <summary>What to know about the content, for a person.</summary>
    public string? Note { get; init; }

    /// <summary>"not changed here", or null for a file that has changes here. Without changes there is no mode "Changes" and no "Before".</summary>
    public string? Label { get; init; }

    /// <summary>
    /// For "shown as at": where the repository of the file was at this stop. The stop itself can be a commit of another repository, in which nobody finds the file.
    /// Null when the name of the stop says it.
    /// </summary>
    public string? StopName { get; init; }

    public required string BeforeLabel { get; init; }
    public required string AfterLabel { get; init; }

    /// <summary>
    /// For an uncommitted change: the last commit when it was read, empty before the first one. The page keeps it, so that after a reload
    /// it is still found which commit took the changes. Null for everything else. The viewer puts an older one here as long as it is not known
    /// whether a commit after that one took them: a commit that is passed over here is never found again.
    /// </summary>
    public string? ReadAt { get; set; }

    /// <summary>Names the text for the place in it: the same file at another stop has the same one.</summary>
    public string PlaceKey => $"{File.RepositoryId}/{File.Path}";

    /// <summary>False only for the files in the folder: everything else can come from anybody, and its diagrams load nothing.</summary>
    public abstract bool IsIsolated { get; }

    /// <summary>The preview, only for a markdown file with text.</summary>
    public abstract Task<ViewerAnswer<ViewerRendering>> RenderAsync(MarkdownProsePreviewMode mode, CancellationToken cancellationToken);

    /// <param name="href">As the preview has it. Links with a scheme do not come here.</param>
    /// <param name="mode">Of the preview with the link.</param>
    public abstract Task<ViewerAnswer<ViewerLink>> FollowLinkAsync(string href, MarkdownProsePreviewMode mode, CancellationToken cancellationToken);
}

/// <param name="Html">Null when the document is too large for a preview.</param>
/// <param name="TooLarge">For a person, when it is: the source is shown then.</param>
public sealed record ViewerRendering(string? Html, string? TooLarge = null);

/// <summary>Where a link leads. One that opens nothing has a <paramref name="Message"/> that says why.</summary>
/// <param name="Document">Another file, with or without changes at this stop. Null stays in the document on screen.</param>
/// <param name="Heading">To go to, in <paramref name="Document"/> or in the one on screen.</param>
public sealed record ViewerLink(ViewerDocument? Document, string? Heading, string? Message = null);

public enum ViewerNewsKind
{
    /// <summary>A commit took the changes. The button is "Show the commit".</summary>
    Committed,

    /// <summary>Discarded, or gone in another way. The button is "Close".</summary>
    NoChanges,

    /// <summary>The file has changes, or can have them because the scan failed, and whether a commit took the older ones is not known. Nothing is said, and the newest text is shown.</summary>
    NotKnownYet,
}

/// <param name="Text">For a person.</param>
/// <param name="Sha">The commit, for <see cref="ViewerNewsKind.Committed"/>.</param>
/// <param name="Path">What the file is called in that commit.</param>
/// <param name="IsKnown">False while nobody knows whether a commit took the changes. It decides only what is said: the next revision of the page asks again from the same commit.</param>
/// <param name="HasNewText">For <see cref="ViewerNewsKind.NotKnownYet"/>: the folder differs from the last commit. A text that is read now is the newest state, and no commit until now is news for it.</param>
public sealed record ViewerNews(string Text, ViewerNewsKind Kind, string? Sha = null, string? Path = null, bool IsKnown = true, bool HasNewText = false);
