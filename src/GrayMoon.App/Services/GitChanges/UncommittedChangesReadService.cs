using System.Runtime.CompilerServices;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// <see cref="IUncommittedChangesReadService"/>: the list is the stored one of the last scan, the same as on the map; the files are read when
/// they are opened. The side before is a commit and comes from the reads of commits.
/// </summary>
public sealed class UncommittedChangesReadService(
    BranchActivityProjectionStore projections,
    PendingFilesReader pending,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceBranchActivityOperations activity,
    IHistoricalChangesReadService commits) : IUncommittedChangesReadService
{
    public async Task<HistoricalAnswer<HistoricalMoment>> OpenAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default)
    {
        if (await projections.FindRepositoryNameAsync(workspaceId, contextId.Value, repositoryId, cancellationToken) is not { } name)
            return new(HistoricalOutcome.NotFound, Error: "This context has no such repository.");

        return new(HistoricalOutcome.Ok, new HistoricalMoment
        {
            WorkspaceId = workspaceId,
            ContextId = contextId,
            Repositories = [],
            Commit = new HistoricalCommit { RepositoryId = repositoryId, RepositoryName = name, Sha = HistoricalRange.Folder, Subject = "Uncommitted", Author = "" },
        });
    }

    public async IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
        HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyList<int>? repositories = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = await pending.ReadAsync(moment.WorkspaceId, moment.ContextId.Value, moment.Commit.RepositoryId, cancellationToken);
        var range = new HistoricalRange(moment.Commit.RepositoryId, moment.Commit.RepositoryName, list?.HeadSha, HistoricalRange.Folder);
        yield return list switch
        {
            null => new(range, HistoricalOutcome.NotFound, [], "It has no folder in this context."),
            { Entries: { } entries } => new(range, HistoricalOutcome.Ok, [.. entries.Select(ToChange)]) { Uncommitted = entries.ToDictionary(e => e.Path, ToFile, StringComparer.Ordinal) },
            { State: nameof(BranchActivityPendingState.TooMany) } => new(range, HistoricalOutcome.Failed, [], "It has too many uncommitted files to list them here."),
            _ => new(range, HistoricalOutcome.Failed, [], "The status of its files is not known now."),
        };
    }

    public Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default) =>
        activity.GetPendingDiffAsync(moment.WorkspaceId, moment.ContextId, file.Range.RepositoryId, file.Change.Path, file.Change.OriginalPath, cancellationToken);

    public Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default) =>
        side.Sha == HistoricalRange.Folder
            ? activity.GetPendingFileAsync(moment.WorkspaceId, moment.ContextId, side.RepositoryId, side.Path, cancellationToken)
            : commits.GetFileAsync(moment, side, cancellationToken);

    public async Task<UncommittedEndAnswer> FindEndAsync(HistoricalMoment moment, string path, string? fromSha, string? toSha, CancellationToken cancellationToken = default)
    {
        if (fromSha == toSha)
            return new(null);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var history = await db.WorkspaceGitContextBranchHistories.AsNoTracking()
            .Where(h => h.WorkspaceFeatureContextId == moment.ContextId.Value && h.WorkspaceRepository!.RepositoryId == moment.Commit.RepositoryId)
            .Select(h => new { h.Id, h.TipSha, h.AnchorSha, h.State })
            .FirstOrDefaultAsync(cancellationToken);
        // The same as the map goes by when it lets go of the files that were committed.
        if (history is null || history.TipSha != toSha)
            return new(null, IsKnown: history?.State is BranchHistoryState.Failed or BranchHistoryState.Deferred);
        if (toSha is null)
            return new(null);

        // The step the file was read at. A commit that is not on the line any more was rewritten, and nothing says what came after it.
        var from = fromSha == history.AnchorSha
            ? 0
            : await db.WorkspaceGitContextCommits.Where(c => c.HistoryId == history.Id && c.Sha == fromSha).Select(c => c.SpineIndex).FirstOrDefaultAsync(cancellationToken);
        if (from is null)
            return new(null);

        var commit = await db.WorkspaceGitContextCommits
            .Where(c => c.HistoryId == history.Id && c.SpineIndex > from && c.Files.Any(f => f.Path == path || f.OriginalPath == path))
            .OrderByDescending(c => c.SpineIndex)
            .Select(c => new
            {
                c.Sha,
                // A file can be there under this path again, next to the one that was renamed from it.
                Path = c.Files.Where(f => f.Path == path || f.OriginalPath == path).OrderByDescending(f => f.Path == path).ThenBy(f => f.Seq).Select(f => f.Path).First(),
            })
            .FirstOrDefaultAsync(cancellationToken);
        return new(commit is null ? null : new(commit.Sha, commit.Path));
    }

    internal const string ConflictNote = "In conflict. The text is that of the folder, with the marks of the conflict when Git wrote them.";

    private static GitRevisionFileChange ToChange(ActivityPendingEntry entry) => new()
    {
        Path = entry.Path,
        OriginalPath = entry.OldPath,
        Kind = entry.Kind switch
        {
            "A" => GitChangeKind.Added,
            "D" => GitChangeKind.Deleted,
            "R" => GitChangeKind.Renamed,
            "C" => GitChangeKind.Copied,
            "T" => GitChangeKind.TypeChanged,
            _ => GitChangeKind.Modified,
        },
    };

    private static UncommittedFile ToFile(ActivityPendingEntry entry) => new(
        $"{entry.Kind}|{entry.IsConflicted}|{entry.Stamp}|{entry.OldPath}",
        entry.IsConflicted ? ConflictNote
            : entry is { IsStaged: true, IsChanged: true } ? "A part of this is staged. This is everything since the last commit."
            : null);
}
