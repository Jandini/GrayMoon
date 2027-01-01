using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Changes;

public sealed class WorkspaceGitChangesActivationTests
{
    [Fact]
    public async Task Activate_when_workspace_is_cold_starts_one_scan()
    {
        var (activation, tracker, scanner, jobs) = CreateActivation(workerConnected: true);

        using var lease = activation.Activate(8);

        Assert.True(tracker.IsActive(8));
        await WaitUntilAsync(() => scanner.Calls == 1);
        Assert.Equal(8, scanner.LastWorkspaceId);
        Assert.True(scanner.LastIncludeLineStats);

        jobs.Dispose();
    }

    [Fact]
    public async Task Cold_activation_audits_every_Feature_context_once_and_leaves_the_Workspace_context_to_the_warm_up()
    {
        var audit = new RecordingAuditScheduler();
        var (activation, _, scanner, jobs) = CreateActivation(
            workerConnected: true, audit, new FakeContextCatalog().With(8, 100).With(8, 101).With(8, 102));

        using var lease = activation.Activate(8);
        await WaitUntilAsync(() => scanner.Calls == 1);

        Assert.Equal([101, 102], audit.Requests.Select(r => r.ContextId).Order());
        Assert.All(audit.Requests, r => Assert.Equal(GitChangesAuditReason.Activation, r.Reason));

        // Another route transition while the workspace is already active adds neither a scan nor an audit.
        using var second = activation.Activate(8);
        await Task.Delay(50);
        Assert.Equal(1, scanner.Calls);
        Assert.Equal(2, audit.Requests.Count);

        jobs.Dispose();
    }

    [Fact]
    public void Activate_when_already_active_does_not_start_scan()
    {
        var (activation, tracker, scanner, jobs) = CreateActivation(workerConnected: true);
        using var existing = tracker.Subscribe(8);

        using var lease = activation.Activate(8);

        Assert.Equal(0, scanner.Calls);
        Assert.False(jobs.IsRunning(WorkspaceJobKeys.GitChangesScanKey(8)));

        jobs.Dispose();
    }

    [Fact]
    public void Activate_when_worker_is_offline_subscribes_but_does_not_scan()
    {
        var (activation, tracker, scanner, jobs) = CreateActivation(workerConnected: false);

        using var lease = activation.Activate(8);

        Assert.True(tracker.IsActive(8));
        Assert.Equal(0, scanner.Calls);
        Assert.False(jobs.IsRunning(WorkspaceJobKeys.GitChangesScanKey(8)));

        jobs.Dispose();
    }

    [Fact]
    public async Task Activate_when_scan_already_running_does_not_start_another()
    {
        var (activation, _, scanner, jobs) = CreateActivation(workerConnected: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        jobs.StartJob(WorkspaceJobKeys.GitChangesScanKey(8), "Refreshing...", async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;

        using var lease = activation.Activate(8);

        Assert.Equal(0, scanner.Calls);

        release.SetResult();
        jobs.Dispose();
    }

    [Fact]
    public async Task Activate_when_workspace_mutation_is_running_does_not_start_scan()
    {
        var (activation, tracker, scanner, jobs) = CreateActivation(workerConnected: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        jobs.StartJob(WorkspaceJobKeys.RepositoriesOverlayKey(8), "Pushing...", async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;

        using var lease = activation.Activate(8);

        Assert.True(tracker.IsActive(8));
        Assert.Equal(0, scanner.Calls);

        release.SetResult();
        jobs.Dispose();
    }

    private static (
        WorkspaceGitChangesActivation Activation,
        WorkspaceGitChangesActivityTracker Tracker,
        RecordingScanner Scanner,
        BackgroundJobService Jobs) CreateActivation(
        bool workerConnected, RecordingAuditScheduler? audit = null, IServiceScopeFactory? scopes = null)
    {
        var tracker = new WorkspaceGitChangesActivityTracker(
            Options.Create(new GitChangesOptions { WorkspaceActivityGraceMinutes = 8 }));
        var scanner = new RecordingScanner();
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var jobs = new BackgroundJobService(TestCoordinator.Over(runner), new NoopToastService(), NullLogger<BackgroundJobService>.Instance);
        var activation = new WorkspaceGitChangesActivation(
            tracker,
            scanner,
            new FakeWorkerBridge(workerConnected),
            jobs,
            audit ?? new RecordingAuditScheduler(),
            new NoopToastService(),
            scopes ?? new FakeFeatureContextScopeFactory(new WorkspaceFeatureContextId(1)),
            NullLogger<WorkspaceGitChangesActivation>.Instance);
        return (activation, tracker, scanner, jobs);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for Git Changes activation.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class RecordingScanner : IGitChangesWorkspaceScanner
    {
        public int Calls;
        public int? LastWorkspaceId;
        public bool LastIncludeLineStats;

        public Task<GitChangesScanOutcome> ScanWorkspaceAsync(
            int workspaceId,
            WorkspaceFeatureContextId contextId,
            CancellationToken cancellationToken,
            Action<GitChangesWorkspaceScanProgress>? onProgress = null,
            bool includeLineStats = false,
            int? repositoryId = null,
            bool persistImmediately = false)
        {
            LastWorkspaceId = workspaceId;
            LastIncludeLineStats = includeLineStats;
            Interlocked.Increment(ref Calls);
            return Task.FromResult(GitChangesScanOutcome.Scanned);
        }
    }

    private sealed class FakeWorkerBridge(bool connected) : IWorkerBridge
    {
        public bool IsWorkerConnected { get; } = connected;

        public Task<WorkerCommandResponse> SendCommandAsync(
            string command,
            object args,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoopToastService : IToastService
    {
#pragma warning disable CS0067
        public event Action? OnShow;
#pragma warning restore CS0067
        public string? Message => null;
        public bool IsVisible => false;
        public bool IsError => false;
        public bool IsWarning => false;
        public long ShownId => 0;
        public IReadOnlyList<ToastItem> Toasts => [];
        public void Dismiss(long id) { }
        public void Show(string message) { }
        public void ShowError(string message) { }
        public void ShowWarning(string message) { }
        public void Hide() { }
    }
}
