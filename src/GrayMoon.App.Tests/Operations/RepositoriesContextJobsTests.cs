using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// Issues 3 and 16 (triage 2026-12-17): the Repositories page treated the Workspace as one unit. Its Fetch jobs took
/// the structural lock (the key was the bare path), so AI work in one context refused Fetch branches in another; its
/// busy flag counted a person's job in any context; and Commit with "Generate commit message" held the context lock for
/// the whole AI CLI run. Work is gated with TaskCompletionSource; nothing waits on real time.
/// </summary>
public sealed class RepositoriesContextJobsTests
{
    private const int WorkspaceId = 4;
    private static readonly WorkspaceFeatureContextId ContextA = new(11);
    private static readonly WorkspaceFeatureContextId ContextB = new(12);
    private static readonly WorkspaceFeatureContextId SpecialContext = new(10);
    private static readonly OperationDescriptor AgentPush = new("workspace.update-push", OperationRisk.Remote, Structural: false, "Updating and pushing...");
    private static readonly OperationActor Agent = OperationActor.McpGrant(1, "Example agent");

    private static TaskCompletionSource Latch() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static (WorkspaceOperationRunner Runner, OperationCoordinator Coordinator) Create()
    {
        var clock = new ManualClock();
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance, clock);
        return (runner, new OperationCoordinator(runner, clock, NullLogger<OperationCoordinator>.Instance));
    }

    private static BackgroundJobService Tab(OperationCoordinator coordinator, MessageCornerService? corner = null, ToastService? toasts = null) =>
        new(coordinator, toasts ?? new ToastService(), NullLogger<BackgroundJobService>.Instance, corner);

    private static string FeatureKey(WorkspaceFeatureContextId context) =>
        WorkspaceJobKeys.RepositoriesContextKey(WorkspaceId, context.Value, isFeatureContext: true);

    private static Uri FeatureUri(WorkspaceFeatureContextId context) => new($"http://127.0.0.1/workspaces/{WorkspaceId}?context={context.Value}");

    private static async Task<WorkspaceOperation> StartAgentAsync(OperationCoordinator coordinator, WorkspaceFeatureContextId context, TaskCompletionSource release)
    {
        var entered = Latch();
        Assert.True(coordinator.TryAdmit(
            new OperationRequest(AgentPush, OperationScope.Context(WorkspaceId, context), Agent),
            async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
                return OperationOutcomeReport.Succeeded();
            },
            out var operation,
            out _));
        await entered.Task;
        return operation!;
    }

    private static async Task<BackgroundJobHandle> StartPersonFetchAsync(BackgroundJobService tab, WorkspaceFeatureContextId context, TaskCompletionSource release, bool isFeature = true)
    {
        var entered = Latch();
        var handle = tab.StartWorkspaceJob(
            WorkspaceJobKeys.RepositoriesContextKey(WorkspaceId, context.Value, isFeature),
            "Fetching branches...",
            OperationDescriptors.RepositoriesFetchBranches,
            OperationScope.Context(WorkspaceId, context),
            async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
            });
        Assert.True(handle.WasStarted);
        await entered.Task;
        return handle;
    }

    [Fact]
    public void The_Repositories_key_of_a_Feature_is_the_one_the_overlay_builds_from_its_URL()
    {
        Assert.Equal(WorkspaceJobKeys.ContextPageKey(FeatureUri(ContextA)), FeatureKey(ContextA));
        Assert.Equal(
            WorkspaceJobKeys.ContextPageKey(new Uri($"http://127.0.0.1/workspaces/{WorkspaceId}")),
            WorkspaceJobKeys.RepositoriesContextKey(WorkspaceId, SpecialContext.Value, isFeatureContext: false));
        Assert.True(WorkspaceJobKeys.TryGetWorkspaceId(FeatureKey(ContextA), out var workspaceId));
        Assert.Equal(WorkspaceId, workspaceId);
        Assert.False(OperationDescriptors.RepositoriesFetch.Structural);
        Assert.False(OperationDescriptors.RepositoriesFetchBranches.Structural);
    }

    [Fact]
    public async Task An_AI_operation_in_context_A_does_not_stop_Fetch_branches_in_context_B()
    {
        var (runner, coordinator) = Create();
        var release = Latch();
        var agent = await StartAgentAsync(coordinator, ContextA, release);
        var corner = new MessageCornerService();
        using var tab = Tab(coordinator, corner);

        // What the page did before: the bare path, so the structural lock, refused by the agent's context lock.
        var structural = tab.StartJob(WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Fetching branches...", (_, _) => Task.CompletedTask);
        Assert.False(structural.WasStarted);
        corner.Remove(BackgroundJobService.AiConflictKey);

        var fetchRelease = Latch();
        var fetch = await StartPersonFetchAsync(tab, ContextB, fetchRelease);

        Assert.True(fetch.WasStarted);
        Assert.True(runner.IsContextBusy(ContextB));
        Assert.Empty(corner.Results);

        fetchRelease.SetResult();
        release.SetResult();
        await Task.WhenAll(runner.ListActive(WorkspaceId).Select(o => o.WhenCompleted).Append(agent.WhenCompleted));
    }

    [Fact]
    public async Task Fetch_in_the_context_of_an_AI_operation_is_refused_with_a_card_naming_the_operation_and_where_it_is()
    {
        var (runner, coordinator) = Create();
        var release = Latch();
        var agent = await StartAgentAsync(coordinator, ContextA, release);
        agent.ReportProgress("Waiting for CI on level 2");
        var corner = new MessageCornerService();
        var toasts = new ToastService();
        using var tab = Tab(coordinator, corner, toasts);
        var ran = false;

        var handle = tab.StartWorkspaceJob(FeatureKey(ContextA), "Fetching branches...", OperationDescriptors.RepositoriesFetchBranches,
            OperationScope.Context(WorkspaceId, ContextA), (_, _) => { ran = true; return Task.CompletedTask; });

        Assert.False(handle.WasStarted);
        Assert.False(ran);
        Assert.Single(runner.ListActive(WorkspaceId));
        Assert.Empty(toasts.Toasts);
        var card = Assert.Single(corner.Results);
        Assert.Equal(BackgroundJobService.AiConflictKey, card.Key);
        Assert.Contains("Example agent", card.Text);
        // The operation by its intent's label, and where it is now: the progress alone did not say what runs.
        // No quotation marks around either (2026-12-17): plain sentences.
        Assert.Equal("Example agent is running Updating and pushing. Now Waiting for CI on level 2. Wait for it to finish and try again, or abort it.", card.Text);
        Assert.DoesNotContain("\"", card.Text);

        release.SetResult();
        await agent.WhenCompleted;
    }

    [Fact]
    public async Task A_person_s_job_in_context_A_does_not_make_the_Repositories_page_busy_in_context_B()
    {
        var (runner, coordinator) = Create();
        using var tab = Tab(coordinator);
        var release = Latch();
        await StartPersonFetchAsync(tab, ContextA, release);

        // The page's old flag: any person's job in the Workspace.
        Assert.True(tab.IsRunning(WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId)));

        // The same tab switched to B (the job keeps context A), and the special Workspace.
        Assert.False(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, ContextB, isFeatureContext: true));
        Assert.False(RepositoriesPageJobs.IsContextSelectorLocked(tab, FeatureUri(ContextB)));
        Assert.False(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, SpecialContext, isFeatureContext: false));
        Assert.False(RepositoriesPageJobs.IsContextSelectorLocked(tab, new Uri($"http://127.0.0.1/workspaces/{WorkspaceId}")));

        // Context A itself is busy and its overlay locks the selector, in this tab and in another one on A.
        Assert.True(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, ContextA, isFeatureContext: true));
        Assert.True(RepositoriesPageJobs.IsContextSelectorLocked(tab, FeatureUri(ContextA)));
        using var otherTabOnA = Tab(coordinator);
        Assert.Equal(BackgroundJobState.Running, otherTabOnA.FindOverlayJob(FeatureUri(ContextA))!.State);
        Assert.True(RepositoriesPageJobs.IsBusy(otherTabOnA, WorkspaceId, ContextA, isFeatureContext: true));

        release.SetResult();
        await Task.WhenAll(runner.ListActive(WorkspaceId).Select(o => o.WhenCompleted));
    }

    [Fact]
    public async Task A_structural_job_still_makes_every_context_busy_and_locks_the_selector()
    {
        var (runner, coordinator) = Create();
        using var tab = Tab(coordinator);
        var entered = Latch();
        var release = Latch();
        var sync = tab.StartJob(WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Synchronizing...", async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        });
        Assert.True(sync.WasStarted);
        await entered.Task;

        Assert.True(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, ContextB, isFeatureContext: true));
        Assert.True(RepositoriesPageJobs.IsContextSelectorLocked(tab, FeatureUri(ContextB)));
        Assert.True(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, SpecialContext, isFeatureContext: false));

        release.SetResult();
        await Task.WhenAll(runner.ListActive(WorkspaceId).Select(o => o.WhenCompleted));
    }

    [Fact]
    public async Task The_Repositories_dot_shows_a_Feature_s_per_context_Fetch()
    {
        var (runner, coordinator) = Create();
        using var tab = Tab(coordinator);
        var release = Latch();
        await StartPersonFetchAsync(tab, ContextA, release);

        Assert.Equal("Fetching branches...", RepositoriesNotificationDot.DetermineTitle(runner.ListActive(WorkspaceId), WorkspaceId));
        Assert.Null(RepositoriesNotificationDot.DetermineTitle(runner.ListActive(WorkspaceId), WorkspaceId + 1));

        release.SetResult();
        await Task.WhenAll(runner.ListActive(WorkspaceId).Select(o => o.WhenCompleted));
        Assert.Null(RepositoriesNotificationDot.DetermineTitle(runner.ListActive(WorkspaceId), WorkspaceId));
    }

    [Fact]
    public async Task While_the_commit_message_is_written_no_lock_is_held_and_the_commit_starts_with_it_afterwards()
    {
        var (runner, coordinator) = Create();
        using var tab = Tab(coordinator);
        var memory = new WorkspaceGitChangesCommitMessageMemory();
        var runs = new WorkspaceGitChangesCommitGeneration(memory, NullLogger<WorkspaceGitChangesCommitGeneration>.Instance);
        var key = new WorkspaceGitChangesCommitGeneration.Key(WorkspaceId, ContextA.Value);
        var writing = Latch();
        var written = Latch();
        var commitStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitRelease = Latch();

        var started = WorkspaceCommitMessageFirst.TryStart(
            runs,
            key,
            async ct =>
            {
                writing.SetResult();
                await written.Task.WaitAsync(ct);
                return WorkspaceGitChangesCommitGeneration.Outcome.Succeeded("Add the fetch lock", "Example provider", textAtClick: "");
            },
            message =>
            {
                tab.StartWorkspaceJob(
                    WorkspaceJobKeys.ContextGitChangesPageKey(WorkspaceId, ContextA.Value),
                    "Committing...",
                    OperationDescriptors.ChangesCommit,
                    OperationScope.Context(WorkspaceId, ContextA),
                    async (_, _) =>
                    {
                        commitStarted.SetResult(message);
                        await commitRelease.Task;
                    });
                return Task.CompletedTask;
            },
            NullLogger.Instance);
        Assert.True(started);
        await writing.Task;

        // The AI CLI runs: no lock anywhere in the Workspace, so the Repositories page and every context stay free.
        Assert.True(runs.IsRunning(key));
        Assert.Empty(runner.ListActive(WorkspaceId));
        Assert.False(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, ContextA, isFeatureContext: true));
        Assert.False(commitStarted.Task.IsCompleted);

        written.SetResult();
        Assert.Equal("Add the fetch lock", await commitStarted.Task);
        var commit = Assert.Single(runner.ListActive(WorkspaceId));
        Assert.Equal(ContextA, commit.ContextId);
        // The commit owns the message: no suggestion and no error are left on the run.
        Assert.Null(runs.OfferFor(key));
        Assert.Null(runs.Error(key));

        commitRelease.SetResult();
        await commit.WhenCompleted;
    }

    [Fact]
    public async Task The_overlay_with_its_terminal_shows_while_the_commit_message_is_written_and_the_commit_takes_over_its_key()
    {
        var (runner, coordinator) = Create();
        using var tab = Tab(coordinator);
        var runs = new WorkspaceGitChangesCommitGeneration(new WorkspaceGitChangesCommitMessageMemory(), NullLogger<WorkspaceGitChangesCommitGeneration>.Instance);
        var key = new WorkspaceGitChangesCommitGeneration.Key(WorkspaceId, ContextA.Value);
        var page = new Uri($"http://127.0.0.1/workspaces/{WorkspaceId}/changes?context={ContextA.Value}");
        var jobKey = WorkspaceJobKeys.ContextPageKey(page);
        var writing = Latch();
        var written = Latch();
        var commitStart = new TaskCompletionSource<BackgroundJobHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitRelease = Latch();

        Assert.True(WorkspaceCommitMessageFirst.TryStart(
            runs,
            key,
            ct => WorkspaceCommitMessageFirst.WithOverlayAsync(tab, jobKey, "Writing the commit message...", "ai", async (progress, writeToken) =>
            {
                progress.Report(new OperationProgress("Collecting the changes..."));
                TerminalSinkContext.Current!.Append("worker", GrayMoon.Abstractions.Worker.WorkerCommandStreamKind.CommandLine, "$ example-cli");
                writing.SetResult();
                await written.Task.WaitAsync(writeToken);
                return WorkspaceGitChangesCommitGeneration.Outcome.Succeeded("Add the overlay", "Example provider", textAtClick: "");
            }, ct),
            _ =>
            {
                commitStart.SetResult(tab.StartWorkspaceJob(jobKey, "Committing...", OperationDescriptors.ChangesCommit,
                    OperationScope.Context(WorkspaceId, ContextA), (_, _) => commitRelease.Task));
                return Task.CompletedTask;
            },
            NullLogger.Instance));
        await writing.Task;

        var overlay = tab.FindOverlayJob(page);
        Assert.Equal(BackgroundJobState.Running, overlay!.State);
        Assert.Equal("Collecting the changes...", overlay.DisplayMessage);
        Assert.Equal(["Collecting the changes...", "$ example-cli"], overlay.Terminal.GetSnapshot().Select(line => line.Text));
        // Still no lock: the Repositories page and every context stay free.
        Assert.Empty(runner.ListActive(WorkspaceId));
        Assert.False(RepositoriesPageJobs.IsBusy(tab, WorkspaceId, ContextA, isFeatureContext: true));

        written.SetResult();
        var commit = await commitStart.Task;
        Assert.True(commit.WasStarted);
        Assert.Equal("Committing...", tab.FindOverlayJob(page)!.DisplayMessage);

        var operation = Assert.Single(runner.ListActive(WorkspaceId));
        commitRelease.SetResult();
        await operation.WhenCompleted;
    }

    [Fact]
    public async Task Abort_in_the_overlay_stops_the_message_write_and_commits_nothing_but_closing_the_tab_does_not_stop_it()
    {
        foreach (var abort in new[] { true, false })
        {
            var (_, coordinator) = Create();
            var tab = Tab(coordinator);
            var runs = new WorkspaceGitChangesCommitGeneration(new WorkspaceGitChangesCommitMessageMemory(), NullLogger<WorkspaceGitChangesCommitGeneration>.Instance);
            var key = new WorkspaceGitChangesCommitGeneration.Key(WorkspaceId, ContextA.Value);
            var jobKey = WorkspaceJobKeys.GitChangesPageKey(WorkspaceId);
            var writing = Latch();
            var written = Latch();
            var ended = Latch();
            var commits = 0;
            runs.Changed += changed =>
            {
                if (changed == key && !runs.IsRunning(key))
                    ended.TrySetResult();
            };

            Assert.True(WorkspaceCommitMessageFirst.TryStart(
                runs,
                key,
                ct => WorkspaceCommitMessageFirst.WithOverlayAsync(tab, jobKey, "Writing the commit message...", "ai", async (_, writeToken) =>
                {
                    writing.SetResult();
                    await written.Task.WaitAsync(writeToken);
                    return WorkspaceGitChangesCommitGeneration.Outcome.Succeeded("Add the overlay", "Example provider", textAtClick: "");
                }, ct),
                _ => { commits++; return Task.CompletedTask; },
                NullLogger.Instance));
            await writing.Task;

            if (abort)
            {
                tab.GetJob(jobKey)!.Abort();
            }
            else
            {
                tab.Dispose();
                written.SetResult();
            }

            await ended.Task;
            Assert.Equal(abort ? 0 : 1, commits);
            Assert.Null(runs.Error(key));
            tab.Dispose();
        }
    }

    [Fact]
    public async Task A_cancelled_or_failed_message_write_commits_nothing()
    {
        var memory = new WorkspaceGitChangesCommitMessageMemory();
        var runs = new WorkspaceGitChangesCommitGeneration(memory, NullLogger<WorkspaceGitChangesCommitGeneration>.Instance);
        var key = new WorkspaceGitChangesCommitGeneration.Key(WorkspaceId, ContextA.Value);
        var commits = 0;
        var ended = Latch();
        runs.Changed += changed =>
        {
            if (changed == key && !runs.IsRunning(key))
                ended.TrySetResult();
        };

        Assert.True(WorkspaceCommitMessageFirst.TryStart(
            runs,
            key,
            _ => Task.FromResult(WorkspaceGitChangesCommitGeneration.Outcome.Failed("The provider is not signed in.", "Example provider", textAtClick: "")),
            _ => { commits++; return Task.CompletedTask; },
            NullLogger.Instance));
        await ended.Task;

        Assert.Equal(0, commits);
        Assert.Equal("The provider is not signed in.", runs.Error(key));
    }
}
