using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_pull_request_create: the head is the context's stored branch, the context reaches the facade, and an unpushed branch is refused.</summary>
public sealed class McpPullRequestToolTests
{
    private sealed class RecordingPullRequests : IWorkspacePullRequestOperations
    {
        public List<(CreatePullRequestRequest Request, WorkspaceFeatureContextId? Context)> Created { get; } = [];

        public Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(int workspaceId, IReadOnlyList<CreatePullRequestRequest> requests,
            IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId? contextId = null)
        {
            Created.AddRange(requests.Select(r => (r, contextId)));
            return Task.FromResult<IReadOnlyList<CreatePullRequestResult>>(requests.Select(r => new CreatePullRequestResult
            {
                RepositoryId = r.RepositoryId, RepositoryName = r.RepositoryName, Success = true, PullRequestNumber = 7,
                PullRequestUrl = "https://github.com/example-org/alpha-repo0/pull/7",
            }).ToList());
        }

        public Task<MergeResult> MergeAsync(int workspaceId, int repositoryId, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken, WorkspaceFeatureContextId? contextId = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(int workspaceId, IReadOnlyList<MergePullRequestRequest> requests, IProgress<MergePullRequestProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> UpdateTitleAsync(int workspaceId, int repositoryId, int prNumber, string title, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> CloseAsync(int workspaceId, int repositoryId, int prNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    [Fact]
    public async Task A_pull_request_is_opened_from_the_context_s_pushed_branch_and_an_unpushed_one_is_refused()
    {
        var pullRequests = new RecordingPullRequests();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        int[] ids;
        await using (var db = await server.CreateDbAsync())
        {
            var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
            db.WorkspaceRepositoryContextStates.AddRange(
                new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId, BranchName = "topic", BranchHasUpstream = true },
                new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId, BranchName = "local-only", BranchHasUpstream = false });
            await db.SaveChangesAsync();
            ids = links.Select(l => l.RepositoryId).ToArray();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));
        var refused = await Call(client, "gm_pull_request_create", new { workspaceId, repositoryId = ids[1], title = "Add a" });
        Assert.Equal("BranchNotPushed", McpResultReader.Read(refused).Payload.GetProperty("reason").GetString());

        var receipt = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId, repositoryId = ids[0], title = "Add a", body = "Why.", waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var (request, context) = Assert.Single(pullRequests.Created);
        Assert.Equal(("topic", "main", "example-org", "Add a"), (request.HeadBranch, request.BaseBranch, request.Owner, request.Title));
        Assert.Equal(contextId, context!.Value.Value);
    }
}
