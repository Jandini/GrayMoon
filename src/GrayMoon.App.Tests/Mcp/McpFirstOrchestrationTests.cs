using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// The MCP-first revision: the server instructions reach a client that has no skill, one call covers many
/// repositories and is checked as a whole before anything starts, the combined Update and Push goes through the one
/// application entry point, and no new tool gets around a permission, a context boundary or a person's approval.
/// </summary>
public sealed class McpFirstOrchestrationTests
{
    private sealed class RecordingGitChanges : IWorkspaceGitChangesOperations
    {
        public List<(string Kind, int RepositoryId, GitChangeOperationScope Scope, IReadOnlyList<string> Paths, string? Message, bool StageAll)> Seen { get; } = [];

        public HashSet<int> Failing { get; } = [];

        public Task<WorkspaceGitChangesView?> GetAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<WorkspaceGitChangesView?>(null);

        public Task<GitChangesCommitResult> CommitAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string commitMessage, bool stageAllFirst, CancellationToken cancellationToken)
        {
            lock (Seen)
                Seen.Add(("commit", repositoryId, GitChangeOperationScope.Repository, [], commitMessage, stageAllFirst));
            return Task.FromResult(Failing.Contains(repositoryId)
                ? new GitChangesCommitResult { Success = false, ErrorMessage = "Nothing is staged." }
                : new GitChangesCommitResult { Success = true, CommitSha = $"{repositoryId:x8}89abcdef0123456789abcdef01234567" });
        }

        public Task<GitChangesMutationResult> StageAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            lock (Seen)
                Seen.Add(("stage", repositoryId, scope, paths, null, false));
            return Task.FromResult(new GitChangesMutationResult { Success = true });
        }

        public Task<GitChangesMutationResult> UnstageAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            lock (Seen)
                Seen.Add(("unstage", repositoryId, scope, paths, null, false));
            return Task.FromResult(new GitChangesMutationResult { Success = true });
        }
    }

    private sealed class RecordingPullRequests : IWorkspacePullRequestOperations
    {
        public List<IReadOnlyList<CreatePullRequestRequest>> Batches { get; } = [];

        public Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(int workspaceId, IReadOnlyList<CreatePullRequestRequest> requests,
            IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId? contextId = null)
        {
            Batches.Add(requests);
            return Task.FromResult<IReadOnlyList<CreatePullRequestResult>>(requests.Select(r => new CreatePullRequestResult
            {
                RepositoryId = r.RepositoryId, RepositoryName = r.RepositoryName, Success = true, PullRequestNumber = 10 + r.RepositoryId,
                PullRequestUrl = $"https://github.com/example-org/{r.RepositoryName}/pull/{10 + r.RepositoryId}",
            }).ToList());
        }

        public Task<MergeResult> MergeAsync(int workspaceId, int repositoryId, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken, WorkspaceFeatureContextId? contextId = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(int workspaceId, IReadOnlyList<MergePullRequestRequest> requests, IProgress<MergePullRequestProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> UpdateTitleAsync(int workspaceId, int repositoryId, int prNumber, string title, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> CloseAsync(int workspaceId, int repositoryId, int prNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private const McpCapabilities Full = McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static JsonElement Payload(CallToolResult result) => McpResultReader.Read(result).Payload;

    private static string Reason(CallToolResult result)
    {
        Assert.True(result.IsError);
        return Payload(result).GetProperty("reason").GetString()!;
    }

    /// <summary>A Workspace of two repositories, each with one changed file GrayMoon has stored and a pushed branch.</summary>
    private static async Task<(int WorkspaceId, int ContextId, int[] RepositoryIds)> SeedAsync(McpTestServer server, bool secondPushed = true)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < links.Count; i++)
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = "topic", BranchHasUpstream = i == 0 || secondPushed,
            });
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now, ChangedCount = 1,
            });
            db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, Path = $"src/file{i}.cs",
                WorktreeChange = GitChangeKind.Modified, IsTracked = true,
            });
        }

        await db.SaveChangesAsync();
        return (workspaceId, contextId, links.Select(l => l.RepositoryId).ToArray());
    }

    private static async Task<int> AddFeatureAsync(McpTestServer server, int workspaceId)
    {
        await using var db = await server.CreateDbAsync();
        var now = DateTime.UtcNow;
        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        return context.WorkspaceFeatureContextId;
    }

    [Fact]
    public async Task The_server_instructions_are_advertised_at_initialize_without_any_skill()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        Assert.Equal(McpServerInstructions.Text, client.ServerInstructions);
        Assert.Contains("gm_operation_status", client.ServerInstructions);
        Assert.Contains(".graymoon/context.json", client.ServerInstructions);
        Assert.All(McpServerInstructions.Text, c => Assert.True(c < 128));
    }

    [Fact]
    public async Task One_stage_call_covers_several_repositories_as_one_operation_with_a_result_for_each()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes), deferredTools: true);
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = Payload(await Call(client, "gm_changes_stage", new
        {
            workspaceId = seed.WorkspaceId,
            repositories = new object[]
            {
                new { repositoryId = seed.RepositoryIds[0], paths = new[] { "src/file0.cs" } },
                new { repositoryId = seed.RepositoryIds[1], wholeRepository = true },
            },
            waitMs = 15000,
        }));

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal(2, receipt.GetProperty("targets").GetArrayLength());
        Assert.Equal(
            [("stage", seed.RepositoryIds[0], GitChangeOperationScope.ExplicitPaths), ("stage", seed.RepositoryIds[1], GitChangeOperationScope.Repository)],
            changes.Seen.Select(s => (s.Kind, s.RepositoryId, s.Scope)));
        var listed = Payload(await Call(client, "gm_operation_list", new { workspaceId = seed.WorkspaceId }));
        Assert.Single(listed.GetProperty("operations").EnumerateArray());
    }

    [Fact]
    public async Task A_batch_is_checked_as_a_whole_and_one_bad_entry_stages_nothing_anywhere()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes), deferredTools: true);
        var seed = await SeedAsync(server);
        var (_, otherContextId) = await server.AddWorkspaceAsync("beta", repositories: 1);
        int foreignRepositoryId;
        await using (var db = await server.CreateDbAsync())
            foreignRepositoryId = await db.WorkspaceRepositories.Where(l => l.Workspace!.Name == "beta").Select(l => l.RepositoryId).SingleAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        object Good() => new { repositoryId = seed.RepositoryIds[0], paths = new[] { "src/file0.cs" } };

        // A path GrayMoon does not know, also after its own local scan of that repository.
        var badPath = await Call(client, "gm_changes_stage", new
        {
            workspaceId = seed.WorkspaceId,
            repositories = new[] { Good(), new { repositoryId = seed.RepositoryIds[1], paths = new[] { "secrets.env" } } },
        });
        Assert.Equal("PathNotChanged", Reason(badPath));
        Assert.Equal([seed.RepositoryIds[1]], Assert.Single(server.Scanner.Scans).RepositoryIds!);

        // A repository of another Workspace, no scope, and the same repository twice.
        Assert.Equal("RepositoryNotInContext", Reason(await Call(client, "gm_changes_stage", new
        {
            workspaceId = seed.WorkspaceId,
            repositories = new[] { Good(), new { repositoryId = foreignRepositoryId, paths = new[] { "src/file0.cs" } } },
        })));
        Assert.Equal("ScopeRequired", Reason(await Call(client, "gm_changes_stage", new
        {
            workspaceId = seed.WorkspaceId,
            repositories = new object[] { Good(), new { repositoryId = seed.RepositoryIds[1] } },
        })));
        Assert.Equal("RepositoryRepeated", Reason(await Call(client, "gm_changes_stage", new { workspaceId = seed.WorkspaceId, repositories = new[] { Good(), Good() } })));
        Assert.Equal("ContextNotFound", Reason(await Call(client, "gm_changes_stage", new { workspaceId = seed.WorkspaceId, contextId = otherContextId, repositories = new[] { Good() } })));

        Assert.Empty(changes.Seen);
    }

    [Fact]
    public async Task One_commit_call_commits_several_repositories_with_shared_and_own_messages_and_reports_a_partial_result()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var seed = await SeedAsync(server);
        changes.Failing.Add(seed.RepositoryIds[1]);
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));

        var receipt = Payload(await Call(client, "gm_changes_commit", new
        {
            workspaceId = seed.WorkspaceId,
            message = "Shared message",
            repositories = new object[] { new { repositoryId = seed.RepositoryIds[0] }, new { repositoryId = seed.RepositoryIds[1], message = "Own message" } },
            waitMs = 15000,
        }));

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        var targets = receipt.GetProperty("targets").EnumerateArray().ToList();
        Assert.Equal(["Succeeded", "Failed"], targets.Select(t => t.GetProperty("status").GetString()));
        Assert.Contains($"{seed.RepositoryIds[0]:x8}89ab", targets[0].GetProperty("message").GetString());
        Assert.Contains("Not pushed", targets[0].GetProperty("message").GetString());
        Assert.Equal([("Shared message", false), ("Own message", false)], changes.Seen.Select(s => (s.Message!, s.StageAll)));

        // No message for one repository: nothing is committed anywhere.
        changes.Seen.Clear();
        Assert.Equal("MessageRequired", Reason(await Call(client, "gm_changes_commit", new
        {
            workspaceId = seed.WorkspaceId,
            repositories = new object[] { new { repositoryId = seed.RepositoryIds[0], message = "Own" }, new { repositoryId = seed.RepositoryIds[1] } },
        })));
        Assert.Empty(changes.Seen);
    }

    [Fact]
    public async Task Stage_and_commit_is_only_on_request_and_needs_the_permission_to_change_local_files_too()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var seed = await SeedAsync(server);
        object Arguments() => new { workspaceId = seed.WorkspaceId, message = "All of it", stageAll = true, repositories = new[] { new { repositoryId = seed.RepositoryIds[0] } }, waitMs = 15000 };

        await using var commitOnly = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Read | McpCapabilities.Commit));
        var refused = await Call(commitOnly, "gm_changes_commit", Arguments());
        Assert.Equal("CapabilityRequired", Reason(refused));
        Assert.Equal(["local_changes"], Payload(refused).GetProperty("details").GetProperty("missing").EnumerateArray().Select(m => m.GetString()!));
        Assert.Empty(changes.Seen);

        await using var both = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        Assert.Equal("Succeeded", Payload(await Call(both, "gm_changes_commit", Arguments())).GetProperty("outcome").GetString());
        Assert.True(Assert.Single(changes.Seen).StageAll);
    }

    [Fact]
    public async Task Pull_requests_of_several_repositories_are_created_in_one_batch_and_a_retry_opens_no_second_one()
    {
        var pullRequests = new RecordingPullRequests();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests));
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        object Arguments() => new
        {
            workspaceId = seed.WorkspaceId,
            pullRequests = new object[]
            {
                new { repositoryId = seed.RepositoryIds[0], title = "First", body = "Why." },
                new { repositoryId = seed.RepositoryIds[1], title = "Second", draft = true },
            },
            waitMs = 15000,
        };

        var receipt = Payload(await Call(client, "gm_pull_request_create", Arguments()));

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var batch = Assert.Single(pullRequests.Batches);
        Assert.Equal([("First", "topic", "main", false), ("Second", "topic", "main", true)], batch.Select(r => (r.Title, r.HeadBranch, r.BaseBranch, r.IsDraft)));

        // The first repository's pull request is stored now, as a sync would store it. The same request again skips it.
        await using (var db = await server.CreateDbAsync())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == seed.RepositoryIds[0]);
            db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest
            {
                WorkspaceRepositoryId = link.WorkspaceRepositoryId, PullRequestNumber = 11, State = "open", HtmlUrl = "https://github.com/example-org/alpha-repo0/pull/11", LastCheckedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var retry = Payload(await Call(client, "gm_pull_request_create", Arguments()));
        Assert.Equal(["Skipped", "Succeeded"], retry.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("status").GetString()));
        Assert.Equal([seed.RepositoryIds[1]], pullRequests.Batches[1].Select(r => r.RepositoryId));
    }

    [Fact]
    public async Task One_pull_request_that_cannot_be_opened_refuses_the_whole_batch_before_anything_is_sent()
    {
        var pullRequests = new RecordingPullRequests();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests));
        var seed = await SeedAsync(server, secondPushed: false);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var refused = await Call(client, "gm_pull_request_create", new
        {
            workspaceId = seed.WorkspaceId,
            pullRequests = new[] { new { repositoryId = seed.RepositoryIds[0], title = "First" }, new { repositoryId = seed.RepositoryIds[1], title = "Second" } },
        });

        Assert.Equal("BranchNotPushed", Reason(refused));
        Assert.Equal(seed.RepositoryIds[1], Assert.Single(Payload(refused).GetProperty("details").GetProperty("problems").EnumerateArray()).GetProperty("repositoryId").GetInt32());
        Assert.Empty(pullRequests.Batches);
    }

    private static async Task<McpTestServer> UpdateAndPushServerAsync(IWorkspaceUpdateAndPushOperations operations)
    {
        var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        return server;
    }

    private static async Task<(int WorkspaceId, int ContextId)> DotNetWorkspaceAsync(McpTestServer server)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using var db = await server.CreateDbAsync();
        await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
        return (workspaceId, contextId);
    }

    [Fact]
    public async Task Update_and_push_goes_through_the_one_application_entry_point_and_needs_commit_and_push()
    {
        UpdateAndPushCommand? command = null;
        var (operations, fake) = McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int> { 5 })),
            ["ExecuteAsync"] = args =>
            {
                command = (UpdateAndPushCommand)args[0]!;
                return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.Completed, "Update and Push completed.",
                    Pipelined: true, Update: DependencyUpdateRunResult.Ok(new HashSet<int> { 1, 2 }), PushedRepoCount: 2));
            },
        });
        await using var server = await UpdateAndPushServerAsync(operations);
        var (workspaceId, contextId) = await DotNetWorkspaceAsync(server);

        await using var committer = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        Assert.DoesNotContain(await committer.ListToolsAsync(), t => t.Name == "gm_workspace_update_push");
        var refused = await Call(committer, "gm_workspace_update_push", new { workspaceId });
        Assert.Equal("CapabilityRequired", Reason(refused));
        Assert.Equal(["push"], Payload(refused).GetProperty("details").GetProperty("missing").EnumerateArray().Select(m => m.GetString()!));
        Assert.DoesNotContain("git", Payload(refused).GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fake.Calls);

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        var receipt = Payload(await Call(client, "gm_workspace_update_push", new { workspaceId, maxLevel = 2, waitMs = 15000 }));

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal(["GetDefaultBranchReviewAsync", "ExecuteAsync"], fake.Calls);
        var start = Assert.IsType<StartUpdateAndPush>(command);
        Assert.Equal((contextId, 2, "mcp"), (start.ContextId.Value, start.MaxLevel, start.Origin));
        // The baseline the run checks again: the repositories on their default branch when the call was checked.
        Assert.Equal(new HashSet<int> { 5 }, start.ReviewedDefaultBranchRepoIds);
    }

    [Fact]
    public async Task Update_and_push_never_continues_with_a_normal_push_that_needs_a_person()
    {
        var (operations, fake) = McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>())),
            ["ExecuteAsync"] = args =>
            {
                var command = (UpdateAndPushCommand)args[0]!;
                Assert.IsNotType<ApproveNormalPushContinuation>(command);
                return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.ApprovalRequired,
                    "Synchronized push could not be completed. Continue with normal push?", Update: DependencyUpdateRunResult.Ok(new HashSet<int> { 1 }), PendingApprovalId: "pending-1"));
            },
        });
        await using var server = await UpdateAndPushServerAsync(operations);
        var (workspaceId, _) = await DotNetWorkspaceAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var receipt = Payload(await Call(client, "gm_workspace_update_push", new { workspaceId, waitMs = 15000 }));

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Equal("ask_user", receipt.GetProperty("nextAction").GetString());
        Assert.Contains("nothing was pushed", receipt.GetProperty("summary").GetString());
        // The approval id of the normal push never reaches the agent, and no tool takes one.
        Assert.DoesNotContain("pending-1", receipt.GetRawText());
        Assert.Single(fake.Calls, c => c == "ExecuteAsync");
        Assert.All(await client.ListToolsAsync(), t => Assert.DoesNotContain("pendingApprovalId", t.ProtocolTool.InputSchema.GetRawText()));
    }

    [Fact]
    public async Task Update_and_push_asks_the_user_before_committing_on_a_default_branch()
    {
        var (operations, fake) = McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview(
                [new UpdateAndPushDefaultBranchTarget(1, "alpha-repo0", "main")], new HashSet<int> { 1 })),
            ["ExecuteAsync"] = args =>
            {
                var command = (UpdateAndPushCommand)args[0]!;
                return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.NothingToPush, "Update complete. Nothing to push."));
            },
        });
        await using var server = await UpdateAndPushServerAsync(operations);
        var (workspaceId, _) = await DotNetWorkspaceAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var refused = await Call(client, "gm_workspace_update_push", new { workspaceId });
        Assert.Equal("DefaultBranchCommits", Reason(refused));
        Assert.Equal("ask_user", Payload(refused).GetProperty("nextAction").GetString());
        Assert.DoesNotContain("ExecuteAsync", fake.Calls);

        var receipt = Payload(await Call(client, "gm_workspace_update_push", new { workspaceId, allowDefaultBranch = true, waitMs = 15000 }));
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_change_without_a_context_is_refused_once_the_workspace_has_features()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes), deferredTools: true);
        var seed = await SeedAsync(server);
        await AddFeatureAsync(server, seed.WorkspaceId);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var repositories = new[] { new { repositoryId = seed.RepositoryIds[0], wholeRepository = true } };

        var refused = await Call(client, "gm_changes_stage", new { workspaceId = seed.WorkspaceId, repositories });

        Assert.Equal("ContextRequired", Reason(refused));
        Assert.Equal(seed.ContextId, Payload(refused).GetProperty("details").GetProperty("workspaceContextId").GetInt32());
        Assert.Empty(changes.Seen);

        // Naming the main checkouts is allowed; reading without a context still is.
        var named = Payload(await Call(client, "gm_changes_stage", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId, repositories, waitMs = 15000 }));
        Assert.Equal("Succeeded", named.GetProperty("outcome").GetString());
        Assert.NotEqual(true, (await Call(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId })).IsError);
    }

    [Fact]
    public async Task Discovery_names_the_context_the_profile_and_what_the_client_may_do_in_one_call()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var status = Payload(await Call(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId }));

        Assert.Equal("alpha", status.GetProperty("workspace").GetString());
        Assert.Equal("workspace", status.GetProperty("context").GetString());
        Assert.Equal(["read", "local_changes"], status.GetProperty("access").EnumerateArray().Select(a => a.GetString()!));

        var list = Payload(await client.CallToolAsync("gm_workspace_list"));
        var access = list.GetProperty("access");
        Assert.Equal(["commit", "push", "ask_to_merge_or_remove"], access.GetProperty("notGranted").EnumerateArray().Select(a => a.GetString()!));
        Assert.Contains("Settings, AI agents", access.GetProperty("change").GetString());
    }

    [Fact]
    public async Task A_person_s_hold_stops_the_batch_tools_and_update_and_push_like_any_other_change()
    {
        var changes = new RecordingGitChanges();
        var pullRequests = new RecordingPullRequests();
        var (operations, fake) = McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>())),
        });
        await using var server = await McpTestServer.StartAsync(deferredTools: true, configure: s =>
        {
            s.AddSingleton<IWorkspaceGitChangesOperations>(changes);
            s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests);
            s.AddSingleton(operations);
        });
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
            await db.Workspaces.Where(w => w.WorkspaceId == seed.WorkspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        server.Services.GetRequiredService<OperationHoldStore>().Place(
            OperationScope.Context(seed.WorkspaceId, new WorkspaceFeatureContextId(seed.ContextId)), OperationHoldReason.ApprovalDenied, null, "GrayMoon");
        var one = new[] { new { repositoryId = seed.RepositoryIds[0] } };

        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_changes_stage", new { workspaceId = seed.WorkspaceId, repositories = new[] { new { repositoryId = seed.RepositoryIds[0], wholeRepository = true } } })));
        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", repositories = one })));
        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_pull_request_create", new { workspaceId = seed.WorkspaceId, pullRequests = new[] { new { repositoryId = seed.RepositoryIds[0], title = "t" } } })));
        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_workspace_update_push", new { workspaceId = seed.WorkspaceId })));

        Assert.Empty(changes.Seen);
        Assert.Empty(pullRequests.Batches);
        Assert.DoesNotContain("ExecuteAsync", fake.Calls);
    }
}
