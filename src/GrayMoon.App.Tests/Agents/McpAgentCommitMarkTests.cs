using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// <c>gm_changes_commit</c> remembers the commits it makes, so the Workspace action card does not ask the person to push
/// an agent's work, and still asks for every commit that is not known to be the agent's.
/// </summary>
public sealed class McpAgentCommitMarkTests
{
    private static string Sha(char c) => new(c, 40);
    private static readonly string Base = Sha('0');
    private static readonly string First = Sha('1');
    private static readonly string Second = Sha('2');
    private static readonly string Other = Sha('9');

    // ---- the mark

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Agent_commits_on_a_pushed_branch_are_counted_and_give_no_card(bool inMainCheckouts)
    {
        await using var f = await Fixture.StartAsync(inMainCheckouts);
        await f.StoreAsync(Base, 0);

        await f.CommitAsync(First, Base);
        Assert.Equal((First, 1), await f.MarkAsync());
        await f.HookAsync(First, 1);
        Assert.Null(await f.CardAsync());

        await f.CommitAsync(Second, First);
        Assert.Equal((Second, 2), await f.MarkAsync());
        await f.HookAsync(Second, 2);
        Assert.Null(await f.CardAsync());
    }

    [Fact]
    public async Task A_second_commit_before_the_hook_of_the_first_one_goes_on_with_the_count()
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(Base, 0);

        await f.CommitAsync(First, Base);
        await f.CommitAsync(Second, First);

        Assert.Equal((Second, 2), await f.MarkAsync());
        Assert.Equal(Base, (await f.RowAsync()).HeadCommit);
        await f.HookAsync(Second, 2);
        Assert.Null(await f.CardAsync());
    }

    /// <summary>The Git events that have arrived are applied first: here the push of the commit before.</summary>
    [Fact]
    public async Task After_a_push_the_next_commit_starts_the_count_again()
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(First, 3, marked: First, count: 3);
        f.Barrier.Apply = () => f.HookAsync(First, 0);

        await f.CommitAsync(Second, First);

        Assert.Equal(1, f.Barrier.Waits);
        Assert.Equal((Second, 1), await f.MarkAsync());
    }

    [Fact]
    public async Task A_branch_without_a_remote_branch_is_marked_by_its_count()
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(Base, 0, hasUpstream: false);

        await f.CommitAsync(First, Base);
        await f.HookAsync(First, 1);

        Assert.Equal((First, 1), await f.MarkAsync());
        Assert.Null(await f.CardAsync());
    }

    // ---- no mark

    public static TheoryData<string, string?, int?, string?, int?, string?> Unknown => new()
    {
        // what, stored last commit, stored count, marked commit, marked count, parent of the new commit
        { "the count is not known", Base, null, null, null, Base },
        { "another commit is below the agent commit", Other, 1, null, null, Other },
        { "the hook of the commit below was missed", Base, 0, null, null, Other },
        { "another commit lies on the marked one", First, 1, First, 1, Other },
        { "the parent is not known", Base, 0, First, 1, null },
    };

    [Theory]
    [MemberData(nameof(Unknown))]
    public async Task A_commit_on_something_that_may_be_the_persons_removes_the_mark_and_gives_the_card(
        string what, string? head, int? outgoing, string? marked, int? count, string? parent)
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(head, outgoing, marked, count);

        await f.CommitAsync(Second, parent);
        Assert.True((null, null) == await f.MarkAsync(), what);

        await f.HookAsync(Second, 2);
        Assert.NotNull(await f.CardAsync());
    }

    [Fact]
    public async Task A_failed_commit_and_one_without_an_id_leave_the_mark_as_it_was()
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(First, 1, marked: First, count: 1);

        f.Result = new GitChangesCommitResult { Success = false, ErrorMessage = "The hook refused." };
        await f.CallAsync();
        Assert.Equal((First, 1), await f.MarkAsync());

        f.Result = new GitChangesCommitResult { Success = true };
        await f.CallAsync();
        Assert.Equal((First, 1), await f.MarkAsync());
    }

    // ---- when it is written

    [Fact]
    public async Task The_mark_is_stored_before_the_push_and_before_the_operation_says_that_it_ended()
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(Base, 0);
        (string?, int?) atPush = default;
        f.OnPush = async () => atPush = await f.MarkAsync();
        var atEnd = new TaskCompletionSource<(string?, int?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Services.GetRequiredService<OperationCoordinator>().Changed += snapshot =>
        {
            if (!snapshot.State.IsFinished())
                return;
            using var db = f.Server.Services.GetRequiredService<IDbContextFactory<GrayMoon.App.Data.AppDbContext>>().CreateDbContext();
            var row = db.WorkspaceRepositoryContextStates.AsNoTracking().Single(s => s.WorkspaceFeatureContextId == f.ContextId);
            atEnd.TrySetResult((row.AgentHeadCommit, row.AgentOutgoingCommits));
        };

        await f.CommitAsync(First, Base, push: true);

        Assert.Equal((First, 1), atPush);
        Assert.Equal((First, 1), await atEnd.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    /// <summary>The commits exist, so the receipt reports them; the old mark is not for the new commit and the card comes.</summary>
    [Fact]
    public async Task A_mark_that_cannot_be_stored_is_a_warning_and_the_receipt_still_reports_the_commit()
    {
        await using var f = await Fixture.StartAsync();
        await f.StoreAsync(First, 1, marked: First, count: 1);
        await using (var db = await f.Server.CreateDbAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER NoMark BEFORE UPDATE OF AgentHeadCommit ON WorkspaceRepositoryContextStates BEGIN SELECT RAISE(ABORT, 'no mark today'); END;");
        }

        var text = await f.CommitAsync(Second, First);

        Assert.Equal($"Committed. alpha-repo0 {Second[..12]}. Not pushed.", text);
        Assert.Contains(f.Log.Entries, e => e.Level == LogLevel.Warning && e.Exception?.ToString().Contains("no mark today") == true);
        Assert.Equal((First, 1), await f.MarkAsync());
        await f.HookAsync(Second, 2);
        Assert.NotNull(await f.CardAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private McpClient _client = null!;

        public McpTestServer Server { get; private set; } = null!;
        public int WorkspaceId { get; private set; }

        /// <summary>The context the agent commits in; the other one has a row with other values.</summary>
        public int ContextId { get; private set; }
        private bool InMainCheckouts { get; set; }
        public FakeSyncBarrier Barrier { get; } = new();
        public RecordingLogger<ChangesCommitTool> Log { get; } = new();
        public GitChangesCommitResult Result { get; set; } = new();
        public Func<Task>? OnPush { get; set; }

        public static async Task<Fixture> StartAsync(bool inMainCheckouts = false)
        {
            var f = new Fixture { InMainCheckouts = inMainCheckouts };
            var (git, _) = McpFake<IWorkspaceGitChangesOperations>.Create(new() { ["CommitAsync"] = _ => Task.FromResult(f.Result) });
            var (push, _) = McpFake<IWorkspacePushOperations>.Create(new() { ["PushAsync"] = _ => f.PushAsync() });
            f.Server = await McpTestServer.StartAsync(s =>
            {
                s.AddSingleton(git);
                s.AddSingleton(push);
                s.AddSingleton<IWorkerSyncNotificationBarrier>(f.Barrier);
                s.AddSingleton<ILogger<ChangesCommitTool>>(f.Log);
            });
            f.Server.Worker.IsWorkerConnected = true;
            (f.WorkspaceId, var mainId) = await f.Server.AddWorkspaceAsync("alpha", repositories: 1);
            await using var db = await f.Server.CreateDbAsync();
            var link = await db.WorkspaceRepositories.SingleAsync();
            var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var context = new WorkspaceFeatureContext
            {
                WorkspaceId = f.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, CreatedAt = now,
                WorkspaceFeature = new WorkspaceFeature { WorkspaceId = f.WorkspaceId, Name = "login", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now },
            };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorktreePath = @"C:\wt\1",
                BaseCommitSha = "base", ParentBranchName = "origin/main", CreatedAt = now, State = WorkspaceFeatureRepositoryState.Ready,
            });
            foreach (var id in new[] { mainId, context.WorkspaceFeatureContextId })
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = id, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "login", BranchHasUpstream = true, HeadCommit = Sha('8'), OutgoingCommits = 8,
                });
                db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
                {
                    WorkspaceFeatureContextId = id, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now, ChangedCount = 1,
                });
            }

            link.OutgoingCommits = 8;
            await db.SaveChangesAsync();
            f.ContextId = inMainCheckouts ? mainId : context.WorkspaceFeatureContextId;
            f._client = await f.Server.ConnectAsync(await f.Server.GrantAsync(
                capabilities: McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Commit | McpCapabilities.RemotePush));
            return f;
        }

        private async Task<OperationResult> PushAsync()
        {
            if (OnPush is { } onPush)
                await onPush();
            return OperationResult.Ok();
        }

        /// <summary>What GrayMoon has stored; the count of the main checkouts is on the link.</summary>
        public async Task StoreAsync(string? head, int? outgoing, string? marked = null, int? count = null, bool hasUpstream = true)
        {
            await using var db = await Server.CreateDbAsync();
            var row = await db.WorkspaceRepositoryContextStates.Include(s => s.WorkspaceRepository).SingleAsync(s => s.WorkspaceFeatureContextId == ContextId);
            (row.HeadCommit, row.AgentHeadCommit, row.AgentOutgoingCommits, row.BranchHasUpstream) = (head, marked, count, hasUpstream);
            if (InMainCheckouts)
                row.WorkspaceRepository!.OutgoingCommits = outgoing;
            else
                row.OutgoingCommits = outgoing;
            await db.SaveChangesAsync();
        }

        /// <summary>The hook of a commit or a push: the last commit and the count, and nothing of the mark.</summary>
        public async Task HookAsync(string head, int outgoing)
        {
            var row = await RowAsync();
            await StoreAsync(head, outgoing, row.AgentHeadCommit, row.AgentOutgoingCommits, row.BranchHasUpstream == true);
        }

        public async Task<WorkspaceRepositoryContextState> RowAsync()
        {
            await using var db = await Server.CreateDbAsync();
            return await db.WorkspaceRepositoryContextStates.AsNoTracking().SingleAsync(s => s.WorkspaceFeatureContextId == ContextId);
        }

        public async Task<(string? Head, int? Count)> MarkAsync()
        {
            var row = await RowAsync();
            return (row.AgentHeadCommit, row.AgentOutgoingCommits);
        }

        public Task<string> CommitAsync(string sha, string? parent, bool push = false)
        {
            Result = new GitChangesCommitResult { Success = true, CommitSha = sha, ParentSha = parent };
            return CallAsync(push);
        }

        public async Task<string> CallAsync(bool push = false)
        {
            var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(new { workspaceId = WorkspaceId, contextId = ContextId, message = "Add the filter", push }));
            return McpResultReader.Text(await _client.CallToolAsync("gm_changes_commit", arguments));
        }

        public async Task<WorkspaceNotification?> CardAsync()
        {
            await using var scope = Server.Services.CreateAsyncScope();
            var links = await scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryLinkListQueryService>()
                .GetAllSnapshotsAsync(WorkspaceId, new WorkspaceFeatureContextId(ContextId), InMainCheckouts);
            return WorkspacePendingActionsService.ComputeNotification(WorkspaceId, "alpha", links);
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }
}
