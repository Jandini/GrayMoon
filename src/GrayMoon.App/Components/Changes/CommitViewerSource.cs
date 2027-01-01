using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// The files as one commit has them, compared as its changes say. It reads commits only, and never the folder: what it asks
/// names full commit ids.
/// </summary>
/// <param name="changes">Null only for <see cref="WithoutChanges"/>.</param>
public sealed class CommitViewerSource(CommitChangesReader? changes, IHistoricalChangesReadService reader, HistoricalMarkdownRenderer documents) : IFileViewerSource
{
    private HistoricalMoment Moment { get; init; } = changes?.Moment!;
    private HistoricalMarkdownRenderer Documents { get; } = documents;

    /// <summary>The files as the commit has them, and nothing of what it changed.</summary>
    internal static CommitViewerSource WithoutChanges(HistoricalMoment moment, IHistoricalChangesReadService reader, HistoricalMarkdownRenderer documents) =>
        new(null, reader, documents) { Moment = moment };

    public string Name => Short(Moment.Commit.Sha);
    public bool IsFixed => true;
    public string? Comparison => changes is null ? null : changes.Comparison == HistoricalComparison.BranchToHere ? "Branch to here" : "This commit";

    public event Action<int>? Renewed
    {
        add
        {
            if (changes is not null)
                changes.Renewed += value;
        }
        remove
        {
            if (changes is not null)
                changes.Renewed -= value;
        }
    }

    public Task<ViewerNews?> FindNewsAsync(ViewerFile file, string? readAt, CancellationToken cancellationToken) => Task.FromResult<ViewerNews?>(null);

    public async Task<ViewerAnswer<ViewerDocument>> OpenAsync(ViewerFile file, bool isRetry, CancellationToken cancellationToken)
    {
        if (isRetry)
            _ = changes?.RetryAsync(file.RepositoryId);
        if (await ChangesOfAsync(file.RepositoryId, cancellationToken) is { } answer)
        {
            if (answer.Outcome != HistoricalOutcome.Ok)
                return new(answer.Outcome, Error: answer.Error);
            // A file can be there under this path again, next to the one that was renamed from it.
            var change = answer.Files.FirstOrDefault(f => f.Path == file.Path)
                ?? answer.Files.FirstOrDefault(f => f.Kind == GitChangeKind.Renamed && f.OriginalPath == file.Path);
            if (change is not null)
                return await OpenChangedAsync(new HistoricalFile(answer.Range, change), cancellationToken);
        }

        if (file.RepositoryId == Moment.Commit.RepositoryId)
            return await OpenUnchangedAsync(new(file.RepositoryId, Moment.Commit.Sha, file.Path, HistoricalSideKind.After), cancellationToken);
        if (Moment.Commit.IsSideCommit)
            return Missing("A merge brought this commit in, and it says nothing about other repositories");

        var repository = Moment.Repositories.FirstOrDefault(r => r.RepositoryId == file.RepositoryId);
        if ((repository?.Sha ?? repository?.StartSha) is { } sha)
            return await OpenUnchangedAsync(new(file.RepositoryId, sha, file.Path, HistoricalSideKind.After), cancellationToken);
        return Missing(repository?.Notice is null ? NotInThisCommit : "Not known at this commit");
    }

    internal const string NotInThisCommit = "Not in this commit";
    internal const string StartOfTheBranch = "the start of the branch";

    private string StopNameOf(int repositoryId, string sha) =>
        changes is null || Moment.Repositories.Any(r => r.RepositoryId == repositoryId && r.Sha is null) ? StartOfTheBranch : Short(sha);

    /// <summary>Null for a repository that takes no part in the comparison.</summary>
    private Task<HistoricalRepositoryChanges?> ChangesOfAsync(int repositoryId, CancellationToken cancellationToken) =>
        changes?.GetAsync(repositoryId, cancellationToken) ?? Task.FromResult<HistoricalRepositoryChanges?>(null);

    private static ViewerAnswer<ViewerDocument> Missing(string error) => new(HistoricalOutcome.FileMissing, Error: error);

    private async Task<ViewerAnswer<ViewerDocument>> OpenChangedAsync(HistoricalFile file, CancellationToken cancellationToken)
    {
        var answer = await reader.GetFileDiffAsync(Moment, file, cancellationToken);
        if (answer.Value is not { } diff)
            return new(answer.Outcome, Error: answer.Error);

        return new(HistoricalOutcome.Ok, new Document(this, file, unchanged: null)
        {
            File = FileAt(file.Range.RepositoryId, file.Change.Path, file.Change.OriginalPath),
            Diff = diff.Document,
            Note = diff.Note,
            StopName = StopNameOf(file.Range.RepositoryId, file.Range.ToSha),
            BeforeLabel = file.Range.FromSha is not { } from ? "(nothing before)"
                : changes?.Comparison == HistoricalComparison.ThisCommit ? $"({Short(from)}, parent)"
                : $"({Short(from)}, start of the branch)",
            AfterLabel = $"({Short(file.Range.ToSha)})",
        });
    }

    /// <summary>The commit compared with itself, so that the Worker decides about a file without changes what it decides about a diff.</summary>
    private async Task<ViewerAnswer<ViewerDocument>> OpenUnchangedAsync(HistoricalSide side, CancellationToken cancellationToken)
    {
        var file = new HistoricalFile(new HistoricalRange(side.RepositoryId, string.Empty, side.Sha, side.Sha), new GitRevisionFileChange { Kind = GitChangeKind.Modified, Path = side.Path });
        var answer = await reader.GetFileDiffAsync(Moment, file, cancellationToken);
        if (answer.Value is not { } text)
            return answer.Outcome == HistoricalOutcome.FileMissing ? Missing(NotInThisCommit) : new(answer.Outcome, Error: answer.Error);

        return new(HistoricalOutcome.Ok, new Document(this, file, side)
        {
            File = FileAt(side.RepositoryId, side.Path, null),
            Diff = text.Document,
            Note = text.Note,
            StopName = StopNameOf(side.RepositoryId, side.Sha),
            // At the end of a shallow clone the commit has a parent that nobody here can read.
            Label = Moment.Commit.IsParentMissing && side.Sha == Moment.Commit.Sha ? "its changes are not known" : "not changed here",
            BeforeLabel = $"({Short(side.Sha)})",
            AfterLabel = $"({Short(side.Sha)})",
        });
    }

    private ViewerFile FileAt(int repositoryId, string path, string? originalPath) => new(repositoryId, path, originalPath, IsStagedSide: false, Moment.Commit.Sha);

    private static string Short(string sha) => sha[..Math.Min(7, sha.Length)];

    /// <param name="unchanged">The side that is shown alone, for a file without changes.</param>
    private sealed class Document(CommitViewerSource source, HistoricalFile file, HistoricalSide? unchanged) : ViewerDocument
    {
        public override bool IsIsolated => true;

        public override async Task<ViewerAnswer<ViewerRendering>> RenderAsync(MarkdownProsePreviewMode mode, CancellationToken cancellationToken)
        {
            var result = unchanged is null
                ? await source.Documents.RenderAsync(source.Moment, file, Diff, mode, cancellationToken)
                : await source.Documents.RenderAsync(source.Moment, unchanged, Diff.ModifiedContent ?? string.Empty, cancellationToken);
            return result switch
            {
                { Success: true } => new(HistoricalOutcome.Ok, new ViewerRendering(result.Html ?? string.Empty)),
                { TooLarge: true } => new(HistoricalOutcome.Ok, new ViewerRendering(null, result.ErrorMessage)),
                _ => new(HistoricalOutcome.Failed, Error: result.ErrorMessage),
            };
        }

        public override async Task<ViewerAnswer<ViewerLink>> FollowLinkAsync(string href, MarkdownProsePreviewMode mode, CancellationToken cancellationToken)
        {
            // With both sides in the preview a link of the side before is marked. It leads to what was there before.
            var isBefore = unchanged is null && (mode == MarkdownProsePreviewMode.Before || (mode == MarkdownProsePreviewMode.Changes && source.Documents.IsBeforeLink(href)));
            if ((unchanged ?? (isBefore ? file.Before ?? file.After : file.After ?? file.Before)) is not { } shown)
                return Said(null);

            var target = MarkdownLinkResolver.Resolve(shown.Path, href);
            return target.Kind switch
            {
                MarkdownLinkKind.Markdown when target.FilePath != shown.Path => await source.OpenLinkedAsync(shown with { Path = target.FilePath! }, target.Fragment, cancellationToken),
                MarkdownLinkKind.Markdown or MarkdownLinkKind.Heading => new(HistoricalOutcome.Ok, new ViewerLink(null, target.Fragment)),
                MarkdownLinkKind.NotMarkdown => Said($"{target.FilePath} is not a markdown file, so it does not open in the Preview."),
                MarkdownLinkKind.OutsideRepository => Said("The link points outside the repository."),
                _ => Said(null),
            };
        }
    }

    private static ViewerAnswer<ViewerLink> Said(string? message) => new(HistoricalOutcome.Ok, new ViewerLink(null, null, message));

    /// <summary>On the side of the document with the link: the changed file that has this side, or the file as that commit has it.</summary>
    private async Task<ViewerAnswer<ViewerLink>> OpenLinkedAsync(HistoricalSide side, string? heading, CancellationToken cancellationToken)
    {
        var answer = await ChangesOfAsync(side.RepositoryId, cancellationToken);
        if (answer is { Outcome: not HistoricalOutcome.Ok })
        {
            // A click asks again, the one on Retry too.
            _ = changes?.RetryAsync(side.RepositoryId);
            answer = await ChangesOfAsync(side.RepositoryId, cancellationToken);
            if (answer is { Outcome: HistoricalOutcome.WorkerUnavailable })
                return new(answer.Outcome, Error: answer.Error);
            if (answer is { Outcome: not HistoricalOutcome.Ok })
                return new(answer.Outcome, Error: $"Whether {side.Path} changed here is not known. {answer.Error}".TrimEnd());
        }

        var changed = answer?.Files.Select(f => new HistoricalFile(answer.Range, f)).FirstOrDefault(f => (side.Kind == HistoricalSideKind.Before ? f.Before : f.After) == side);
        var opened = changed is not null ? await OpenChangedAsync(changed, cancellationToken) : await OpenUnchangedAsync(side, cancellationToken);
        if (opened.Value is { } document)
        {
            return (document.Diff.ModifiedContent ?? string.Empty).StartsWith(RevisionAssetSource.LfsPointerStart, StringComparison.Ordinal) && changed is null
                ? Said($"{side.Path} is kept in Git LFS, and only a pointer to it is here.")
                : new(HistoricalOutcome.Ok, new ViewerLink(document, heading));
        }

        return opened.Outcome == HistoricalOutcome.FileMissing ? Said($"{side.Path} is not in commit {Short(side.Sha)}.") : new(opened.Outcome, Error: opened.Error);
    }
}
