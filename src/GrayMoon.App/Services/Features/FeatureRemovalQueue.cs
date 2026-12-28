using System.Collections.Concurrent;
using System.Threading.Channels;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Removes Features in the background once the user has confirmed the Remove Feature dialog. Up to
/// <see cref="IFeatureRemovalQueue.MaxConcurrentRemovals"/> run at the same time; the rest wait in order. The outcome
/// is raised through <see cref="Completed"/>; each open tab shows it (<c>MessageCorner.razor</c>), because this
/// singleton cannot hold the per-circuit <c>IToastService</c>.
/// </summary>
/// <remarks>
/// A removal reserves its context when it is queued (<see cref="IWorkspaceOperationLock.TryBeginClosing"/>) and gets a
/// place in the queue only when the work that ran there has ended, so a removal that waits takes none of the slots. The
/// reservation ends with the entry, however that ends: removed, failed, or dropped at shutdown.
/// </remarks>
public sealed class FeatureRemovalQueue(
    IServiceScopeFactory scopeFactory,
    IFeatureFolderCleanupService folderCleanup,
    IWorkspaceRemoteRefresh remoteRefresh,
    IWorkspaceOperationLock operationLock,
    ILogger<FeatureRemovalQueue> logger,
    TimeProvider? timeProvider = null,
    IHostApplicationLifetime? lifetime = null,
    FeatureVersionStage? versionStage = null)
    : BackgroundService, IFeatureRemovalQueue
{
    private static readonly TimeSpan ShutdownMarkTimeout = TimeSpan.FromSeconds(5);

    private readonly Channel<QueuedRemoval> _channel = Channel.CreateUnbounded<QueuedRemoval>();
    // Feature context id -> its Workspace id, for every removal that is queued or running.
    private readonly ConcurrentDictionary<int, int> _pending = new();
    // Feature context id -> its wait, for every removal that waits for work in its Feature.
    private readonly ConcurrentDictionary<int, (QueuedRemoval Removal, DateTimeOffset Since)> _waiting = new();
    // The waits themselves. One stays here after it left the list, until its removal is in the queue or released.
    private readonly ConcurrentDictionary<QueuedRemoval, Task> _waits = new(ReferenceEqualityComparer.Instance);
    private readonly CancellationTokenSource _stopping = lifetime is null
        ? new CancellationTokenSource()
        : CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);

    public event Action<FeatureRemovalCompleted>? Completed;

    public event Action? Waiting;

    public IReadOnlyList<FeatureRemovalWaiting> ListWaiting() =>
    [
        // What it waits for is read now. Nothing left means it is about to take its place in the queue.
        .. _waiting.Values
            .Select(w => (w.Removal, w.Since, WaitsFor: w.Removal.Closing.WaitsFor))
            .Where(w => w.WaitsFor.Count > 0)
            .Select(w => new FeatureRemovalWaiting(w.Removal.WorkspaceId, w.Removal.FeatureContextId, w.Removal.FeatureName, string.Join(", ", w.WaitsFor), w.Since))
            .OrderBy(w => w.Since).ThenBy(w => w.FeatureContextId.Value),
    ];

    public bool IsPending(WorkspaceFeatureContextId featureContextId) => _pending.ContainsKey(featureContextId.Value);

    public async Task<bool> TryEnqueueAsync(
        WorkspaceFeatureContextId featureContextId,
        RemoveFeatureOptions options,
        CancellationToken cancellationToken = default)
    {
        WorkspaceFeatureContextInfo info;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
            info = await resolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        }

        if (info.IsSpecialWorkspace)
            throw new InvalidOperationException("Cannot remove the special Workspace context.");

        if (!_pending.TryAdd(featureContextId.Value, info.WorkspaceId))
            return false;

        if (!operationLock.TryBeginClosing(featureContextId, info.WorkspaceId, out var closing))
        {
            _pending.TryRemove(featureContextId.Value, out _);
            return false;
        }

        var queued = new QueuedRemoval(info.WorkspaceId, featureContextId, info.FeatureName ?? "", options, closing);
        if (!closing.WhenQuiet.IsCompleted)
        {
            Wait(queued);
            return true;
        }

        if (TryQueue(queued))
            return true;
        Release(queued);
        return false;
    }

    /// <summary>Gives the removal its place in the queue; false when the queue has stopped.</summary>
    private bool TryQueue(QueuedRemoval removal)
    {
        if (!_channel.Writer.TryWrite(removal))
            return false;

        logger.LogInformation(
            "Feature removal queued. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", removal.WorkspaceId, removal.FeatureName);
        return true;
    }

    /// <summary>Lets the removal wait, outside the queue, for the work its reservation captured. No deadline: the person ends that work or lets it finish.</summary>
    private void Wait(QueuedRemoval removal)
    {
        logger.LogInformation(
            "Feature removal waits for running work: {WaitsFor}. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
            string.Join(", ", removal.Closing.WaitsFor), removal.WorkspaceId, removal.FeatureName);

        // The entry is there before the wait can end and take it out.
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[removal.FeatureContextId.Value] = (removal, (timeProvider ?? TimeProvider.System).GetUtcNow());
        _waits[removal] = WaitThenQueueAsync(removal, begin.Task);
        removal.Closing.WaitsForChanged += RaiseWaiting;
        RaiseWaiting();
        begin.SetResult();
    }

    private async Task WaitThenQueueAsync(QueuedRemoval removal, Task begin)
    {
        await begin;
        try
        {
            try
            {
                await removal.Closing.WhenQuiet.WaitAsync(_stopping.Token);
            }
            catch (OperationCanceledException)
            {
                // The App stops; dropped below.
            }

            // Out of the list first: once the entry is queued it can run, end, and be confirmed and wait again.
            removal.Closing.WaitsForChanged -= RaiseWaiting;
            _waiting.TryRemove(removal.FeatureContextId.Value, out _);
            // Work can end because the App stops, before this queue hears of it: no removal begins then.
            if (IsStopping || !TryQueue(removal))
            {
                LogDropped(removal);
                Release(removal);
            }

            RaiseWaiting();
        }
        finally
        {
            _waits.TryRemove(removal, out _);
        }
    }

    private bool IsStopping => _stopping.IsCancellationRequested || lifetime?.ApplicationStopping.IsCancellationRequested == true;

    /// <summary>The entry ends: its Feature takes work again, and can be removed again.</summary>
    private void Release(QueuedRemoval removal)
    {
        removal.Closing.Dispose();
        _pending.TryRemove(removal.FeatureContextId.Value, out _);
    }

    private void LogDropped(QueuedRemoval dropped) => logger.LogWarning(
        "Queued Feature removal dropped at shutdown; the Feature is unchanged. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
        dropped.WorkspaceId, dropped.FeatureName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The queue lives in memory, so nothing can be mid-removal when the App starts: a Feature still marked
        // Removing was cut short by the previous shutdown or a crash. Release it now instead of waiting for the
        // next Worker connect to run the reconciler.
        await RecoverInterruptedRemovalsAsync(stoppingToken);

        var workers = Enumerable.Range(0, IFeatureRemovalQueue.MaxConcurrentRemovals)
            .Select(_ => Task.Run(() => RunWorkerAsync(stoppingToken), CancellationToken.None));
        await Task.WhenAll(workers);
    }

    /// <summary>
    /// The whole stop is here and not in <see cref="ExecuteAsync"/>: the base class starts that one on the thread pool, and it
    /// never runs when the stop comes first.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Before the workers are asked to end: a removal that refreshes the Workspace first listens to this one.
        _stopping.Cancel();
        await base.StopAsync(cancellationToken);
        try
        {
            await DropNotStartedAsync().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host waits no longer, as in the base class.
        }
    }

    /// <summary>
    /// Removals that wait or were queued but never started changed nothing; they are dropped with the process. Ends when all
    /// of them are released, which <see cref="_stopping"/> brings about: it is cancelled before.
    /// </summary>
    internal async Task DropNotStartedAsync()
    {
        _channel.Writer.TryComplete();
        while (!_waits.IsEmpty) // one can begin to wait while the others end
            await Task.WhenAll(_waits.Values);
        while (_channel.Reader.TryRead(out var dropped))
        {
            Release(dropped);
            LogDropped(dropped);
        }
    }

    public override void Dispose()
    {
        // Not disposed: the container disposes this instance once per registration, and a wait can still read the token.
        _stopping.Cancel();
        base.Dispose();
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var removal in _channel.Reader.ReadAllAsync(stoppingToken))
                await RunAsync(removal, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; RunAsync already moved a removal that was cut short out of the Removing state.
        }
    }

    /// <summary>
    /// Marks every Feature still in <c>Removing</c> as <c>NeedsRepair</c> ("Interrupted while removing"), so Remove can
    /// be run again. Called at startup, when no removal can be running. Returns the number of Features released.
    /// Never throws except for cancellation: a database problem here must not stop the queue from starting.
    /// </summary>
    internal async Task<int> RecoverInterruptedRemovalsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var removing = await db.WorkspaceFeatures
                .Where(f => f.LifecycleState == WorkspaceFeatureLifecycleState.Removing)
                .ToListAsync(cancellationToken);

            var released = 0;
            foreach (var feature in removing)
            {
                var contextIds = await db.WorkspaceFeatureContexts.AsNoTracking()
                    .Where(c => c.WorkspaceFeatureId == feature.WorkspaceFeatureId)
                    .Select(c => c.WorkspaceFeatureContextId)
                    .ToListAsync(cancellationToken);
                if (contextIds.Any(_pending.ContainsKey))
                    continue;

                MarkInterrupted(feature);
                released++;
                logger.LogWarning(
                    "Feature removal was interrupted by a restart; marked NeedsRepair. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                    feature.WorkspaceId, feature.Name);
            }

            if (released > 0)
                await db.SaveChangesAsync(cancellationToken);
            return released;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not release Features left in the Removing state.");
            return 0;
        }
    }

    /// <summary>
    /// Shutdown cut this removal short. Moves its Feature out of <c>Removing</c> right away, on a token of its own
    /// (the stopping token is already cancelled). Best effort: the startup pass covers a failure here.
    /// </summary>
    private async Task MarkInterruptedAtShutdownAsync(QueuedRemoval removal)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ShutdownMarkTimeout);
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync(timeout.Token);
            var feature = await db.WorkspaceFeatureContexts
                .Where(c => c.WorkspaceFeatureContextId == removal.FeatureContextId.Value)
                .Select(c => c.WorkspaceFeature)
                .FirstOrDefaultAsync(timeout.Token);
            if (feature is not { LifecycleState: WorkspaceFeatureLifecycleState.Removing })
                return;

            MarkInterrupted(feature);
            await db.SaveChangesAsync(timeout.Token);
            logger.LogWarning(
                "Feature removal interrupted by shutdown; marked NeedsRepair. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                removal.WorkspaceId, removal.FeatureName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Could not mark the interrupted Feature removal at shutdown. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                removal.WorkspaceId, removal.FeatureName);
        }
    }

    private void MarkInterrupted(WorkspaceFeature feature)
    {
        feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
        feature.LastError = WorkspaceFeatureReconciler.InterruptedRemoving;
        feature.UpdatedAt = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    }

    private async Task RunAsync(QueuedRemoval removal, CancellationToken stoppingToken)
    {
        OperationResult result;
        PullBehindResult? pull = null;
        var versionsStopped = false;
        try
        {
            // The host says it stops before it stops this queue. Until here nothing of the Feature was touched, so a
            // removal that gets this far then is dropped like one that waits. A checkout that was pulled stays pulled.
            if (removal.Options.PullWorkspace)
                pull = await PullWorkspaceFirstAsync(removal);
            else
                await RefreshWorkspaceFirstAsync(removal);
            versionsStopped = versionStage is not null && await versionStage.StopAsync(removal.FeatureContextId);
            if (IsStopping)
            {
                LogDropped(removal);
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var operations = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
            result = await operations.RemoveFeatureAsync(
                removal.FeatureContextId, removal.Options, cancellationToken: stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await MarkInterruptedAtShutdownAsync(removal);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex, "Feature removal failed. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", removal.WorkspaceId, removal.FeatureName);
            result = OperationResult.Fail(ex.Message);
        }
        finally
        {
            // Before the release: a removal confirmed right after it finds the calculation and stops it again.
            if (versionsStopped && !IsStopping)
                await StartVersionsAgainAsync(removal);
            Release(removal);
        }

        result = result with { WorkspacePull = pull };

        // A folder the Worker had to leave behind (something still has it open) is retried every 30 minutes until it is gone.
        if (result.Success && !string.IsNullOrEmpty(result.RemoveFeaturePendingDeletionFolder))
            folderCleanup.ArmRetry(removal.WorkspaceId);

        Announce(removal, result);
    }

    /// <summary>
    /// Runs the Workspace's remote refresh (<see cref="IWorkspaceRemoteRefresh"/>: a fetch of every repository, no
    /// Sync) to its end before anything of the Feature is removed. The user has just left the Feature for the
    /// Workspace and may create the next Feature right away, so the Workspace must show first that it is behind;
    /// and the refresh does not run beside the removal, because both start git processes for every repository.
    /// Removals of one Workspace that arrive together share one refresh. A refresh that fails is logged and the
    /// removal goes on: the user confirmed it, and a later fetch or Sync brings the counts up to date.
    /// </summary>
    private async Task RefreshWorkspaceFirstAsync(QueuedRemoval removal)
    {
        try
        {
            _stopping.Token.ThrowIfCancellationRequested();
            WorkspaceFeatureContextId specialId;
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
                specialId = await resolver.GetOrCreateSpecialWorkspaceContextIdAsync(removal.WorkspaceId, _stopping.Token);
            }

            await remoteRefresh.RunAsync(removal.WorkspaceId, specialId, _stopping.Token);
        }
        catch (OperationCanceledException) when (IsStopping)
        {
            // The caller drops the removal.
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Workspace remote refresh before the Feature removal failed; removing anyway. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                removal.WorkspaceId, removal.FeatureName);
        }
    }

    /// <summary>
    /// The person ticked "Pull changes into the Workspace": the fetch of <see cref="RefreshWorkspaceFirstAsync"/>, then a pull
    /// of every main checkout that is behind. What could not be pulled is in the result and does not stop the removal. Null
    /// when the App stops: the caller drops the removal.
    /// </summary>
    private async Task<PullBehindResult?> PullWorkspaceFirstAsync(QueuedRemoval removal)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IMainCheckoutsPull>().RunAsync(removal.WorkspaceId, progress: null, _stopping.Token);
        }
        catch (OperationCanceledException) when (IsStopping)
        {
            return null;
        }
    }

    /// <summary>
    /// The removal stopped the version calculation of a new Feature. When it did not finish, the Feature is still there
    /// and still has no versions. Never throws: the next recompute or operation start resolves them as well.
    /// </summary>
    private async Task StartVersionsAgainAsync(QueuedRemoval removal)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(_stopping.Token);
            if (!await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == removal.FeatureContextId.Value, _stopping.Token))
                return;

            logger.LogInformation(
                "The Feature was not removed, so its version calculation starts again. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                removal.WorkspaceId, removal.FeatureName);
            versionStage!.Start(removal.WorkspaceId, removal.FeatureContextId, removal.FeatureName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "The version calculation that a Feature removal stopped could not start again. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                removal.WorkspaceId, removal.FeatureName);
        }
    }

    private void RaiseWaiting() => Listeners.Tell(Waiting, listener => listener(), logger);

    private void Announce(QueuedRemoval removal, OperationResult result)
    {
        // Subscribers: the feature list drops the finished Feature, and every open tab shows the outcome toast.
        var completed = new FeatureRemovalCompleted(
            removal.WorkspaceId, removal.FeatureContextId, removal.FeatureName, result);
        Listeners.Tell(Completed, listener => listener(completed), logger);
    }

    /// <summary>The card of a removal that waits, in every open tab until the removal starts.</summary>
    internal static CornerResult BuildWaitingCard(FeatureRemovalWaiting waiting) => new(
        $"feature-removal-waiting:{waiting.FeatureContextId.Value}",
        MessageSeverity.Info,
        $"Removing {waiting.FeatureName} waits for this to finish: {waiting.WaitsFor}.",
        Text: null,
        Lines: [],
        waiting.Since.UtcDateTime);

    /// <summary>
    /// What stays in the message corner after a removal that kept the Feature folder, in place of its toast: it names a path
    /// the person has to act on. Null for every other removal.
    /// </summary>
    internal static CornerResult? BuildKeptFolderCard(string featureName, OperationResult result) =>
        result is { Success: true, RemoveFeatureKeptFolder: { } kept }
            ? BuildKeptCard(
                $"Feature {featureName} removed.", kept,
                [.. RemoveFeatureModal.BuildReportWarnings(result.RemoveFeatureReport).Concat(PullWarnings(result)).Select(CornerLine.Parse)])
            : null;

    /// <summary>One message for what a Feature that is gone left behind; the same folder never has two.</summary>
    internal static CornerResult BuildKeptCard(string title, KeptFeatureFolder? folder, IReadOnlyList<CornerLine> branches) => new(
        $"feature-kept:{folder?.Path ?? title}",
        MessageSeverity.Warning,
        title,
        folder?.Message,
        branches,
        DateTime.UtcNow);

    /// <summary>What the person has to know of the pull before the removal: each checkout that was not pulled, then what else it said.</summary>
    private static IEnumerable<string> PullWarnings(OperationResult result) =>
        result.WorkspacePull is { } pull ? pull.Problems.Concat(pull.Warnings) : [];

    /// <summary>
    /// The toast for a finished removal: plain success, success with things to know, or the failure. A pull of the main
    /// checkouts before it is said in each of them, and one that did not work makes a success a warning.
    /// </summary>
    internal static string BuildToast(string featureName, OperationResult result, out MessageSeverity severity)
    {
        severity = !result.Success ? MessageSeverity.Error : PullWarnings(result).Any() ? MessageSeverity.Warning : MessageSeverity.Info;
        var pulled = PullBehindReport.Toast(result.WorkspacePull);
        if (!result.Success)
            return $"{result.Error ?? "Remove Feature failed."} {pulled}".TrimEnd();

        var report = result.RemoveFeatureReport ?? [];
        var parts = new List<string>();
        var warnings = RemoveFeatureModal.BuildReportWarnings(report);
        if (warnings.Count > 0)
            parts.Add("Feature removed with warnings. " + string.Join(" ", warnings));
        if (!string.IsNullOrEmpty(result.RemoveFeaturePendingDeletionFolder))
            parts.Add((parts.Count == 0 ? "Feature removed. " : "") + RemoveFeatureModal.PendingDeletionText);

        if (parts.Count == 0)
            parts.Add("Feature removed.");
        if (pulled is not null)
            parts.Add(pulled);
        return string.Join(" ", parts);
    }

    private sealed record QueuedRemoval(
        int WorkspaceId,
        WorkspaceFeatureContextId FeatureContextId,
        string FeatureName,
        RemoveFeatureOptions Options,
        IContextClosing Closing);
}
