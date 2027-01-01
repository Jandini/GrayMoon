using System.Reflection;
using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Work authorizations through real HTTP: a client whose own permissions stop at local changes, that a person allowed to
/// ask for commit and push, may do either only in the Feature, for the time and with the operations a person approved.
/// </summary>
public sealed class McpWorkAuthorizationTests
{
    private const McpCapabilities Local = McpCapabilities.Default;
    private const McpCapabilities Push = McpCapabilities.Commit | McpCapabilities.RemotePush;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private sealed class Fixture : IAsyncDisposable
    {
        public required McpTestServer Server { get; init; }

        /// <summary>Every change a tool asked for, by the method that would make it. None means nothing changed anywhere.</summary>
        public required List<string> Changes { get; init; }

        public required List<string?> MergeChecks { get; init; }
        public required int WorkspaceId { get; init; }
        public required int MainId { get; init; }
        public required int FeatureId { get; init; }
        public required int OtherFeatureId { get; init; }
        public required int RepositoryId { get; init; }

        public WorkAuthorizationStore Store => Server.Services.GetRequiredService<WorkAuthorizationStore>();

        public async Task<(McpClient Client, int GrantId)> ConnectAsync(string clientId = "claude", McpCapabilities capabilities = Local, McpCapabilities? max = Push)
        {
            var (grant, token) = await Server.Grants.CreateAsync(clientId, capabilities, maxCapabilities: max);
            return (await Server.ConnectAsync(token), grant.GrantId);
        }

        public async Task<string> ApprovedAsync(int grantId, McpCapabilities capabilities = Push, int? contextId = null)
        {
            var request = await Store.RequestAsync(grantId, WorkspaceId, new WorkspaceFeatureContextId(contextId ?? FeatureId), capabilities, null, null);
            Assert.True(await Store.ApproveAsync(request.Authorization.AuthorizationId, Hour));
            return request.Authorization.AuthorizationId;
        }

        public object Commit(int? contextId = null, bool push = false, string? key = null) =>
            new { workspaceId = WorkspaceId, contextId = contextId ?? FeatureId, repositoryId = RepositoryId, message = "Add a", push, idempotencyKey = key, waitMs = 15000 };

        public (string Tool, object Arguments) CallOf(string what, int? contextId = null)
        {
            var context = contextId ?? FeatureId;
            return what switch
            {
                "commit" => ("gm_changes_commit", Commit(context)),
                "commit and push" => ("gm_changes_commit", Commit(context, push: true)),
                "push" => ("gm_publish", new { workspaceId = WorkspaceId, contextId = context, mode = "push", waitMs = 15000 }),
                "update" => ("gm_publish", new { workspaceId = WorkspaceId, contextId = context, mode = "update", waitMs = 15000 }),
                "update and push" => ("gm_publish", new { workspaceId = WorkspaceId, contextId = context, mode = "update_and_push", waitMs = 15000 }),
                "pull request" => ("gm_pull_request_create", new { workspaceId = WorkspaceId, contextId = context, title = "Add a", body = "Why.", waitMs = 15000 }),
                "prepare" => ("gm_workspace_prepare", new { workspaceId = WorkspaceId, contextId = context, branchName = "feature/x", updateDependencies = true, waitMs = 15000 }),
                _ => throw new ArgumentOutOfRangeException(nameof(what), what, null),
            };
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private static async Task<Fixture> StartAsync()
    {
        var changes = new List<string>();
        var checks = new List<string?>();
        void Changed(string what)
        {
            lock (changes)
                changes.Add(what);
        }

        var (git, _) = McpFake<IWorkspaceGitChangesOperations>.Create(new()
        {
            ["GetAsync"] = _ => Task.FromResult<WorkspaceGitChangesView?>(null),
            ["CommitAsync"] = _ =>
            {
                Changed("commit");
                return Task.FromResult(new GitChangesCommitResult { Success = true, CommitSha = "0123456789abcdef0123456789abcdef01234567" });
            },
        });
        var (push, _) = McpFake<IWorkspacePushOperations>.Create(new()
        {
            ["GetPlanAsync"] = _ => Task.FromResult(new WorkspacePushPlan(new HashSet<int>(), new HashSet<string>(), false)),
            ["GetRepositoryIdsNeedingPushAsync"] = _ => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>()),
            ["PushAsync"] = _ =>
            {
                Changed("push");
                return Task.FromResult(OperationResult.Ok());
            },
            ["PushSingleAsync"] = _ =>
            {
                Changed("push");
                return Task.FromResult(OperationResult.Ok());
            },
        });
        var (pullRequests, _) = McpFake<IWorkspacePullRequestOperations>.Create(new()
        {
            ["CreateAsync"] = args =>
            {
                Changed("pull request");
                return Task.FromResult<IReadOnlyList<CreatePullRequestResult>>([.. ((IReadOnlyList<CreatePullRequestRequest>)args[1]!).Select(r => new CreatePullRequestResult
                {
                    RepositoryId = r.RepositoryId, RepositoryName = r.RepositoryName, Success = true, PullRequestNumber = 7, PullRequestUrl = "https://github.com/example-org/a/pull/7",
                })]);
            },
        });
        var (update, _) = McpFake<IWorkspaceUpdateOperations>.Create(new()
        {
            ["UpdateAsync"] = _ =>
            {
                Changed("update");
                return Task.FromResult(DependencyUpdateRunResult.Ok(new HashSet<int> { 1 }));
            },
        });
        var (review, _) = McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>())),
            ["ExecuteAsync"] = args =>
            {
                Changed("update and push");
                var command = (UpdateAndPushCommand)args[0]!;
                return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.Completed, "Update and push complete."));
            },
        });
        var (prepare, _) = McpFake<IWorkspacePreparationOperations>.Create(new()
        {
            ["PrepareAsync"] = _ =>
            {
                Changed("prepare");
                return Task.FromResult(new PrepareWorkspaceResult(true, new Dictionary<int, string>()));
            },
        });
        var plan = new MergePlan(null, [new MergeTarget(1, "example-core", 1, 11, new string('a', 40), MergeTargetState.Pending)]);
        var (merging, _) = McpFake<IWorkspaceMergeOperations>.Create(new()
        {
            ["PlanAsync"] = _ => Task.FromResult(plan),
            ["PlanMethodsAsync"] = args => Task.FromResult(new MergeMethodPlan(
                ((IReadOnlyList<MergeMethodTarget>)args[1]!).ToDictionary(t => t.RepositoryId, _ => MergeMethod.Squash), [], [], [])),
            ["RunAsync"] = args => MergeAsync((MergeRun)args[0]!),
        });
        async Task<MergeRunResult> MergeAsync(MergeRun run)
        {
            var active = await run.CheckAuthorization(CancellationToken.None);
            checks.Add(active);
            Changed("merge");
            return new MergeRunResult(active is null ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Blocked, active ?? "Merged.", [], 1);
        }

        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton(git);
            s.AddSingleton(push);
            s.AddSingleton(pullRequests);
            s.AddSingleton(update);
            s.AddSingleton(review);
            s.AddSingleton(prepare);
            s.AddScoped(_ => merging);
        });
        server.Worker.IsWorkerConnected = true;
        var (workspaceId, mainId) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var db = await server.CreateDbAsync();
        await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
        var link = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspaceId);
        db.RepositoryBranches.Add(new RepositoryBranch { WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "origin/main", IsRemote = true, IsDefault = true });
        var features = new List<int>();
        foreach (var name in new[] { "login", "other" })
        {
            var now = DateTime.UtcNow;
            var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = name, LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            features.Add(context.WorkspaceFeatureContextId);
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorktreePath = $@"C:\wt\{name}",
                BaseCommitSha = "base", ParentBranchName = "origin/main", CreatedAt = now, State = WorkspaceFeatureRepositoryState.Ready,
            });
        }

        foreach (var contextId in features.Append(mainId))
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "feature/a", HeadCommit = "aaaaaaaaaaaaaaaa",
                OutgoingCommits = 1, BranchHasUpstream = true, DependencyLevel = 1,
            });
            db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, Path = "src/a.cs", WorktreeChange = GitChangeKind.Modified, IsTracked = true,
            });
        }

        await db.SaveChangesAsync();
        return new Fixture
        {
            Server = server, Changes = changes, MergeChecks = checks, WorkspaceId = workspaceId, MainId = mainId, FeatureId = features[0], OtherFeatureId = features[1], RepositoryId = link.RepositoryId,
        };
    }

    private static JsonElement Refused(CallToolResult result, string reason, bool? elevatable = null, string next = "ask_user")
    {
        Assert.True(result.IsError);
        var payload = McpResultReader.Read(result).Payload;
        Assert.Equal(reason, payload.GetProperty("reason").GetString());
        if (elevatable is { } expected)
        {
            Assert.Equal(next, payload.GetProperty("nextAction").GetString());
            Assert.Equal(expected, payload.GetProperty("details").GetProperty("elevatable").GetBoolean());
            Assert.NotEmpty(payload.GetProperty("details").GetProperty("hint").GetString()!);
        }

        return payload;
    }

    private static IEnumerable<string?> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString());

    private static JsonElement Succeeded(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        // A finished commit is answered in one line, without a receipt.
        if (McpResultReader.Text(result).StartsWith("Committed", StringComparison.Ordinal))
            return default;
        var payload = McpResultReader.Read(result).Payload;
        Assert.Equal("Succeeded", payload.GetProperty("outcome").GetString());
        return payload;
    }

    [Theory]
    [InlineData("commit", "commit")]
    [InlineData("commit and push", "commit,push")]
    [InlineData("push", "commit,push")]
    [InlineData("update", "commit")]
    [InlineData("update and push", "commit,push")]
    [InlineData("pull request", "push")]
    [InlineData("prepare", "commit")]
    public async Task Without_an_authorization_a_commit_or_push_is_refused_and_the_answer_says_it_can_be_asked_for(string what, string missing)
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        var (tool, arguments) = f.CallOf(what);

        var payload = Refused(await Call(client, tool, arguments), "AuthorizationRequired", elevatable: true);

        Assert.Equal(missing.Split(','), Strings(payload.GetProperty("details").GetProperty("missing")));
        Assert.Contains("gm_authorization", payload.GetProperty("details").GetProperty("hint").GetString());
        Assert.Empty(f.Changes);
        await using var db = await f.Server.CreateDbAsync();
        Assert.Empty(await db.OperationReceipts.ToListAsync());
    }

    [Theory]
    [InlineData("commit", "commit")]
    [InlineData("commit and push", "commit")]
    [InlineData("push", "push")]
    [InlineData("update", "update")]
    [InlineData("update and push", "update and push")]
    [InlineData("pull request", "pull request")]
    [InlineData("prepare", "prepare")]
    public async Task With_an_approved_authorization_it_runs_and_the_receipt_names_the_authorization(string what, string change)
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        var requested = McpResultReader.Read(await Call(client, "gm_authorization",
            new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "push" }, note = "To finish it" })).Payload;
        Assert.Equal("awaiting_approval", requested.GetProperty("state").GetString());
        var id = requested.GetProperty("authorizationId").GetString()!;
        Assert.True(await f.Store.ApproveAsync(id, Hour));
        Assert.Null((await f.Store.GetAsync(id))!.LastUsedAt);
        var (tool, arguments) = f.CallOf(what);

        Succeeded(await Call(client, tool, arguments));

        Assert.Contains(change, f.Changes);
        await using var db = await f.Server.CreateDbAsync();
        Assert.Equal(id, (await db.OperationReceipts.SingleAsync()).AuthorizationId);
        Assert.Equal(f.Server.Clock.GetUtcNow(), (await f.Store.GetAsync(id))!.LastUsedAt);
    }

    /// <summary>The agent of a removed Feature learns that its authorization is closed, also while it waits for a decision.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_authorization_of_a_removed_Feature_reads_closed_and_commits_nothing(bool approved)
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = approved
            ? await f.ApprovedAsync(grantId)
            : (await f.Store.RequestAsync(grantId, f.WorkspaceId, new WorkspaceFeatureContextId(f.FeatureId), Push, null, null)).Authorization.AuthorizationId;
        var waiting = approved ? null : Call(client, "gm_authorization", new { action = "get", authorizationId = id, waitMs = 15000 });

        await using (var db = await f.Server.CreateDbAsync())
        {
            await f.Server.Services.GetRequiredService<RemovedContextApprovals>().DeleteFeatureAsync(
                db, f.WorkspaceId, new WorkspaceFeatureContextId(f.FeatureId),
                () => db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == f.FeatureId).ExecuteDeleteAsync(), CancellationToken.None);
        }

        var payload = McpResultReader.Read(await (waiting ?? Call(client, "gm_authorization", new { action = "get", authorizationId = id })).WaitAsync(TimeSpan.FromSeconds(20))).Payload;
        Assert.Equal(("closed", "none"), (payload.GetProperty("state").GetString(), payload.GetProperty("nextAction").GetString()));
        Assert.True((await Call(client, "gm_changes_commit", f.Commit())).IsError);
        Assert.Empty(f.Changes);
        Assert.Null(await f.Store.FindOpenAsync(grantId, f.FeatureId));
        Assert.False(await f.Store.TryUseAsync(id));
    }

    [Fact]
    public async Task Work_the_client_may_do_anyway_uses_no_authorization()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync(capabilities: Local | McpCapabilities.Commit);
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);

        Succeeded(await Call(client, "gm_changes_commit", f.Commit()));

        Assert.Null((await f.Store.GetAsync(id))!.LastUsedAt);
        await using var db = await f.Server.CreateDbAsync();
        Assert.Null((await db.OperationReceipts.SingleAsync()).AuthorizationId);
    }

    [Fact]
    public async Task An_authorization_to_commit_does_not_push()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        await f.ApprovedAsync(grantId, McpCapabilities.Commit);

        Succeeded(await Call(client, "gm_changes_commit", f.Commit()));
        foreach (var what in new[] { "commit and push", "push", "pull request" })
        {
            var (tool, arguments) = f.CallOf(what);
            var payload = Refused(await Call(client, tool, arguments), "AuthorizationRequired", elevatable: true);
            Assert.Equal(["push"], Strings(payload.GetProperty("details").GetProperty("missing")));
            Assert.Contains("release it", payload.GetProperty("details").GetProperty("hint").GetString());
        }

        Assert.Equal(["commit"], f.Changes);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("denied")]
    [InlineData("released")]
    [InlineData("pending")]
    public async Task An_authorization_that_is_not_approved_and_in_time_allows_nothing(string end)
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        if (end is "denied" or "pending")
        {
            var request = await f.Store.RequestAsync(grantId, f.WorkspaceId, new WorkspaceFeatureContextId(f.FeatureId), Push, null, null);
            if (end == "denied")
                Assert.True(await f.Store.DenyAsync(request.Authorization.AuthorizationId));
        }
        else
        {
            var id = await f.ApprovedAsync(grantId);
            if (end == "expired")
                f.Server.Clock.Advance(Hour);
            else if (end == "revoked")
                Assert.True(await f.Store.RevokeAsync(id));
            else
                Assert.Equal("closed", McpResultReader.Read(await Call(client, "gm_authorization", new { action = "release", authorizationId = id })).Payload.GetProperty("state").GetString());
        }

        Refused(await Call(client, "gm_changes_commit", f.Commit()), "AuthorizationRequired", elevatable: true, next: end == "pending" ? "wait" : "ask_user");
        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task An_authorization_holds_only_in_its_Feature()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        await f.ApprovedAsync(grantId);

        Refused(await Call(client, "gm_changes_commit", f.Commit(f.OtherFeatureId)), "AuthorizationRequired", elevatable: true);
        Refused(await Call(client, "gm_changes_commit", f.Commit(f.MainId)), "AuthorizationRequired", elevatable: false);
        var (tool, arguments) = f.CallOf("push", f.MainId);
        Refused(await Call(client, tool, arguments), "AuthorizationRequired", elevatable: false);
        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task An_authorization_holds_only_for_the_client_it_was_given_to_and_the_other_cannot_see_it()
    {
        await using var f = await StartAsync();
        var (claude, claudeGrant) = await f.ConnectAsync();
        await using var ownedClaude = claude;
        var (codex, _) = await f.ConnectAsync("codex");
        await using var ownedCodex = codex;
        var id = await f.ApprovedAsync(claudeGrant);

        Refused(await Call(codex, "gm_changes_commit", f.Commit()), "AuthorizationRequired", elevatable: true);
        foreach (var action in new[] { "get", "release" })
        {
            Refused(await Call(codex, "gm_authorization", new { action, authorizationId = id }), "AuthorizationNotFound");
            Refused(await Call(codex, "gm_authorization", new { action, workspaceId = f.WorkspaceId, contextId = f.FeatureId }), "AuthorizationNotFound");
        }

        Refused(await Call(codex, "gm_authorization", new { action = "get", authorizationId = "wa_" + new string('0', 32) }), "AuthorizationNotFound");
        Assert.Equal(WorkAuthorizationState.Approved, (await f.Store.GetAsync(id))!.State);
        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task A_merge_takes_commit_and_push_from_the_ceiling_because_a_person_approves_the_merge_itself()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync(capabilities: Local | McpCapabilities.Destructive);
        await using var owned = client;
        var merges = f.Server.Services.GetRequiredService<MergeAuthorizationStore>();

        var receipt = McpResultReader.Read(await Call(client, "gm_merge", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId, waitMs = 0 })).Payload;
        MergeAuthorization? pending = null;
        for (var attempt = 0; attempt < 600 && pending is null; attempt++)
        {
            pending = (await merges.ListPendingAsync()).FirstOrDefault();
            if (pending is null)
                await Task.Delay(25);
        }

        Assert.True(await merges.ApproveAsync(pending!.AuthorizationId));
        var settled = McpResultReader.Read(await Call(client, "gm_operation", new { operationId = receipt.GetProperty("operationId").GetString(), waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", settled.GetProperty("outcome").GetString());
        Assert.Null(Assert.Single(f.MergeChecks));
        Assert.Empty(await f.Store.ListPendingAsync());
        await using var db = await f.Server.CreateDbAsync();
        Assert.Null((await db.OperationReceipts.SingleAsync()).AuthorizationId);
    }

    [Fact]
    public async Task A_client_without_a_ceiling_still_needs_commit_and_push_of_its_own_to_merge()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync(capabilities: Local | McpCapabilities.Destructive, max: null);
        await using var owned = client;

        var payload = Refused(await Call(client, "gm_merge", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId }), "CapabilityRequired");

        Assert.Equal(["commit", "push"], Strings(payload.GetProperty("details").GetProperty("missing")));
        // The tool is listed: a reconnect changes nothing, so the text does not say it would.
        Assert.Contains(await client.ListToolsAsync(), t => t.Name == "gm_merge");
        Assert.Equal(
            "Merge (it merges, commits and pushes) needs the permission commit, push, which this client does not have. Ask the user to change it in GrayMoon, Settings, AI agents "
            + "(\"Work in Features\" lets it commit in a Feature, and push there with their approval). Do not do this work another way.",
            payload.GetProperty("message").GetString());
        Assert.Empty(f.Changes);
    }

    /// <summary>
    /// Every refusal for a missing permission names it and where a person changes it. Only the one of a tool that is not
    /// listed says that the list shows it after a reconnect.
    /// </summary>
    [Fact]
    public async Task Only_the_refusal_of_a_tool_that_is_not_listed_speaks_of_the_tool_list()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync(max: null);
        await using var owned = client;
        var (committer, _) = await f.ConnectAsync("codex", capabilities: Local | McpCapabilities.Commit, max: null);
        await using var ownedCommitter = committer;
        async Task<string> MessageAsync(McpClient by, string tool, object arguments) =>
            Refused(await Call(by, tool, arguments), "CapabilityRequired").GetProperty("message").GetString()!;

        Assert.Equal(
            "gm_merge needs the permission ask_to_merge_or_remove, which this client does not have. Ask the user to change it in GrayMoon, Settings, AI agents; "
            + "the tool list shows it after the client reconnects. Do not do this work another way.",
            await MessageAsync(client, "gm_merge", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId }));
        Assert.Equal(
            "Returning repositories that need review needs the permission ask_to_merge_or_remove, which this client does not have. Ask the user to change it in GrayMoon, Settings, AI agents. "
            + "Do not do this work another way.",
            await MessageAsync(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, approvalId = "anything" }));
        foreach (var (by, call) in new[] { (client, f.CallOf("prepare")), (committer, f.CallOf("commit and push")), (committer, f.CallOf("push")) })
        {
            var message = await MessageAsync(by, call.Tool, call.Arguments);
            Assert.Contains("(\"Work in Features\" lets it commit in a Feature, and push there with their approval).", message);
            Assert.DoesNotContain("tool list", message);
        }

        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task An_authorization_never_lets_a_client_merge()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        await f.ApprovedAsync(grantId);

        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "gm_merge");
        var payload = Refused(await Call(client, "gm_merge", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId }), "CapabilityRequired");

        Assert.Equal(["ask_to_merge_or_remove"], Strings(payload.GetProperty("details").GetProperty("missing")));
        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task A_lowered_ceiling_or_a_revoked_grant_ends_what_was_approved_at_once()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);
        var effective = f.Server.Services.GetRequiredService<McpEffectiveAccess>();
        var caller = (await f.Server.Grants.GetActiveAsync(grantId))!;

        Assert.True(await f.Server.Grants.SetCeilingAsync(grantId, McpCapabilities.Commit));
        var payload = Refused(await Call(client, "gm_publish", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId, mode = "push" }), "AuthorizationRequired", elevatable: false);
        // The whole authorization ended, not only its push.
        Assert.Equal(["commit", "push"], Strings(payload.GetProperty("details").GetProperty("missing")));

        Assert.True(await f.Server.Grants.SetCeilingAsync(grantId, null));
        Refused(await Call(client, "gm_changes_commit", f.Commit()), "CapabilityRequired");
        // A call that was authenticated before the change gets the answer of now.
        Assert.False((await effective.ResolveAsync(caller, f.WorkspaceId, f.FeatureId, CancellationToken.None)).Covers(McpCapabilities.Commit));

        // It was revoked with the ceiling: raising the ceiling again does not bring it back.
        Assert.Equal(WorkAuthorizationState.Revoked, (await f.Store.GetAsync(id))!.State);
        Assert.True(await f.Server.Grants.SetCeilingAsync(grantId, Push));
        Assert.False((await effective.ResolveAsync(caller, f.WorkspaceId, f.FeatureId, CancellationToken.None)).Covers(McpCapabilities.Commit));

        var renewed = await f.ApprovedAsync(grantId);
        Assert.True((await effective.ResolveAsync(caller, f.WorkspaceId, f.FeatureId, CancellationToken.None)).Covers(Push));
        Assert.True(await f.Server.Grants.RevokeAsync(grantId));
        Assert.False((await effective.ResolveAsync(caller, f.WorkspaceId, f.FeatureId, CancellationToken.None)).Covers(McpCapabilities.Read));
        Assert.Equal(WorkAuthorizationState.Revoked, (await f.Store.GetAsync(renewed))!.State);
        await Assert.ThrowsAnyAsync<Exception>(() => Call(client, "gm_changes_commit", f.Commit()));
        Assert.Empty(f.Changes);
    }

    /// <summary>Regression: a base raised to include commit ended the approved commit and push, so the push was refused.</summary>
    [Fact]
    public async Task A_base_raised_to_commit_leaves_the_push_of_an_approved_authorization()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);
        Assert.True(await f.Server.Grants.SetCapabilitiesAsync(grantId, Local | McpCapabilities.Commit));
        var (tool, arguments) = f.CallOf("push");

        Succeeded(await Call(client, tool, arguments));

        Assert.Equal(["push"], f.Changes);
        await using var db = await f.Server.CreateDbAsync();
        Assert.Equal(id, (await db.OperationReceipts.SingleAsync()).AuthorizationId);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("push")]
    public async Task A_retry_of_a_settled_operation_gets_its_receipt_after_the_authorization_was_revoked(string what)
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);
        Task<CallToolResult> RunAsync(string key) => what == "commit"
            ? Call(client, "gm_changes_commit", f.Commit(key: key))
            : Call(client, "gm_publish", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId, mode = "push", idempotencyKey = key, waitMs = 15000 });
        var first = Succeeded(await RunAsync("k1"));
        Assert.True(await f.Store.RevokeAsync(id));

        var result = await RunAsync("k1");
        var again = Succeeded(result);

        if (what == "commit")
        {
            Assert.Contains("Same request as before: nothing new was done.", McpResultReader.Text(result));
        }
        else
        {
            Assert.Equal(first.GetProperty("operationId").GetString(), again.GetProperty("operationId").GetString());
            Assert.True(again.GetProperty("replayed").GetBoolean());
        }

        Refused(await RunAsync("k2"), "AuthorizationRequired", elevatable: true);
        Assert.Equal([what], f.Changes);
    }

    /// <summary>The operation is admitted, and the authorization ends before its use is recorded: the work never runs.</summary>
    [Fact]
    public async Task An_authorization_revoked_while_the_operation_is_admitted_stops_its_work()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);
        var runner = f.Server.Services.GetRequiredService<WorkspaceOperationRunner>();
        var revoked = 0;
        void Revoke()
        {
            if (Interlocked.Exchange(ref revoked, 1) == 0)
                Assert.True(f.Store.RevokeAsync(id).GetAwaiter().GetResult());
        }

        runner.Changed += Revoke;
        try
        {
            Refused(await Call(client, "gm_changes_commit", f.Commit()), "AuthorizationRequired", elevatable: true);
        }
        finally
        {
            runner.Changed -= Revoke;
        }

        Assert.Equal(1, revoked);
        Assert.Empty(f.Changes);
        await using var db = await f.Server.CreateDbAsync();
        var receipt = await db.OperationReceipts.SingleAsync();
        Assert.Equal((id, (int)ExecutionState.Settled, (int?)OperationOutcomeStatus.Blocked), (receipt.AuthorizationId, receipt.ExecutionState, receipt.Outcome));
        Assert.Null((await f.Store.GetAsync(id))!.LastUsedAt);
        // The lock is free again.
        Assert.True(AgentContextLockProbe.StructuralStarts(f.Server, f.WorkspaceId));
    }

    /// <summary>
    /// The stopped operation keeps its idempotency key, so the refusal and its receipt say that only a new key runs the
    /// work, also once a new authorization is approved.
    /// </summary>
    [Fact]
    public async Task A_retry_of_an_operation_stopped_at_admission_needs_a_new_key_and_the_answers_say_so()
    {
        const string newKey = "A retry needs a new idempotencyKey";
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);

        var refusal = Refused(await WhenAdmittedAsync(f, () => f.Store.RevokeAsync(id), () => Call(client, "gm_changes_commit", f.Commit(key: "k1"))),
            "AuthorizationRequired", elevatable: true);

        string stopped;
        await using (var db = await f.Server.CreateDbAsync())
            stopped = (await db.OperationReceipts.SingleAsync()).OperationId;
        Assert.Equal(stopped, refusal.GetProperty("details").GetProperty("operationId").GetString());
        Assert.Contains(stopped, refusal.GetProperty("message").GetString());
        Assert.Contains(newKey, refusal.GetProperty("message").GetString());
        Assert.Equal(["commit"], Strings(refusal.GetProperty("details").GetProperty("missing")));

        await f.ApprovedAsync(grantId);
        var replayed = McpResultReader.Read(await Call(client, "gm_changes_commit", f.Commit(key: "k1"))).Payload;
        Assert.Equal((stopped, "Blocked", true),
            (replayed.GetProperty("operationId").GetString(), replayed.GetProperty("outcome").GetString(), replayed.GetProperty("replayed").GetBoolean()));
        Assert.Contains(newKey, replayed.GetProperty("summary").GetString());
        Assert.Empty(f.Changes);

        Succeeded(await Call(client, "gm_changes_commit", f.Commit(key: "k2")));
        Assert.Equal(["commit"], f.Changes);
    }

    /// <summary>
    /// A wider base revokes the authorization too: the stopped call then needs no new one, only a new key. Also when the
    /// client may now do everything everywhere, so that its grant depends on no context any more.
    /// </summary>
    [Theory]
    [InlineData(McpCapabilities.Commit)]
    [InlineData(Push)]
    public async Task An_operation_stopped_because_the_permissions_grew_is_told_to_run_again_and_not_to_ask(McpCapabilities added)
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        await f.ApprovedAsync(grantId, McpCapabilities.Commit);

        var refusal = Refused(await WhenAdmittedAsync(f, async () => await f.Server.Grants.SetCapabilitiesAsync(grantId, Local | added),
            () => Call(client, "gm_changes_commit", f.Commit(key: "k1"))), "AuthorizationRequired");

        // Nothing to ask the user for: the same call with a new key.
        Assert.Equal("fix_arguments", refusal.GetProperty("nextAction").GetString());
        Assert.Contains("Run it again with a new idempotencyKey", refusal.GetProperty("message").GetString());
        Assert.False(refusal.GetProperty("details").GetProperty("elevatable").GetBoolean());
        Assert.Empty(refusal.GetProperty("details").GetProperty("missing").EnumerateArray());
        Assert.Contains("needs no authorization", refusal.GetProperty("details").GetProperty("hint").GetString());
        Assert.Empty(f.Changes);
        Succeeded(await Call(client, "gm_changes_commit", f.Commit(key: "k2")));
    }

    [Fact]
    public async Task An_operation_stopped_because_the_grant_was_revoked_names_the_reason_and_the_operation()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        await f.ApprovedAsync(grantId);

        var refusal = Refused(await WhenAdmittedAsync(f, () => f.Server.Grants.RevokeAsync(grantId), () => Call(client, "gm_changes_commit", f.Commit())),
            "CapabilityRequired");

        await using var db = await f.Server.CreateDbAsync();
        var stopped = (await db.OperationReceipts.SingleAsync()).OperationId;
        Assert.Equal($"The access of this client was removed or replaced. {stopped} did no work.", refusal.GetProperty("message").GetString());
        Assert.Equal("ask_user", refusal.GetProperty("nextAction").GetString());
        Assert.Empty(f.Changes);
    }

    /// <summary>Runs <paramref name="change"/> once, after the operation of <paramref name="call"/> was admitted and before its work may run.</summary>
    private static async Task<CallToolResult> WhenAdmittedAsync(Fixture f, Func<Task<bool>> change, Func<Task<CallToolResult>> call)
    {
        var runner = f.Server.Services.GetRequiredService<WorkspaceOperationRunner>();
        var done = 0;
        void Change()
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
                Assert.True(change().GetAwaiter().GetResult());
        }

        runner.Changed += Change;
        try
        {
            var result = await call();
            Assert.Equal(1, done);
            return result;
        }
        finally
        {
            runner.Changed -= Change;
        }
    }

    [Fact]
    public async Task A_reader_that_fails_on_the_change_does_not_stop_the_operation()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var id = await f.ApprovedAsync(grantId);
        f.Store.Changed += () => throw new InvalidOperationException("The page is gone.");

        Succeeded(await Call(client, "gm_changes_commit", f.Commit()));

        Assert.Equal(["commit"], f.Changes);
        Assert.NotNull((await f.Store.GetAsync(id))!.LastUsedAt);
    }

    [Fact]
    public async Task A_start_checks_what_it_needs_itself_and_one_without_a_context_gets_the_base_only()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        await f.ApprovedAsync(grantId);
        var operations = f.Server.Services.GetRequiredService<McpOperations>();
        var optedIn = (await f.Server.Grants.GetActiveAsync(grantId))!;
        McpOperationStart Start(McpCaller caller, int? contextId) => new(caller, OperationDescriptors.ChangesCommit,
            OperationScope.Structural(f.WorkspaceId), null, "fingerprint", TimeSpan.FromSeconds(15), f.Server.Clock.GetUtcNow().AddMinutes(1), contextId, McpCapabilities.Commit);
        Task<OperationOutcomeReport?> Work(IOperationContext operation, CancellationToken cancellationToken)
        {
            f.Changes.Add("work");
            return Task.FromResult<OperationOutcomeReport?>(new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "Done."));
        }

        Refused(await operations.StartAsync(Start(optedIn, null), Work, CancellationToken.None), "AuthorizationRequired", elevatable: false);
        var (other, otherId) = await f.ConnectAsync("codex", max: null);
        await using var ownedToo = other;
        Refused(await operations.StartAsync(Start((await f.Server.Grants.GetActiveAsync(otherId))!, f.FeatureId), Work, CancellationToken.None), "CapabilityRequired");
        Assert.Empty(f.Changes);
        Succeeded(await operations.StartAsync(Start(optedIn, f.FeatureId), Work, CancellationToken.None));
        Assert.Equal(["work"], f.Changes);
    }

    [Fact]
    public async Task A_client_that_may_not_ask_sees_and_gets_nothing_of_it()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync(max: null);
        await using var owned = client;

        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name is "gm_authorization" or "gm_changes_commit" or "gm_publish");
        Refused(await Call(client, "gm_authorization", new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "commit" } }), "NotElevatable");
        Refused(await Call(client, "gm_changes_commit", f.Commit()), "CapabilityRequired");
        foreach (var view in new object[] { new { workspaceId = f.WorkspaceId, contextId = f.FeatureId }, new { workspaceId = f.WorkspaceId, view = "contexts" }, new { } })
        {
            var text = McpResultReader.Read(await Call(client, "gm_workspace_status", view)).Payload.GetRawText();
            Assert.DoesNotContain("elevatable", text);
            Assert.DoesNotContain("\"authorization\"", text);
        }

        Assert.Empty(await f.Store.ListPendingAsync());
    }

    /// <summary>
    /// Regression: once the client could ask for nothing more, get and release of its own authorization were refused with
    /// NotElevatable, so it never learned that the authorization had ended. Asking for a new one is still refused, and
    /// another client's authorization still looks like an unknown one.
    /// </summary>
    [Theory]
    [InlineData("get", false)]
    [InlineData("get", true)]
    [InlineData("release", false)]
    [InlineData("release", true)]
    public async Task A_client_that_may_no_longer_ask_still_gets_its_own_authorization(string action, bool byBase)
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var (other, otherGrantId) = await f.ConnectAsync("codex");
        await using var ownedOther = other;
        var revoked = await f.ApprovedAsync(grantId);
        var denied = (await f.Store.RequestAsync(grantId, f.WorkspaceId, new WorkspaceFeatureContextId(f.OtherFeatureId), Push, null, null)).Authorization.AuthorizationId;
        Assert.True(await f.Store.DenyAsync(denied));
        var foreign = await f.ApprovedAsync(otherGrantId);
        Assert.True(byBase ? await f.Server.Grants.SetCapabilitiesAsync(grantId, Local | Push) : await f.Server.Grants.SetCeilingAsync(grantId, null));
        Task<CallToolResult> AskAsync(string id) => Call(client, "gm_authorization", new { action, authorizationId = id });

        foreach (var (id, state) in new[] { (revoked, "revoked"), (denied, "denied") })
        {
            var result = await AskAsync(id);
            var payload = McpResultReader.Read(result).Payload;
            Assert.False(payload.TryGetProperty("reason", out var reason), $"Refused: {reason}");
            Assert.NotEqual(true, result.IsError);
            Assert.Equal((id, state), (payload.GetProperty("authorizationId").GetString(), payload.GetProperty("state").GetString()));
        }

        // The same answer but for the id that was sent: nothing tells that the other client's one exists.
        Assert.Equal(
            Refused(await AskAsync("wa_unknown"), "AuthorizationNotFound").GetRawText().Replace("wa_unknown", "ID"),
            Refused(await AskAsync(foreign), "AuthorizationNotFound").GetRawText().Replace(foreign, "ID"));
        Assert.Equal(WorkAuthorizationState.Approved, (await f.Store.GetAsync(foreign))!.State);
        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "gm_authorization");
        Refused(await Call(client, "gm_authorization", new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "commit" } }), "NotElevatable");
        Refused(await Call(client, "gm_authorization", new { action = 1 }), "NotElevatable");
        Assert.Empty(await f.Store.ListPendingAsync());
    }

    /// <summary>What it asked for ended when it lost the right to ask, so no open one is found by the Feature.</summary>
    [Theory]
    [InlineData("get")]
    [InlineData("release")]
    public async Task A_client_that_may_no_longer_ask_has_no_open_authorization_in_a_Feature(string action)
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        var ended = await f.ApprovedAsync(grantId);
        Assert.True(await f.Server.Grants.SetCeilingAsync(grantId, null));

        var payload = Refused(await Call(client, "gm_authorization", new { action, workspaceId = f.WorkspaceId, contextId = f.FeatureId }), "AuthorizationNotFound");

        Assert.Equal("This client has no pending or approved authorization in this context.", payload.GetProperty("message").GetString());
        Assert.Equal(WorkAuthorizationState.Revoked, (await f.Store.GetAsync(ended))!.State);
    }

    [Fact]
    public async Task A_base_raised_over_the_ceiling_and_lowered_again_lets_the_client_ask_again()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        async Task<bool> ListedAsync() => (await client.ListToolsAsync()).Any(t => t.Name == "gm_authorization");

        Assert.True(await f.Server.Grants.SetCapabilitiesAsync(grantId, Local | Push));
        Assert.False(await ListedAsync());
        Assert.True(await f.Server.Grants.SetCapabilitiesAsync(grantId, Local));

        Assert.True(await ListedAsync());
        var result = await Call(client, "gm_authorization", new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "commit", "push" } });
        Assert.NotEqual(true, result.IsError);
        var payload = McpResultReader.Read(result).Payload;
        Assert.Equal("awaiting_approval", payload.GetProperty("state").GetString());
        Assert.Equal(payload.GetProperty("authorizationId").GetString(), Assert.Single(await f.Store.ListPendingAsync()).AuthorizationId);
    }

    /// <summary>The gate runs before the arguments are validated, so it meets anything a client can send.</summary>
    [Theory]
    [InlineData("""{"action":"get"}""", McpCapabilities.Read, true)]
    [InlineData("""{"action":"release"}""", McpCapabilities.Read, true)]
    [InlineData("""{"action":"request"}""", McpCapabilities.Read, false)]
    [InlineData("""{"action":"GET"}""", McpCapabilities.Read, false)]
    [InlineData("""{"action":"Release"}""", McpCapabilities.Read, false)]
    [InlineData("""{"action":null}""", McpCapabilities.Read, false)]
    [InlineData("""{"action":1}""", McpCapabilities.Read, false)]
    [InlineData("""{"action":["get"]}""", McpCapabilities.Read, false)]
    [InlineData("""{"authorizationId":"wa_1"}""", McpCapabilities.Read, false)]
    [InlineData("null", McpCapabilities.Read, false)]
    [InlineData("""{"action":"get"}""", McpCapabilities.None, false)]
    [InlineData("""{"action":"release"}""", McpCapabilities.LocalMutation, false)]
    public void Only_get_and_release_are_callable_by_a_client_that_may_not_ask(string arguments, McpCapabilities capabilities, bool callable)
    {
        var definition = new AuthorizationTool(null!, null!, null!).Definition;
        var caller = new McpCaller(1, "claude", capabilities);

        Assert.False(definition.IsAvailableTo(caller));
        Assert.Equal(callable, definition.IsCallableBy(caller, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)));
    }

    [Fact]
    public async Task An_opted_in_client_is_listed_the_tools_it_may_ask_for_and_the_authorization_tool_last()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        var (committer, _) = await f.ConnectAsync("codex", max: McpCapabilities.Commit);
        await using var ownedCommitter = committer;

        Assert.Equal(
            ["gm_workspace_status", "gm_workspace_refresh", "gm_workspace_prepare", "gm_changes_commit", "gm_publish", "gm_pull_request_create", "gm_ci", "gm_return_to_default", "gm_feature_create", "gm_feature_add_repositories", "gm_feature_repair", "gm_operation", "gm_authorization"],
            (await client.ListToolsAsync()).Select(t => t.Name));
        Assert.DoesNotContain(await committer.ListToolsAsync(), t => t.Name == "gm_pull_request_create");
    }

    [Fact]
    public async Task A_request_is_for_a_Feature_and_for_what_the_person_allows_and_only_one_is_open()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync(max: McpCapabilities.Commit);
        await using var owned = client;
        Task<CallToolResult> RequestAsync(int contextId, params string[] operations) =>
            Call(client, "gm_authorization", new { action = "request", workspaceId = f.WorkspaceId, contextId, operations });

        Refused(await RequestAsync(f.MainId, "commit"), "FeatureContextRequired");
        Refused(await RequestAsync(f.FeatureId, "push"), "NotElevatable");
        Refused(await RequestAsync(f.FeatureId), "InvalidArgument");
        Refused(await RequestAsync(f.FeatureId, "merge"), "InvalidArgument");
        Refused(await Call(client, "gm_authorization", new { action = "request", operations = new[] { "commit" } }), "ScopeRequired");
        Assert.Empty(await f.Store.ListPendingAsync());

        var first = McpResultReader.Read(await RequestAsync(f.FeatureId, "commit")).Payload;
        Assert.Equal((f.FeatureId, "login"), (first.GetProperty("context").GetProperty("contextId").GetInt32(), first.GetProperty("context").GetProperty("feature").GetString()));
        Assert.Equal(["commit"], Strings(first.GetProperty("operations")));
        // Told to ask the user, an agent stopped its whole run until the push was approved.
        Assert.Equal("wait", first.GetProperty("nextAction").GetString());
        Assert.Equal(f.Server.Clock.GetUtcNow() + TimeSpan.FromMinutes(30), first.GetProperty("expiresAt").GetDateTimeOffset());
        var id = first.GetProperty("authorizationId").GetString();
        Assert.Equal(id, McpResultReader.Read(await RequestAsync(f.FeatureId, "commit")).Payload.GetProperty("authorizationId").GetString());

        var grant = Assert.Single(await f.Server.Grants.ListActiveAsync());
        await f.Server.Grants.SetCeilingAsync(grant.GrantId, Push);
        Assert.Contains(id!, Refused(await RequestAsync(f.FeatureId, "commit", "push"), "AlreadyActive").GetProperty("message").GetString());
        Assert.Equal(id, Assert.Single(await f.Store.ListPendingAsync()).AuthorizationId);
    }

    [Fact]
    public async Task A_request_for_what_the_client_may_do_anyway_needs_nothing_from_the_user()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync(capabilities: Local | McpCapabilities.Commit);
        await using var owned = client;

        var payload = Refused(await Call(client, "gm_authorization",
            new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "commit" } }), "NotElevatable");

        Assert.Equal("none", payload.GetProperty("nextAction").GetString());
        Assert.Contains("may already do that", payload.GetProperty("message").GetString());
        Assert.Empty(await f.Store.ListPendingAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_waiting_get_answers_when_the_person_decides(bool approve)
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        await Call(client, "gm_authorization", new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "push" } });
        var id = Assert.Single(await f.Store.ListPendingAsync()).AuthorizationId;

        // The clock of the wait stands still: only the decision can end it.
        var waiting = Call(client, "gm_authorization", new { action = "get", authorizationId = id, waitMs = 45000 });
        var waiters = typeof(WorkAuthorizationStore).GetField(nameof(WorkAuthorizationStore.Changed), BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var attempt = 0; attempt < 600 && waiters.GetValue(f.Store) is null; attempt++)
            await Task.Delay(25);
        Assert.NotNull(waiters.GetValue(f.Store));
        Assert.False(waiting.IsCompleted);
        Assert.True(approve ? await f.Store.ApproveAsync(id, Hour) : await f.Store.DenyAsync(id));
        var answer = McpResultReader.Read(await waiting.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal((approve ? "approved" : "denied", approve ? "none" : "ask_user"),
            (answer.Payload.GetProperty("state").GetString(), answer.Payload.GetProperty("nextAction").GetString()));
        Assert.StartsWith($"authorizationId={id} state=", answer.Status);
    }

    [Fact]
    public async Task The_hours_of_a_request_are_the_suggestion_the_person_gets_and_more_than_8_is_invalid()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        Task<CallToolResult> RequestAsync(int hours) => Call(client, "gm_authorization",
            new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "commit" }, hours });

        await Assert.ThrowsAsync<McpProtocolException>(() => RequestAsync(100));
        Assert.Empty(await f.Store.ListPendingAsync());
        await RequestAsync(2);

        Assert.Equal(TimeSpan.FromHours(2), Assert.Single(await f.Store.ListPendingAsync()).SuggestedLifetime);
    }

    [Fact]
    public async Task The_status_says_what_can_be_asked_for_in_a_Feature_and_what_was()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        async Task<JsonElement> StatusAsync(int contextId) =>
            McpResultReader.Read(await Call(client, "gm_workspace_status", new { workspaceId = f.WorkspaceId, contextId })).Payload;

        var before = await StatusAsync(f.FeatureId);
        Assert.Equal(["read", "local_changes"], Strings(before.GetProperty("access")));
        Assert.Equal(["commit", "push"], Strings(before.GetProperty("elevatable")));
        Assert.False(before.TryGetProperty("authorization", out _));

        var requested = McpResultReader.Read(await Call(client, "gm_authorization",
            new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { "push" } })).Payload;
        Assert.Equal("awaiting_approval", (await StatusAsync(f.FeatureId)).GetProperty("authorization").GetProperty("state").GetString());
        var id = requested.GetProperty("authorizationId").GetString()!;
        await f.Store.ApproveAsync(id, Hour);

        var after = await StatusAsync(f.FeatureId);
        Assert.Equal(["read", "local_changes"], Strings(after.GetProperty("access")));
        var authorization = after.GetProperty("authorization");
        Assert.Equal((id, "approved"), (authorization.GetProperty("authorizationId").GetString(), authorization.GetProperty("state").GetString()));
        Assert.Equal(["commit", "push"], Strings(authorization.GetProperty("operations")));
        Assert.Equal(f.Server.Clock.GetUtcNow() + Hour, authorization.GetProperty("expiresAt").GetDateTimeOffset());

        // The main checkouts, and the view that has the whole access.
        var main = await StatusAsync(f.MainId);
        Assert.Empty(main.GetProperty("elevatable").EnumerateArray());
        Assert.False(main.TryGetProperty("authorization", out _));
        var access = McpResultReader.Read(await Call(client, "gm_workspace_status", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId, view = "contexts" })).Payload.GetProperty("access");
        Assert.Equal(["read", "local_changes"], Strings(access.GetProperty("granted")));
        Assert.Equal(["commit", "push"], Strings(access.GetProperty("elevatable")));
        Assert.Equal(id, access.GetProperty("authorization").GetProperty("authorizationId").GetString());
    }
}
