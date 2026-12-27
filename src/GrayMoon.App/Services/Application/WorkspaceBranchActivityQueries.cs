using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceBranchActivityQueries(
    BranchActivityProjectionStore store, RevisionTreeWorkerClient trees, PendingFilesReader pending, IBranchHistoryCache cache, IServiceScopeFactory scopeFactory) : IWorkspaceBranchActivityQueries
{
    private const int SideCommitPage = 500;

    public async Task<ActivityAnswer<ActivityManifest>> GetManifestAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var current = await store.GetCurrentAsync(workspaceId, contextId.Value, cancellationToken);
        return current is null
            ? NoContext<ActivityManifest>()
            : Ok(BranchActivityManifest.Create(workspaceId, contextId.Value, current.Rows, current.Projection, await LoadTopologyAsync(workspaceId, contextId, cancellationToken), cache.HasUnstoredRead));
    }

    public Task<ActivityAnswer<ActivityPathPage>> GetPathTableAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int page, CancellationToken cancellationToken = default) =>
        GetPieceAsync(workspaceId, contextId, generation, p => p.PathPage(page), "page of paths", cancellationToken);

    public Task<ActivityAnswer<ActivityEventChunk>> GetEventChunkAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int chunk, CancellationToken cancellationToken = default) =>
        GetPieceAsync(workspaceId, contextId, generation, p => p.Chunk(chunk), "chunk", cancellationToken);

    public async Task<ActivityAnswer<ActivitySideCommits>> GetSideCommitsAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int repositoryId, string mergeSha, int offset, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || !IsCommitId(mergeSha))
            return new(ActivityOutcome.Invalid, Error: "A full commit id and an offset from 0 are needed.");

        var (outcome, projection) = await store.GetAsync(workspaceId, contextId.Value, generation, cancellationToken);
        if (projection is null)
            return Without<ActivitySideCommits>(outcome);
        if (projection.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is not { } repository)
            return NoRepository<ActivitySideCommits>();
        var merge = Array.FindIndex(repository.Commits, c => c.Sha == mergeSha);
        if (merge < 0)
            return new(ActivityOutcome.NotFound, Error: "This commit is not a step of the repository.");
        var count = repository.Commits[merge].SideCount;
        if (offset > 0 && offset >= count)
            return new(ActivityOutcome.NotFound, Error: "There is no such page.");

        var commits = await store.GetSideCommitsAsync(repository.Source!.Value, mergeSha, offset, SideCommitPage, cancellationToken);
        if (commits is null)
        {
            // Stored again since the timeline was built. When only the description is new, the generation is the same.
            var current = await store.GetCurrentAsync(workspaceId, contextId.Value, cancellationToken);
            if (current?.Projection.Generation == generation && current.Projection.Repositories.First(r => r.RepositoryId == repositoryId).Source is { } source)
                commits = await store.GetSideCommitsAsync(source, mergeSha, offset, SideCommitPage, cancellationToken);
            if (commits is null)
                return Without<ActivitySideCommits>(ActivityOutcome.GenerationGone);
        }

        // The subjects are at most 1000 characters each, which can be six times that in JSON.
        var page = new List<ActivitySideCommit>(commits.Count);
        var size = 0;
        foreach (var commit in commits)
        {
            size += 300 + ActivityPayloadSize.Of(commit.Subject) + ActivityPayloadSize.Of(commit.AuthorName);
            if (page.Count > 0 && size > projection.Limits.ChunkBytes)
                break;
            page.Add(new ActivitySideCommit
            {
                Sha = commit.Sha,
                ParentSha = commit.ParentShas.Split(' ', 2)[0] is { Length: > 0 } parent ? parent : null,
                Author = commit.AuthorName,
                CommittedAt = RepositoryTimelineBuilder.ToUnixSeconds(commit.CommittedAtUtc),
                Subject = commit.Subject,
                Flags = (int)commit.Flags,
                FileCount = commit.FileCount,
            });
        }

        return Ok(new ActivitySideCommits
        {
            ProjectionGeneration = generation,
            RepositoryId = repositoryId,
            MergeSha = mergeSha,
            Commits = page,
            NextOffset = offset + page.Count < count ? offset + page.Count : null,
        });
    }

    public async Task<ActivityAnswer<ActivityTreePage>> GetTreePageAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, string? folder, int offset, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || !IsCommitId(sha))
            return new(ActivityOutcome.Invalid, Error: "A full commit id and an offset from 0 are needed.");
        return await store.FindRepositoryNameAsync(workspaceId, contextId.Value, repositoryId, cancellationToken) is { } name
            ? await trees.ReadAsync(contextId, repositoryId, name, sha, folder ?? "", offset, cancellationToken)
            : NoRepository<ActivityTreePage>();
    }

    public async Task<ActivityAnswer<ActivityPendingFiles>> GetPendingFilesAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default) =>
        await pending.ReadAsync(workspaceId, contextId.Value, repositoryId, cancellationToken) is { } files ? Ok(files) : NoRepository<ActivityPendingFiles>();

    private async Task<ActivityAnswer<T>> GetPieceAsync<T>(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, Func<BranchActivityProjection, T?> piece, string what, CancellationToken cancellationToken)
        where T : class
    {
        var (outcome, projection) = await store.GetAsync(workspaceId, contextId.Value, generation, cancellationToken);
        if (projection is null)
            return Without<T>(outcome);
        return piece(projection) is { } value ? Ok(value) : new(ActivityOutcome.NotFound, Error: $"There is no such {what}.");
    }

    /// <summary>
    /// In a scope of its own: the repository reads on the database context of its scope, and in a page that is the one
    /// every component of the tab uses.
    /// </summary>
    private async Task<ActivityTopology> LoadTopologyAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var capabilities = await scope.ServiceProvider.GetRequiredService<IWorkspaceCapabilitiesResolver>().GetAsync(workspaceId, cancellationToken);
        if (!capabilities.UsesDependencyGraph)
            return ActivityTopology.None;

        RepositoryDependencyGraph graph = await scope.ServiceProvider.GetRequiredService<WorkspaceProjectRepository>()
            .GetRepositoryDependencyGraphAsync(workspaceId, contextId, cancellationToken);
        return new ActivityTopology(
            graph.Nodes.ToDictionary(n => n.RepositoryId, n => n.DependencyLevel),
            graph.Edges.ToLookup(e => e.DependentRepositoryId, e => e.ReferencedRepositoryId));
    }

    /// <summary>The check of the pins allows white space around the id.</summary>
    private static bool IsCommitId(string text) => text.Length == text.Trim().Length && WorkspaceDefinitionTagPin.IsFullCommitHash(text);

    private static ActivityAnswer<T> Ok<T>(T value) where T : class => new(ActivityOutcome.Ok, value);

    private static ActivityAnswer<T> NoContext<T>() where T : class => new(ActivityOutcome.NotFound, Error: "This Workspace has no such context.");

    private static ActivityAnswer<T> NoRepository<T>() where T : class => new(ActivityOutcome.NotFound, Error: "This context has no such repository.");

    private static ActivityAnswer<T> Without<T>(ActivityOutcome outcome) where T : class => outcome == ActivityOutcome.GenerationGone
        ? new(outcome, Error: "The histories changed. Read the manifest again.")
        : NoContext<T>();
}
