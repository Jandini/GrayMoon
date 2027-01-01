using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// An agent with "Work in Features" commits after each finished step, unattended: only in a Feature, in one call for every
/// repository, from what Git says now, and with an answer small enough to do it often.
/// </summary>
public sealed class McpUnattendedCommitTests
{
    private const McpCapabilities Push = McpCapabilities.Commit | McpCapabilities.RemotePush;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static int Tokens(string text) => (text.Length + 3) / 4;

    private sealed class Fixture : IAsyncDisposable
    {
        public required McpTestServer Server { get; init; }
        public required int WorkspaceId { get; init; }
        public required int MainId { get; init; }
        public required int FeatureId { get; init; }

        /// <summary>The repositories in order: alpha-repo0, alpha-repo1, ...</summary>
        public required int[] RepositoryIds { get; init; }

        public List<(int ContextId, int RepositoryId, string Message, bool StageAll)> Commits { get; } = [];

        public Func<int, CancellationToken, Task<GitChangesCommitResult>>? OnCommit { get; set; }

        public OperationResult PushResult { get; set; } = OperationResult.Ok();

        public Func<CancellationToken, Task<OperationResult>>? OnPush { get; set; }

        public async Task ApprovePushAsync(int grantId)
        {
            var open = await Authorizations.RequestAsync(grantId, WorkspaceId, new WorkspaceFeatureContextId(FeatureId), Push, null, null);
            Assert.True(await Authorizations.ApproveAsync(open.Authorization.AuthorizationId, TimeSpan.FromHours(1)));
        }

        public WorkAuthorizationStore Authorizations => Server.Services.GetRequiredService<WorkAuthorizationStore>();

        public async Task<(McpClient Client, int GrantId)> ConnectAsync()
        {
            var preset = McpCapabilityPresets.Recommended;
            var (grant, token) = await Server.Grants.CreateAsync("claude", preset.Capabilities, maxCapabilities: preset.MaxCapabilities);
            return (await Server.ConnectAsync(token), grant.GrantId);
        }

        public object Commit(int? contextId = null, bool? push = null, string? idempotencyKey = null, object[]? repositories = null) =>
            new { workspaceId = WorkspaceId, contextId = contextId ?? FeatureId, message = "Add the filter", push, idempotencyKey, repositories };

        /// <summary>What the next scan finds: the repositories with a changed file. GrayMoon has stored nothing of it before.</summary>
        public void Edited(params int[] indexes) => Server.Scanner.OnScan = async (contextId, _) =>
        {
            await using var db = await Server.CreateDbAsync();
            foreach (var index in indexes)
            {
                var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == RepositoryIds[index]);
                await db.WorkspaceGitContextRepositoryStatuses
                    .Where(s => s.WorkspaceFeatureContextId == contextId && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.ChangedCount, 1));
            }
        };

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private static async Task<Fixture> StartAsync(int repositories = 3)
    {
        Fixture? fixture = null;
        var (git, _) = McpFake<IWorkspaceGitChangesOperations>.Create(new()
        {
            ["GetAsync"] = _ => Task.FromResult<WorkspaceGitChangesView?>(null),
            ["CommitAsync"] = args =>
            {
                var repositoryId = (int)args[2]!;
                lock (fixture!.Commits)
                    fixture.Commits.Add((((WorkspaceFeatureContextId)args[1]!).Value, repositoryId, (string)args[3]!, (bool)args[4]!));
                return fixture.OnCommit is { } answer ? answer(repositoryId, (CancellationToken)args[5]!) : Task.FromResult(Committed(repositoryId));
            },
        });
        var (push, _) = McpFake<IWorkspacePushOperations>.Create(new() { ["PushAsync"] = args =>
            fixture!.OnPush is { } answer ? answer(args.OfType<CancellationToken>().Single()) : Task.FromResult(fixture.PushResult) });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton(git);
            s.AddSingleton(push);
        });
        server.Worker.IsWorkerConnected = true;
        var (workspaceId, mainId) = await server.AddWorkspaceAsync("alpha", repositories: repositories);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "login", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        foreach (var link in links)
        {
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorktreePath = $@"C:\wt\{link.WorkspaceRepositoryId}",
                BaseCommitSha = "base", ParentBranchName = "origin/main", CreatedAt = now, State = WorkspaceFeatureRepositoryState.Ready,
            });
            foreach (var contextId in new[] { mainId, context.WorkspaceFeatureContextId })
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "login", BranchHasUpstream = true,
                });
                db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
                });
            }
        }

        await db.SaveChangesAsync();
        return fixture = new Fixture
        {
            Server = server, WorkspaceId = workspaceId, MainId = mainId, FeatureId = context.WorkspaceFeatureContextId, RepositoryIds = [.. links.Select(l => l.RepositoryId)],
        };
    }

    private static GitChangesCommitResult Committed(int repositoryId) =>
        new() { Success = true, CommitSha = $"{repositoryId:x8}89abcdef0123456789abcdef01234567" };

    private static JsonElement Refused(CallToolResult result, string reason)
    {
        Assert.True(result.IsError);
        var payload = McpResultReader.Read(result).Payload;
        Assert.Equal(reason, payload.GetProperty("reason").GetString());
        return payload;
    }

    private static string?[] Missing(JsonElement refusal) =>
        [.. refusal.GetProperty("details").GetProperty("missing").EnumerateArray().Select(m => m.GetString())];

    // ---- where it may commit

    [Fact]
    public async Task It_commits_in_a_Feature_without_asking_and_uses_no_authorization()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0);
        var open = await f.Authorizations.RequestAsync(grantId, f.WorkspaceId, new WorkspaceFeatureContextId(f.FeatureId), Push, null, null);
        Assert.True(await f.Authorizations.ApproveAsync(open.Authorization.AuthorizationId, TimeSpan.FromHours(1)));

        Assert.StartsWith("Committed.", McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit())));

        Assert.Equal((f.FeatureId, f.RepositoryIds[0]), (Assert.Single(f.Commits).ContextId, f.Commits[0].RepositoryId));
        Assert.Null((await f.Authorizations.GetAsync(open.Authorization.AuthorizationId))!.LastUsedAt);
    }

    [Fact]
    public async Task It_never_commits_in_the_main_checkouts()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0);

        var refused = Refused(await Call(client, "gm_changes_commit", f.Commit(f.MainId)), "AuthorizationRequired");

        Assert.Equal(["commit"], Missing(refused));
        Assert.False(refused.GetProperty("details").GetProperty("elevatable").GetBoolean());
        Assert.Contains("only inside a Feature", refused.GetProperty("details").GetProperty("hint").GetString());
        Assert.Empty(f.Commits);
    }

    [Fact]
    public async Task A_push_in_a_Feature_asks_once_and_only_for_the_push()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0, 1);

        var refused = Refused(await Call(client, "gm_changes_commit", f.Commit(push: true)), "AuthorizationRequired");
        Assert.Equal(["push"], Missing(refused));
        Assert.True(refused.GetProperty("details").GetProperty("elevatable").GetBoolean());
        Assert.Equal("ask_user", refused.GetProperty("nextAction").GetString());
        Assert.Empty(f.Commits);

        object Ask(string operation) => new { action = "request", workspaceId = f.WorkspaceId, contextId = f.FeatureId, operations = new[] { operation } };
        Assert.Contains("may already do that", Refused(await Call(client, "gm_authorization", Ask("commit")), "NotElevatable").GetProperty("message").GetString());
        var asked = McpResultReader.Read(await Call(client, "gm_authorization", Ask("push"))).Payload.GetProperty("authorizationId").GetString()!;

        // A push tried while the request waits must not stop the agent's other work.
        refused = Refused(await Call(client, "gm_changes_commit", f.Commit(push: true)), "AuthorizationRequired");
        Assert.Equal("wait", refused.GetProperty("nextAction").GetString());
        Assert.Contains(asked, refused.GetProperty("details").GetProperty("hint").GetString());
        Assert.Empty(f.Commits);
        Assert.True(await f.Authorizations.ApproveAsync(asked, TimeSpan.FromHours(1)));

        var text = McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit(push: true)));

        Assert.Equal($"Committed and pushed. alpha-repo0 {f.RepositoryIds[0]:x8}89ab, alpha-repo1 {f.RepositoryIds[1]:x8}89ab.", text);
        Assert.NotNull((await f.Authorizations.GetAsync(asked))!.LastUsedAt);
    }

    [Fact]
    public async Task Its_access_says_that_it_commits_in_Features_and_what_it_has_to_ask_for()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;

        var text = McpResultReader.Text(await Call(client, "gm_workspace_status", new { workspaceId = f.WorkspaceId, contextId = f.FeatureId }));

        Assert.Contains("\"commit_in_features\"", text);
        Assert.Contains("\"elevatable\":[\"push\"]", text);
        Assert.DoesNotContain("\"commit\"", text);
    }

    // ---- what it commits

    /// <summary>Regression: the repositories came from the stored counts, so a file written a moment ago was not committed.</summary>
    [Fact]
    public async Task It_commits_what_was_edited_after_the_last_scan_in_every_repository_with_one_message()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0, 2);

        var text = McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit()));

        Assert.Equal($"Committed. alpha-repo0 {f.RepositoryIds[0]:x8}89ab, alpha-repo2 {f.RepositoryIds[2]:x8}89ab. Not pushed.", text);
        Assert.Equal(
            [(f.FeatureId, f.RepositoryIds[0], "Add the filter", true), (f.FeatureId, f.RepositoryIds[2], "Add the filter", true)],
            f.Commits.OrderBy(c => c.RepositoryId));
        Assert.Equal(1, f.Server.Scanner.Scans.Count(s => s.ContextId == f.FeatureId));
    }

    [Fact]
    public async Task A_repository_that_could_not_be_read_is_reported_and_the_others_are_committed()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0);
        f.Server.Scanner.Unreadable[f.RepositoryIds[1]] = "GitFailed";
        // A repository that is not on this computer has nothing to read and is no problem.
        f.Server.Scanner.Unreadable[f.RepositoryIds[2]] = "RepositoryNotFound";

        var receipt = McpResultReader.Read(await Call(client, "gm_changes_commit", f.Commit())).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Equal([("alpha-repo0", "Succeeded"), ("alpha-repo1", "Failed")],
            receipt.GetProperty("targets").EnumerateArray().Select(t => (t.GetProperty("target").GetString()!, t.GetProperty("status").GetString()!)));
        Assert.Equal(f.RepositoryIds[0], Assert.Single(f.Commits).RepositoryId);

        // Named, it is not guessed what a commit would take.
        f.Commits.Clear();
        Refused(await Call(client, "gm_changes_commit", f.Commit(repositories: [new { repositoryId = f.RepositoryIds[1] }])), "LocalGitNotRead");
        Assert.Empty(f.Commits);
    }

    [Fact]
    public async Task Without_a_reading_of_local_Git_it_commits_nothing_and_never_says_there_is_nothing_to_commit()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Server.Scanner.Outcome = GitChangesScanOutcome.Paused;
        Refused(await Call(client, "gm_changes_commit", f.Commit()), "LocalGitNotRead");

        f.Server.Scanner.Outcome = GitChangesScanOutcome.Scanned;
        f.Server.Scanner.Unreadable[f.RepositoryIds[1]] = "GitFailed";
        Assert.Contains("alpha-repo1", Refused(await Call(client, "gm_changes_commit", f.Commit()), "LocalGitNotRead").GetRawText());

        f.Server.Scanner.Unreadable.Clear();
        Assert.Contains("Nothing to commit", McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit())));
        Assert.Empty(f.Commits);
    }

    /// <summary>Regression: the repositories were chosen before the key was looked up, so a retry found nothing to commit.</summary>
    [Fact]
    public async Task A_retry_gets_the_first_result_although_nothing_is_left_to_commit()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0);
        var first = McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit(idempotencyKey: "step-1")));
        f.Server.Scanner.OnScan = null;
        await using (var db = await f.Server.CreateDbAsync())
            await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(r => r.ChangedCount, 0));

        var again = McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit(idempotencyKey: "step-1")));

        Assert.StartsWith(first, again);
        Assert.Contains("nothing new was done", again);
        Assert.Single(f.Commits);
    }

    // ---- how it commits

    [Fact]
    public async Task Repositories_commit_at_the_same_time_and_one_error_does_not_hide_the_others()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0, 1, 2);
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        f.OnCommit = async (repositoryId, ct) =>
        {
            if (Interlocked.Increment(ref started) == 3)
                all.SetResult();
            // Ends only when the three run together; one after another it would never.
            await all.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return repositoryId == f.RepositoryIds[1] ? throw new InvalidOperationException("The connection was lost.") : Committed(repositoryId);
        };

        var receipt = McpResultReader.Read(await Call(client, "gm_changes_commit", f.Commit())).Payload;

        Assert.Equal("Unknown", receipt.GetProperty("outcome").GetString());
        Assert.Equal("ask_user", receipt.GetProperty("nextAction").GetString());
        Assert.Equal(["Succeeded", "Unknown", "Succeeded"], receipt.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("status").GetString()));
        Assert.Contains("The connection was lost.", receipt.GetProperty("targets")[1].GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_push_that_fails_keeps_the_commits_and_gives_the_whole_receipt()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0, 1);
        var open = await f.Authorizations.RequestAsync(grantId, f.WorkspaceId, new WorkspaceFeatureContextId(f.FeatureId), Push, null, null);
        Assert.True(await f.Authorizations.ApproveAsync(open.Authorization.AuthorizationId, TimeSpan.FromHours(1)));
        f.PushResult = OperationResult.Fail("Push failed.", new Dictionary<int, string> { [f.RepositoryIds[1]] = "rejected (fetch first)" });

        var receipt = McpResultReader.Read(await Call(client, "gm_changes_commit", f.Commit(push: true))).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Equal("Committed 2 of 2 repositories. Pushed 1 of 2 committed.", receipt.GetProperty("summary").GetString());
        Assert.EndsWith("Pushed.", receipt.GetProperty("targets")[0].GetProperty("message").GetString());
        Assert.Contains("Not pushed: rejected (fetch first)", receipt.GetProperty("targets")[1].GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_push_that_fails_still_names_the_repositories_that_were_left_out()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0, 1, 2);
        await f.ApprovePushAsync(grantId);
        await using (var db = await f.Server.CreateDbAsync())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == f.RepositoryIds[2]);
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsReferenceSnapshot, true));
        }

        f.PushResult = OperationResult.Fail("Push failed.", new Dictionary<int, string> { [f.RepositoryIds[1]] = "rejected (fetch first)" });

        var receipt = McpResultReader.Read(await Call(client, "gm_changes_commit", f.Commit(push: true))).Payload;

        Assert.Equal(
            "Committed 2 of 2 repositories. Pushed 1 of 2 committed. Left out with changes (read only or on a tag): alpha-repo2.",
            receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task A_cancel_while_pushing_does_not_hide_a_commit_whose_result_is_unknown()
    {
        await using var f = await StartAsync();
        var (client, grantId) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited(0, 1);
        await f.ApprovePushAsync(grantId);
        f.OnCommit = (repositoryId, _) => repositoryId == f.RepositoryIds[1]
            ? throw new InvalidOperationException("The connection was lost.")
            : Task.FromResult(Committed(repositoryId));
        var pushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.OnPush = async ct =>
        {
            pushing.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return OperationResult.Ok();
        };

        var commit = Call(client, "gm_changes_commit", f.Commit(push: true));
        await pushing.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var running = Assert.Single(f.Server.Services.GetRequiredService<OperationCoordinator>().ListActive(f.WorkspaceId));
        await Call(client, "gm_operation", new { operationId = running.Id.Value, cancel = true });

        var receipt = McpResultReader.Read(await commit).Payload;

        Assert.Equal("Unknown", receipt.GetProperty("outcome").GetString());
        Assert.Equal("ask_user", receipt.GetProperty("nextAction").GetString());
    }

    [Fact]
    public async Task Prepare_in_the_main_checkouts_says_how_to_go_on_without_the_update()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        await using (var db = await f.Server.CreateDbAsync())
            await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, GrayMoon.Abstractions.Workspaces.WorkspaceType.DotNetDependency));

        var refused = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId = f.WorkspaceId, contextId = f.MainId, branchName = "feature/x" })).Payload;

        Assert.True(refused.TryGetProperty("reason", out var reason), refused.GetRawText());
        Assert.Equal("AuthorizationRequired", reason.GetString());
        Assert.Contains("updateDependencies: false", refused.GetProperty("details").GetProperty("hint").GetString());
    }

    // ---- what it costs

    /// <summary>
    /// A commit after every step is only worth it while it stays cheap. Before 2026-12-27 the answer took about 130 estimated
    /// tokens for one repository and 195 for three, and the tool 540. The limits keep it from growing back.
    /// </summary>
    [Theory]
    [InlineData(1, 30)]
    [InlineData(3, 45)]
    [InlineData(10, 110)]
    public async Task The_answer_to_a_commit_stays_within_its_token_budget(int repositories, int budget)
    {
        await using var f = await StartAsync(repositories);
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        f.Edited([.. Enumerable.Range(0, repositories)]);

        var text = McpResultReader.Text(await Call(client, "gm_changes_commit", f.Commit()));

        Assert.Equal(repositories, f.Commits.Count);
        Assert.True(Tokens(text) <= budget, $"{Tokens(text)} est. tokens: {text}");
    }

    [Fact]
    public async Task The_tool_itself_stays_within_its_token_budget_and_still_takes_the_earlier_arguments()
    {
        await using var f = await StartAsync();
        var (client, _) = await f.ConnectAsync();
        await using var owned = client;
        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "gm_changes_commit").ProtocolTool;
        var size = Tokens(JsonSerializer.Serialize(tool, McpJsonUtilities.DefaultOptions));
        Assert.True(size <= 420, $"{size} est. tokens");
        Assert.DoesNotContain("waitMs", tool.InputSchema.GetRawText());

        f.Edited(0, 1);
        var result = await Call(client, "gm_changes_commit", new
        {
            workspaceId = f.WorkspaceId, contextId = f.FeatureId, message = "Shared", waitMs = 15000,
            repositories = new object[] { new { repositoryId = f.RepositoryIds[0] }, new { repositoryId = f.RepositoryIds[1], message = "Own" } },
        });

        Assert.StartsWith("Committed.", McpResultReader.Text(result));
        Assert.Equal(["Shared", "Own"], f.Commits.OrderBy(c => c.RepositoryId).Select(c => c.Message));
    }
}
