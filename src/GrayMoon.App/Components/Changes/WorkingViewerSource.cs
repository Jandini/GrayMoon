using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Changes;

/// <summary>The files of one context as they are in the index and in the folder now.</summary>
public sealed class WorkingViewerSource(int workspaceId, WorkspaceFeatureContextId contextId, WorkingFileReader reader) : IFileViewerSource
{
    private const string Head = "(HEAD)";
    private const string Folder = "(Working Tree)";

    private WorkingFileReader Reader { get; } = reader;

    /// <summary>The last answer of <see cref="HasNewerTextAsync"/>: it is asked at every scan, and holds as long as the file and the last commit are the same.</summary>
    private ((int RepositoryId, string HeadSha, WorkingFileChange Change) Asked, bool HasNewerText)? _compared;

    public string Name => "Now";
    public bool IsFixed => false;
    public string? Comparison => null;

    /// <summary>Never raised: every scan is another revision of the page.</summary>
    public event Action<int>? Renewed
    {
        add { }
        remove { }
    }

    public async Task<ViewerAnswer<ViewerDocument>> OpenAsync(ViewerFile file, bool isRetry, CancellationToken cancellationToken)
    {
        if (await Reader.FindAsync(workspaceId, contextId, file.RepositoryId, file.Path, cancellationToken) is not { } state)
            return new(HistoricalOutcome.NotFound, Error: await Reader.GetReasonMissingAsync(contextId, file.RepositoryId, cancellationToken));
        if (state.Change is not { IsConflicted: false } change)
            return await OpenFolderAsync(file, state, cancellationToken);

        // The side that was open stays as long as the file has it.
        var isStaged = change.IsStaged && (file.IsStagedSide || !change.IsChanged);
        var answer = await Reader.GetSideAsync(workspaceId, contextId, file.RepositoryId, change, isStaged, cancellationToken);
        if (answer.Value is not { } diff)
            return new(answer.Outcome, Error: answer.Error);
        return new(HistoricalOutcome.Ok, new Document(this)
        {
            // The index has a file that was renamed in it under its new path already.
            File = new(file.RepositoryId, change.Path, isStaged || !change.IsStaged ? change.OriginalPath : null, isStaged, Sha: null),
            Diff = diff.Document,
            Note = diff.Note,
            BeforeLabel = isStaged ? Head : "(Index)",
            AfterLabel = isStaged ? "(Index)" : Folder,
            ReadAt = state.HeadSha,
        });
    }

    /// <summary>A file in conflict has no side in the index that it could be compared with, and a file without a change has nothing in it.</summary>
    private async Task<ViewerAnswer<ViewerDocument>> OpenFolderAsync(ViewerFile file, WorkingFileState state, CancellationToken cancellationToken)
    {
        var path = state.Change?.Path ?? file.Path;
        var answer = await Reader.GetFolderAsync(workspaceId, contextId, file.RepositoryId, path, state.Change?.OriginalPath, cancellationToken);
        if (answer.Value is not { Document: var diff } read)
            return new(answer.Outcome, Error: answer.Outcome == HistoricalOutcome.FileMissing ? "Not in the folder" : answer.Error);

        // A change that no scan found yet looks like a file without one, so the texts decide. Only where they cannot be compared the scan is all there is to know.
        var isSame = state.Change is null && IsSame(read);
        var isUnclear = state is { Change: null, IsKnown: true } && !isSame && !IsComparable(diff);
        var isUnchanged = isSame || isUnclear;
        return new(HistoricalOutcome.Ok, new Document(this)
        {
            File = new(file.RepositoryId, path, state.Change?.OriginalPath, IsStagedSide: false, Sha: null),
            // Git does not count other line endings as a change: the text of the folder on both sides.
            Diff = !isUnchanged ? diff : diff with { OriginalContent = diff.ModifiedContent, OriginalSizeBytes = diff.ModifiedSizeBytes },
            Note = state.Change is not null ? string.Join(" ", new[] { UncommittedChangesReadService.ConflictNote, read.Note }.OfType<string>())
                : isUnchanged && read.Note == GitDiffDocument.SameTextNote ? null : read.Note,
            Label = isSame ? "not changed here" : isUnclear ? "no changes known" : null,
            BeforeLabel = isUnchanged ? Folder : Head,
            AfterLabel = Folder,
            // What a good scan does not know as a change cannot be missed by the next one.
            ReadAt = isUnchanged || state is { Change: null, IsKnown: true } ? null : state.HeadSha,
        });
    }

    /// <summary>False for a file on both sides of which the texts are not there, or which the last commit has only as a pointer.</summary>
    private static bool IsComparable(GitDiffDocument diff) => diff.State switch
    {
        GitDiffContentState.Normal => !(diff.OriginalContent ?? string.Empty).StartsWith(RevisionAssetSource.LfsPointerStart, StringComparison.Ordinal),
        GitDiffContentState.Binary or GitDiffContentState.TooLarge or GitDiffContentState.UnsupportedEncoding => diff.OriginalSizeBytes is null || diff.ModifiedSizeBytes is null,
        _ => true,
    };

    public async Task<ViewerNews?> FindNewsAsync(ViewerFile file, string? readAt, CancellationToken cancellationToken)
    {
        if (readAt is null || await Reader.FindAsync(workspaceId, contextId, file.RepositoryId, file.Path, cancellationToken) is not { } state)
            return null;
        // Without a scan nothing says that a change is gone.
        if (!state.IsKnown)
            return new(string.Empty, ViewerNewsKind.NotKnownYet, IsKnown: false);
        var answer = await Reader.FindEndAsync(workspaceId, contextId, file.RepositoryId, file.Path, readAt, state.HeadSha, cancellationToken);
        if (answer.End is { } end)
        {
            var hasNew = state.Change is { } change && await HasNewerTextAsync(file.RepositoryId, state.HeadSha, change, cancellationToken);
            return new(hasNew ? "This file was committed, and it has new changes" : "This file was committed", ViewerNewsKind.Committed, end.Sha, end.Path);
        }

        // Git reads the list of the files before the last commit, so a scan during a commit still has the change that this commit took.
        return state.Change is null ? new("No uncommitted changes any more", ViewerNewsKind.NoChanges, IsKnown: answer.IsKnown)
            : answer.IsKnown ? null
            : new(string.Empty, ViewerNewsKind.NotKnownYet, IsKnown: false, HasNewText: await HasNewerTextAsync(file.RepositoryId, state.HeadSha, state.Change, cancellationToken));
    }

    /// <summary>Whether the folder has more than the last commit, for a file that the list has a change of. False when it could not be read: nothing says so then.</summary>
    private async Task<bool> HasNewerTextAsync(int repositoryId, string headSha, WorkingFileChange change, CancellationToken cancellationToken)
    {
        if (change.IsConflicted)
            return true;
        var asked = (repositoryId, headSha, change);
        if (change.Stamp is not null && _compared is { } last && last.Asked == asked)
            return last.HasNewerText;
        if ((await Reader.GetFolderAsync(workspaceId, contextId, repositoryId, change.Path, change.OriginalPath, cancellationToken)).Value is not { } read)
            return false;
        var hasNewerText = !IsSame(read);
        _compared = (asked, hasNewerText);
        return hasNewerText;
    }

    private static bool IsSame(GitRevisionFileDiff read) => read.Document is { State: GitDiffContentState.Normal } diff
        && (diff.OriginalContent == diff.ModifiedContent || read.Note == GitDiffDocument.SameTextNote);

    private sealed class Document(WorkingViewerSource source) : ViewerDocument
    {
        public override bool IsIsolated => false;

        /// <summary>A link and an image of the side before are named from where the file was then.</summary>
        private string PathIn(MarkdownProsePreviewMode mode) => mode == MarkdownProsePreviewMode.Before ? File.OriginalPath ?? File.Path : File.Path;

        public override async Task<ViewerAnswer<ViewerRendering>> RenderAsync(MarkdownProsePreviewMode mode, CancellationToken cancellationToken)
        {
            var result = await source.RenderAsync(this, PathIn(mode), mode, cancellationToken);
            return result switch
            {
                { Success: true } => new(HistoricalOutcome.Ok, new ViewerRendering(result.Html ?? string.Empty)),
                { TooLarge: true } => new(HistoricalOutcome.Ok, new ViewerRendering(null, result.ErrorMessage)),
                _ => new(HistoricalOutcome.Failed, Error: result.ErrorMessage),
            };
        }

        public override async Task<ViewerAnswer<ViewerLink>> FollowLinkAsync(string href, MarkdownProsePreviewMode mode, CancellationToken cancellationToken)
        {
            var path = PathIn(mode == MarkdownProsePreviewMode.Changes && source.Reader.IsBeforeLink(href) ? MarkdownProsePreviewMode.Before : mode);
            var target = MarkdownLinkResolver.Resolve(path, href);
            switch (target.Kind)
            {
                case MarkdownLinkKind.Markdown when target.FilePath != File.Path && target.FilePath != path:
                    var opened = await source.OpenAsync(new(File.RepositoryId, target.FilePath!, null, File.IsStagedSide, Sha: null), isRetry: false, cancellationToken);
                    return opened.Value is { } document ? new(HistoricalOutcome.Ok, new ViewerLink(document, target.Fragment))
                        : opened.Outcome == HistoricalOutcome.FileMissing ? Said($"{target.FilePath} is not in the folder.")
                        : new(opened.Outcome, Error: opened.Error);
                case MarkdownLinkKind.Markdown or MarkdownLinkKind.Heading:
                    return new(HistoricalOutcome.Ok, new ViewerLink(null, target.Fragment));
                case MarkdownLinkKind.NotMarkdown:
                    return Said($"{target.FilePath} is not a markdown file, so it does not open in the Preview.");
                case MarkdownLinkKind.OutsideRepository:
                    return Said("The link points outside the repository.");
                default:
                    return Said(null);
            }
        }

        private static ViewerAnswer<ViewerLink> Said(string? message) => new(HistoricalOutcome.Ok, new ViewerLink(null, null, message));
    }

    private Task<MarkdownProseDiffResult> RenderAsync(ViewerDocument document, string path, MarkdownProsePreviewMode mode, CancellationToken cancellationToken) =>
        Reader.RenderAsync(workspaceId, contextId, document.File.RepositoryId, path, document.Diff, mode, document.File.OriginalPath, cancellationToken);
}
