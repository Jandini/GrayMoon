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

namespace GrayMoon.App.Tests.Agents;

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
        public string FailingReason { get; set; } = "Nothing is staged.";

        public Task<WorkspaceGitChangesView?> GetAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<WorkspaceGitChangesView?>(null);

        public Task<GitChangesCommitResult> CommitAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string commitMessage, bool stageAllFirst, CancellationToken cancellationToken)
        {
            lock (Seen)
                Seen.Add(("commit", repositoryId, GitChangeOperationScope.Repository, [], commitMessage, stageAllFirst));
            return Task.FromResult(Failing.Contains(repositoryId)
                ? new GitChangesCommitResult { Success = false, ErrorMessage = FailingReason }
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

        public Task<GitChangesMutationResult> DiscardAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, IReadOnlyList<string> confirmedPaths, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingPullRequests : IWorkspacePullRequestOperations
    {
        public Task<IReadOnlyDictionary<int, MergeMethodOptions>> GetMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken) =>
            Task.FromResult(Sync.TestMergeMethods.Answer(requests));

        public List<IReadOnlyList<CreatePullRequestRequest>> Batches { get; } = [];

        public Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(int workspaceId, IReadOnlyList<CreatePullRequestRequest> requests,
            IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId contextId)
        {
            Batches.Add(requests);
            return Task.FromResult<IReadOnlyList<CreatePullRequestResult>>(requests.Select(r => new CreatePullRequestResult
            {
                RepositoryId = r.RepositoryId, RepositoryName = r.RepositoryName, Success = true, PullRequestNumber = 10 + r.RepositoryId,
                PullRequestUrl = $"https://github.com/example-org/{r.RepositoryName}/pull/{10 + r.RepositoryId}",
            }).ToList());
        }

        public Task<MergeResult> MergeAsync(int workspaceId, int repositoryId, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken, WorkspaceFeatureContextId contextId) => throw new NotSupportedException();
        public Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(int workspaceId, IReadOnlyList<MergePullRequestRequest> requests, IProgress<MergePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId contextId) => throw new NotSupportedException();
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
    private static async Task<(int WorkspaceId, int ContextId, int[] RepositoryIds)> SeedAsync(McpTestServer server)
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
                BranchName = "topic", BranchHasUpstream = true, DefaultBranchAheadCommits = 1,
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
        Assert.Contains("gm_operation", client.ServerInstructions);
        Assert.Contains("keep notes in .graymoon/", client.ServerInstructions);
        // "workspace" and "feature" in the user's words mean GrayMoon's, and the one place to start is named.
        Assert.Contains("\"workspace\" or \"feature\"", client.ServerInstructions);
        Assert.Contains("Start with gm_workspace_status, path=your working directory", client.ServerInstructions);
        // An agent commits and pushes through the gm_ tools only (decided 2026-12-23).
        Assert.Contains("never run git commit or git push yourself", client.ServerInstructions);
        Assert.Contains("Commit, push, pull requests, CI results, merge and branches use gm_ tools.", client.ServerInstructions);
        Assert.True(McpServerInstructions.Text.Length < 800, $"{McpServerInstructions.Text.Length} characters");
        Assert.All(McpServerInstructions.Text, c => Assert.True(c < 128));
    }

    [Fact]
    public async Task A_batch_is_checked_as_a_whole_and_one_bad_entry_commits_nothing_anywhere()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var seed = await SeedAsync(server);
        var (_, otherContextId) = await server.AddWorkspaceAsync("beta", repositories: 1);
        int foreignRepositoryId;
        await using (var db = await server.CreateDbAsync())
            foreignRepositoryId = await db.WorkspaceRepositories.Where(l => l.Workspace!.Name == "beta").Select(l => l.RepositoryId).SingleAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: Full));
        object Good() => new { repositoryId = seed.RepositoryIds[0] };

        // A repository of another Workspace, no scope, the same repository twice and a context of another Workspace.
        Assert.Equal("RepositoryNotInContext", Reason(await Call(client, "gm_changes_commit", new
        {
            workspaceId = seed.WorkspaceId,
            message = "m",
            repositories = new[] { Good(), new { repositoryId = foreignRepositoryId } },
        })));
        Assert.Equal("EmptyScope", Reason(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", repositories = Array.Empty<object>() })));
        Assert.Equal("RepositoryRepeated", Reason(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", repositories = new[] { Good(), Good() } })));
        Assert.Equal("ContextNotFound", Reason(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, contextId = otherContextId, message = "m", repositories = new[] { Good() } })));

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
        // Nothing is staged in either repository, so the commit stages every change, as the Changes page's Commit All.
        Assert.Equal([("Shared message", true), ("Own message", true)], changes.Seen.Select(s => (s.Message!, s.StageAll)));

        // No message for one repository: nothing is committed anywhere.
        changes.Seen.Clear();
        Assert.Equal("MessageRequired", Reason(await Call(client, "gm_changes_commit", new
        {
            workspaceId = seed.WorkspaceId,
            repositories = new object[] { new { repositoryId = seed.RepositoryIds[0], message = "Own" }, new { repositoryId = seed.RepositoryIds[1] } },
        })));
        Assert.Empty(changes.Seen);
    }

    /// <summary>
    /// Commit and push is one call: it pushes exactly what committed, at once, and a failed push keeps the commit in the
    /// receipt. Without the push permission nothing is committed either.
    /// </summary>
    [Fact]
    public async Task Commit_with_push_pushes_only_what_committed_and_says_which_push_failed()
    {
        var changes = new RecordingGitChanges();
        var pushes = new List<(IReadOnlySet<int> Ids, bool Synchronized)>();
        OperationResult? answer = null;
        var (push, _) = McpFake<IWorkspacePushOperations>.Create(new()
        {
            ["PushAsync"] = args =>
            {
                pushes.Add(((IReadOnlySet<int>)args[2]!, (bool)args[3]!));
                return Task.FromResult(answer ?? OperationResult.Ok());
            },
        });
        await using var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton<IWorkspaceGitChangesOperations>(changes);
            s.AddSingleton(push);
        });
        var seed = await SeedAsync(server);

        await using var committer = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        Assert.Equal("CapabilityRequired", Reason(await Call(committer, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", push = true })));
        Assert.Empty(changes.Seen);

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        changes.Failing.Add(seed.RepositoryIds[1]);
        var one = Payload(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", push = true, waitMs = 15000 }));
        Assert.Equal("Partial", one.GetProperty("outcome").GetString());
        var (ids, synchronized) = Assert.Single(pushes);
        Assert.Equal([seed.RepositoryIds[0]], ids);
        Assert.False(synchronized);
        Assert.EndsWith("Pushed.", one.GetProperty("targets")[0].GetProperty("message").GetString());

        changes.Failing.Clear();
        answer = OperationResult.Fail("Push failed.", new Dictionary<int, string> { [seed.RepositoryIds[1]] = "rejected (fetch first)" });
        var two = Payload(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", push = true, idempotencyKey = "two", waitMs = 15000 }));
        Assert.Equal("Partial", two.GetProperty("outcome").GetString());
        Assert.EndsWith("Pushed.", two.GetProperty("targets")[0].GetProperty("message").GetString());
        Assert.Contains("Not pushed: rejected (fetch first)", two.GetProperty("targets")[1].GetProperty("message").GetString());
        Assert.StartsWith("Committed", two.GetProperty("targets")[1].GetProperty("message").GetString());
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
        Assert.StartsWith("Committed.", McpResultReader.Text(await Call(both, "gm_changes_commit", Arguments())));
        Assert.True(Assert.Single(changes.Seen).StageAll);
    }

    // MCP parity (2026-12-17): with no list the commit used to be refused, and with stageAll left out an unstaged edit
    // committed nothing. It now commits what the Changes page's Commit button commits, in the mode the page offers.
    [Fact]
    public async Task With_no_list_the_commit_takes_the_Changes_page_targets_and_mode_and_leaves_out_read_only_and_tag_pinned_repositories()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 4);
        int[] ids;
        await using (var db = await server.CreateDbAsync())
        {
            var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
            links[3].IsReference = true;
            var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            // repo0: an unstaged edit. repo1: staged files. repo2: an edit on a tag. repo3: read only, with staged files.
            (int Staged, int Changed, string? Tag)[] seeds = [(0, 1, null), (2, 0, null), (0, 1, "v1.0.0"), (1, 0, null)];
            for (var i = 0; i < links.Count; i++)
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                    BranchName = seeds[i].Tag is null ? "topic" : null, CheckedOutTag = seeds[i].Tag,
                });
                db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
                    StagedCount = seeds[i].Staged, ChangedCount = seeds[i].Changed,
                });
            }

            await db.SaveChangesAsync();
            ids = links.Select(l => l.RepositoryId).ToArray();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit));

        // Something is staged (repo1), so the page offers Commit Staged: only repo1, without staging anything.
        var staged = McpResultReader.Text(await Call(client, "gm_changes_commit", new { workspaceId, message = "m", waitMs = 15000 }));
        Assert.StartsWith("Committed. alpha-repo1 ", staged);
        Assert.Equal([(ids[1], false)], changes.Seen.Select(s => (s.RepositoryId, s.StageAll)));
        Assert.EndsWith("Left out with changes (read only or on a tag): alpha-repo3.", staged);

        // Nothing staged any more: the page offers Commit All, every repository with changes that may be committed.
        await using (var db = await server.CreateDbAsync())
        {
            await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(r => r.StagedCount, 0).SetProperty(r => r.ChangedCount, 1));
        }

        changes.Seen.Clear();
        var all = McpResultReader.Text(await Call(client, "gm_changes_commit", new { workspaceId, message = "m", idempotencyKey = "second", waitMs = 15000 }));
        Assert.StartsWith("Committed. alpha-repo0 ", all);
        Assert.Equal([(ids[0], true), (ids[1], true)], changes.Seen.Select(s => (s.RepositoryId, s.StageAll)));
        Assert.EndsWith("Not pushed. Left out with changes (read only or on a tag): alpha-repo2, alpha-repo3.", all);
    }

    // Git lists a file in conflict as staged and as changed. That repository alone made the mode "staged" for all of them, and the
    // repositories with plain changes were left out without a word.
    [Fact]
    public async Task A_repository_in_conflict_is_named_with_its_reason_and_the_others_are_committed()
    {
        const string reason = "src/a.cs: This file has a conflict. Nothing was committed. Solve the conflict, then stage this file by itself.";
        var changes = new RecordingGitChanges { FailingReason = reason };
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var seed = await SeedAsync(server);
        changes.Failing.Add(seed.RepositoryIds[1]);
        await using (var db = await server.CreateDbAsync())
        {
            var conflicted = await db.WorkspaceRepositories.Where(l => l.RepositoryId == seed.RepositoryIds[1]).Select(l => l.WorkspaceRepositoryId).SingleAsync();
            await db.WorkspaceGitContextRepositoryStatuses.Where(s => s.WorkspaceRepositoryId == conflicted)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.StagedCount, 1).SetProperty(r => r.ConflictCount, 1));
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit));
        var receipt = Payload(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", waitMs = 15000 }));

        Assert.Equal([(seed.RepositoryIds[0], true), (seed.RepositoryIds[1], true)], changes.Seen.Select(s => (s.RepositoryId, s.StageAll)).Order());
        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        var targets = receipt.GetProperty("targets").EnumerateArray().ToList();
        Assert.Equal(["Succeeded", "Failed"], targets.Select(t => t.GetProperty("status").GetString()));
        Assert.Equal(reason, targets[1].GetProperty("message").GetString());
    }

    // MCP parity (2026-12-17): the Changes page warns before a commit lands on a default branch; MCP committed silently.
    [Fact]
    public async Task A_commit_onto_a_default_branch_asks_the_user_first()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
        {
            var first = await db.WorkspaceRepositories.Where(l => l.RepositoryId == seed.RepositoryIds[0]).Select(l => l.WorkspaceRepositoryId).SingleAsync();
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceRepositoryId == first)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.BranchName, "main"));
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit));

        var refused = await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m" });
        Assert.Equal("DefaultBranchCommits", Reason(refused));
        Assert.Equal("ask_user", Payload(refused).GetProperty("nextAction").GetString());
        var listed = Payload(refused).GetProperty("details").GetProperty("repositories").EnumerateArray().Single();
        Assert.Equal(("alpha-repo0", "main"), (listed.GetProperty("name").GetString(), listed.GetProperty("branch").GetString()));
        Assert.Empty(changes.Seen);

        Assert.StartsWith("Committed.", McpResultReader.Text(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", allowDefaultBranch = true, waitMs = 15000 })));
        Assert.Equal(seed.RepositoryIds, changes.Seen.Select(s => s.RepositoryId).ToArray());
    }

    [Fact]
    public async Task Pull_requests_of_several_repositories_are_created_in_one_batch_and_a_retry_opens_no_second_one()
    {
        var pullRequests = new RecordingPullRequests();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests));
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        // No repository list: every repository the New Pull Request dialog would offer, one title and body for all.
        object Arguments() => new { workspaceId = seed.WorkspaceId, title = "Shared", body = "Why.", waitMs = 15000 };

        var receipt = Payload(await Call(client, "gm_pull_request_create", Arguments()));

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var batch = Assert.Single(pullRequests.Batches);
        Assert.Equal([("Shared", "Why.", "topic", "main"), ("Shared", "Why.", "topic", "main")], batch.Select(r => (r.Title, r.Body, r.HeadBranch, r.BaseBranch)));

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
        var targets = retry.GetProperty("targets").EnumerateArray().ToList();
        Assert.Equal(["Succeeded", "Skipped"], targets.Select(t => t.GetProperty("status").GetString()));
        Assert.StartsWith("PullRequestOpen", targets[1].GetProperty("message").GetString());
        Assert.Equal([seed.RepositoryIds[1]], pullRequests.Batches[1].Select(r => r.RepositoryId));
    }

    [Fact]
    public async Task One_pull_request_without_a_base_refuses_the_whole_batch_before_anything_is_sent()
    {
        var pullRequests = new RecordingPullRequests();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests));
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
        {
            // The second repository's branch was created from release/2, which was never pushed.
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == seed.RepositoryIds[1]);
            db.WorkspaceRepositoryBranchBaselines.Add(new WorkspaceRepositoryBranchBaseline
            {
                WorkspaceFeatureContextId = seed.ContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "topic",
                ParentBranchName = "release/2", BaseCommitSha = "abc123", CreatedAtUtc = DateTime.UtcNow,
            });
            db.RepositoryBranches.Add(new RepositoryBranch { WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "origin/main", IsRemote = true, IsDefault = true });
            await db.SaveChangesAsync();
        }
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var refused = await Call(client, "gm_pull_request_create", new { workspaceId = seed.WorkspaceId, title = "Shared" });

        Assert.Equal("ParentBranchNotPublished", Reason(refused));
        Assert.Equal("ask_user", Payload(refused).GetProperty("nextAction").GetString());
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
        var refused = await Call(committer, "gm_publish", new { workspaceId });
        Assert.Equal("CapabilityRequired", Reason(refused));
        Assert.Equal(["push"], Payload(refused).GetProperty("details").GetProperty("missing").EnumerateArray().Select(m => m.GetString()!));
        Assert.DoesNotContain("git", Payload(refused).GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fake.Calls);

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        var receipt = Payload(await Call(client, "gm_publish", new { workspaceId, maxLevel = 2, waitMs = 15000 }));

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        // The Agents page names the operation as the Repositories page does, not by its intent.
        Assert.Equal("Update and Push", Components.AiOperations.AgentRequestText.IntentName(Services.Mcp.Tools.McpUpdateAndPush.Intent.Intent));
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

        var receipt = Payload(await Call(client, "gm_publish", new { workspaceId, waitMs = 15000 }));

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

        var refused = await Call(client, "gm_publish", new { workspaceId });
        Assert.Equal("DefaultBranchCommits", Reason(refused));
        Assert.Equal("ask_user", Payload(refused).GetProperty("nextAction").GetString());
        Assert.DoesNotContain("ExecuteAsync", fake.Calls);

        var receipt = Payload(await Call(client, "gm_publish", new { workspaceId, allowDefaultBranch = true, waitMs = 15000 }));
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_change_without_a_context_is_refused_once_the_workspace_has_features()
    {
        var changes = new RecordingGitChanges();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var seed = await SeedAsync(server);
        await AddFeatureAsync(server, seed.WorkspaceId);
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: Full));
        var repositories = new[] { new { repositoryId = seed.RepositoryIds[0] } };

        var refused = await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", repositories });

        Assert.Equal("ContextRequired", Reason(refused));
        Assert.Equal(seed.ContextId, Payload(refused).GetProperty("details").GetProperty("workspaceContextId").GetInt32());
        Assert.Empty(changes.Seen);

        // Naming the main checkouts is allowed; reading without a context still is.
        Assert.StartsWith("Committed.", McpResultReader.Text(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId, message = "m", repositories, waitMs = 15000 })));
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

        var list = Payload(await client.CallToolAsync("gm_workspace_status"));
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
        await using var server = await McpTestServer.StartAsync(s =>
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

        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_changes_commit", new { workspaceId = seed.WorkspaceId, message = "m", repositories = one })));
        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_pull_request_create", new { workspaceId = seed.WorkspaceId, repositoryIds = new[] { seed.RepositoryIds[0] }, title = "t" })));
        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_publish", new { workspaceId = seed.WorkspaceId })));

        Assert.Empty(changes.Seen);
        Assert.Empty(pullRequests.Batches);
        Assert.DoesNotContain("ExecuteAsync", fake.Calls);
    }
}
