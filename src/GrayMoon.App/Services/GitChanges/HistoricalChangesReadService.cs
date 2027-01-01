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

/// <summary><see cref="IHistoricalChangesReadService"/>: the stored history says which commits a moment is, the Worker reads them.</summary>
public sealed class HistoricalChangesReadService(
    BranchActivityProjectionStore projections, IDbContextFactory<AppDbContext> dbContextFactory, GitRevisionWorkerClient worker, RevisionComparisonCache comparisons)
    : IHistoricalChangesReadService
{
    public async Task<HistoricalAnswer<HistoricalMoment>> OpenStepAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int stepIndex, CancellationToken cancellationToken = default)
    {
        var (outcome, projection) = await projections.GetAsync(workspaceId, contextId.Value, generation, cancellationToken);
        if (projection is null)
        {
            return outcome == ActivityOutcome.GenerationGone
                ? new(HistoricalOutcome.GenerationGone, Error: "The histories changed. Read the manifest again.")
                : new(HistoricalOutcome.NotFound, Error: "This Workspace has no such context.");
        }

        if (stepIndex < 0 || stepIndex >= projection.StepCount)
            return new(HistoricalOutcome.NotFound, Error: "There is no such step.");

        var sources = projection.Repositories.Where(r => r.Source is not null).Select(r => r.Source!.Value.HistoryId).ToList();
        // Only for the notices: the commits come from the projection alone, so a stored history that changed since changes none.
        Dictionary<int, WorkspaceGitContextBranchHistory> histories;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            histories = await db.WorkspaceGitContextBranchHistories.AsNoTracking().Where(h => sources.Contains(h.Id)).ToDictionaryAsync(h => h.Id, cancellationToken);

        var position = new int[projection.Repositories.Count];
        foreach (var passed in projection.Steps.AsSpan(0, stepIndex + 1))
            position[passed.Repository] = passed.Commit + 1;

        var repositories = new List<HistoricalRepository>(position.Length);
        for (var i = 0; i < position.Length; i++)
        {
            var timeline = projection.Repositories[i];
            var history = timeline.Source is { } source ? histories.GetValueOrDefault(source.HistoryId) : null;
            repositories.Add(new HistoricalRepository
            {
                RepositoryId = timeline.RepositoryId,
                Name = timeline.Name,
                AnchorSha = position[i] > 0 ? timeline.AnchorSha : null,
                Sha = position[i] > 0 ? timeline.Commits[position[i] - 1].Sha : null,
                StartSha = timeline.AnchorSha,
                IntegrationMergeCount = timeline.Commits.Take(position[i]).Count(c => c.Flags.HasFlag(BranchHistoryCommitFlags.IsIntegration)),
                Notice = NoticeFor(history),
            });
        }

        var step = projection.Steps[stepIndex];
        var line = projection.Repositories[step.Repository];
        var commit = line.Commits[step.Commit];
        return new(HistoricalOutcome.Ok, new HistoricalMoment
        {
            WorkspaceId = workspaceId,
            ContextId = contextId,
            Repositories = repositories,
            Commit = new HistoricalCommit
            {
                RepositoryId = line.RepositoryId,
                RepositoryName = line.Name,
                Sha = commit.Sha,
                ParentSha = step.Commit > 0 ? line.Commits[step.Commit - 1].Sha : repositories[step.Repository].AnchorSha,
                Subject = commit.Subject,
                Author = commit.AuthorName,
                CommittedAt = Utc(commit.CommittedAtUtc),
            },
        });
    }

    public async Task<HistoricalAnswer<HistoricalMoment>> OpenCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default)
    {
        if (await projections.GetCurrentAsync(workspaceId, contextId.Value, cancellationToken) is not { Projection: var projection })
            return new(HistoricalOutcome.NotFound, Error: "This Workspace has no such context.");

        var step = Array.FindIndex(projection.Steps, s => projection.Repositories[s.Repository] is var r && r.RepositoryId == repositoryId && r.Commits[s.Commit].Sha == sha);
        return step < 0
            ? new(HistoricalOutcome.NotFound, Error: "This commit is not a step of the branch.")
            : await OpenStepAsync(workspaceId, contextId, projection.Generation, step, cancellationToken);
    }

    public async Task<HistoricalAnswer<HistoricalMoment>> OpenSideCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default)
    {
        if (await projections.FindRepositoryNameAsync(workspaceId, contextId.Value, repositoryId, cancellationToken) is not { } name)
            return NoRepository<HistoricalMoment>();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var commit = await db.WorkspaceGitContextCommits.AsNoTracking().FirstOrDefaultAsync(
            c => c.Sha == sha && c.SpineIndex == null && c.History!.WorkspaceFeatureContextId == contextId.Value && c.History.WorkspaceRepository!.RepositoryId == repositoryId,
            cancellationToken);
        if (commit is null)
            return new(HistoricalOutcome.NotFound, Error: "No merge of this branch brought in such a commit.");

        return new(HistoricalOutcome.Ok, new HistoricalMoment
        {
            WorkspaceId = workspaceId,
            ContextId = contextId,
            Repositories = [],
            Commit = new HistoricalCommit
            {
                RepositoryId = repositoryId,
                RepositoryName = name,
                Sha = commit.Sha,
                ParentSha = commit.ParentShas.Split(' ', 2)[0] is { Length: > 0 } parent ? parent : null,
                IsParentMissing = commit.Flags.HasFlag(BranchHistoryCommitFlags.IsShallowBoundary),
                Subject = commit.Subject,
                Author = commit.AuthorName,
                CommittedAt = Utc(commit.CommittedAtUtc),
                IsSideCommit = true,
                MergedBySha = commit.MergedBySha,
            },
        });
    }

    public async Task<HistoricalAnswer<HistoricalMoment>> OpenStartAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default)
    {
        var current = await projections.GetCurrentAsync(workspaceId, contextId.Value, cancellationToken);
        if (current?.Projection.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is not { } timeline)
            return NoRepository<HistoricalMoment>();

        if (timeline.AnchorSha is not { } start)
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var history = timeline.Source is { } source
                ? await db.WorkspaceGitContextBranchHistories.AsNoTracking().FirstOrDefaultAsync(h => h.Id == source.HistoryId, cancellationToken)
                : null;
            return NoticeFor(history) is { } notice
                ? new(HistoricalOutcome.NotFound, Error: notice)
                : new(HistoricalOutcome.FileMissing, Error: "The branch started without files.");
        }

        return new(HistoricalOutcome.Ok, new HistoricalMoment
        {
            WorkspaceId = workspaceId,
            ContextId = contextId,
            Repositories = [],
            Commit = new HistoricalCommit { RepositoryId = repositoryId, RepositoryName = timeline.Name, Sha = start, Subject = "Start of the branch", Author = "" },
        });
    }

    public async Task<bool> IsOnBranchAsync(HistoricalMoment moment, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceGitContextCommits.AnyAsync(
            c => c.Sha == moment.Commit.Sha
                && c.History!.WorkspaceFeatureContextId == moment.ContextId.Value
                && c.History.WorkspaceRepository!.RepositoryId == moment.Commit.RepositoryId,
            cancellationToken);
    }

    public async IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
        HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyList<int>? repositories = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Not disposed: a read that is cancelled below gives its turn back a little later. It holds no handle.
        var turns = RevisionComparisonCache.TurnsOfOneView();
        var ranges = moment.RangesOf(comparison);
        if (repositories is not null)
            ranges = [.. repositories.SelectMany(id => ranges.Where(r => r.RepositoryId == id))];
        // The order decides: when the first two do not answer, all others wait for them.
        var inLine = Task.CompletedTask;
        List<Task<HistoricalRepositoryChanges>> reads = [];
        foreach (var range in ranges)
        {
            var isInLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Add(CompareAsync(moment, range, turns, inLine, isInLine, stop.Token));
            inLine = isInLine.Task;
        }

        try
        {
            await foreach (var read in Task.WhenEach(reads).WithCancellation(cancellationToken))
                yield return await read;
        }
        finally
        {
            // Whoever stops listening to the answers no longer wants the reads that wait for their turn.
            await stop.CancelAsync();
        }
    }

    public async Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default) =>
        await FindNameAsync(moment, file.Range.RepositoryId, cancellationToken) is { } name
            ? await worker.GetFileDiffAsync(moment.ContextId, file with { Range = file.Range with { RepositoryName = name } }, cancellationToken)
            : NoRepository<GitRevisionFileDiff>();

    public async Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default) =>
        await FindNameAsync(moment, side.RepositoryId, cancellationToken) is { } name
            ? await worker.GetFileAsync(moment.ContextId, name, side, cancellationToken)
            : NoRepository<HistoricalFileContent>();

    private async Task<HistoricalRepositoryChanges> CompareAsync(HistoricalMoment moment, HistoricalRange range, SemaphoreSlim turns, Task before, TaskCompletionSource isInLine, CancellationToken cancellationToken)
    {
        Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> asking;
        try
        {
            // Before the memory is asked, which knows nothing of contexts; when its turn comes; and when there is an answer, which
            // can be the one another view waited for. Each can be much later than the one before.
            var isThere = await FindNameAsync(moment, range.RepositoryId, cancellationToken) is not null;
            await before;
            asking = !isThere
                ? Task.FromResult(NoRepository<IReadOnlyList<GitRevisionFileChange>>())
                : comparisons.GetAsync(moment.ContextId, range, turns, async ct =>
                    await FindNameAsync(moment, range.RepositoryId, ct) is { } name
                        ? await worker.CompareAsync(moment.ContextId, range with { RepositoryName = name }, ct)
                        : NoRepository<List<GitRevisionFileChange>>(), cancellationToken);
        }
        finally
        {
            isInLine.SetResult();
        }

        var answer = await asking;
        if (answer.Value is not null && await FindNameAsync(moment, range.RepositoryId, cancellationToken) is null)
            answer = NoRepository<IReadOnlyList<GitRevisionFileChange>>();
        return new(range, answer.Outcome, answer.Value ?? [], answer.Error);
    }

    /// <summary>From the database at every read: a repository that left the context meanwhile is not read any more.</summary>
    private Task<string?> FindNameAsync(HistoricalMoment moment, int repositoryId, CancellationToken cancellationToken) =>
        projections.FindRepositoryNameAsync(moment.WorkspaceId, moment.ContextId.Value, repositoryId, cancellationToken);

    /// <summary>Only what makes the commits of the moment incomplete. A repository whose branch has none of its own is complete.</summary>
    private static string? NoticeFor(WorkspaceGitContextBranchHistory? history) => history switch
    {
        null or { Generation: 0, Coverage: GitHistoryCoverage.Complete, State: not BranchHistoryState.Failed } => "Its history was not read yet.",
        { State: BranchHistoryState.Failed } => $"Its history could not be read: {history.LastError}",
        { Coverage: GitHistoryCoverage.Complete or GitHistoryCoverage.InParent or GitHistoryCoverage.Unborn } => null,
        _ => history.Reason ?? "Its history is not complete.",
    };

    private static DateTimeOffset? Utc(DateTime? value) => value is { } utc ? new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)) : null;

    private static HistoricalAnswer<T> NoRepository<T>() where T : class => new(HistoricalOutcome.NotFound, Error: "This context has no such repository.");
}
