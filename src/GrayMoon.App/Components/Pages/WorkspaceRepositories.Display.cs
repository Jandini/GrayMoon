using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.WorkspaceManifest;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    [Inject] private IDbContextFactory<AppDbContext> DbContextFactory { get; set; } = default!;

    private bool _isResolvingManifestDrift;

    private bool ShowManifestDriftBanner => !_isFeatureContext && workspace?.ManifestDriftDetectedAt != null;

    [Inject] private GrayMoon.App.Services.Policy.ArchivedRepositoryVerifier ArchivedVerifier { get; set; } = default!;

    private bool _archivedCheckRequested;

    /// <summary>
    /// Once per page: asks the provider whether the repositories marked archived still are. A repository that is not
    /// archived any more is unmarked and the page reloads through the Workspace broadcast. Costs one query when no
    /// repository is marked.
    /// </summary>
    private async Task VerifyArchivedOnceAsync()
    {
        if (_archivedCheckRequested || !hasLoadedOnce)
            return;

        _archivedCheckRequested = true;
        await ArchivedVerifier.VerifyAsync(WorkspaceId);
    }

    private const string ManifestDriftBannerBaseText = "Workspace definition on disk differs from this Workspace.";

    [Inject] private GrayMoon.Application.WorkspaceManifest.IWorkspaceIncomingRepositories IncomingRepositories { get; set; } = default!;

    /// <summary>
    /// What the last comparison made by this page can name: the repositories the definition lists and the Workspace
    /// does not have (with why one could not be added), the ones it does not have, then the read-only differences. Null
    /// until it ran or when there is nothing to name.
    /// </summary>
    private string? _manifestDriftDetailText;

    /// <summary>The differences that comparison found; null until it ran.</summary>
    private WorkspaceManifestDrift? _manifestDrift;

    /// <summary>
    /// The <c>ManifestDriftDetectedAt</c> the page compared for. Another value in the Workspace means that something else
    /// compared since (a save, a pull in a terminal), so the page has to compare again. Null when it has not asked.
    /// </summary>
    private DateTime? _manifestDriftAskedFor;

    /// <summary>Counts the comparisons of this page: an answer that a later one overtook is not shown.</summary>
    private int _manifestDriftComparison;

    /// <summary>The comparison of the load path while it runs: Dismiss and write-back end it, because its result would bring the banner back.</summary>
    private (Task Task, CancellationTokenSource Cancel)? _manifestDriftLoad;

    /// <summary>
    /// Write-back is offered when it changes something. A pending repository stays a difference afterwards, so with only
    /// those there is nothing to write; before the differences are known, nobody can tell.
    /// </summary>
    private bool ShowManifestWriteBack => _manifestDrift is { HasOnlyPendingDifferences: false };

    /// <summary>
    /// After a job that can change the definition or the Workspace's repositories (Sync, Pull): the banner compares
    /// again on the next render. Call on the dispatcher.
    /// </summary>
    private void InvalidateManifestDriftDetails() => _manifestDriftAskedFor = null;

    /// <summary>
    /// The database stores only that the definition differs, not how. While the banner is shown the page compares once
    /// more to name the differences. A failure (no Worker, unreadable file) leaves the plain banner, without write-back.
    /// </summary>
    private async Task LoadManifestDriftDetailsOnceAsync()
    {
        if (!ShowManifestDriftBanner)
        {
            _manifestDriftAskedFor = null;
            _manifestDrift = null;
            _manifestDriftDetailText = null;
            return;
        }

        if (_manifestDriftAskedFor == workspace!.ManifestDriftDetectedAt || _isResolvingManifestDrift)
            return;

        _manifestDriftAskedFor = workspace.ManifestDriftDetectedAt;
        var workspaceId = WorkspaceId;
        var comparison = ++_manifestDriftComparison;
        _manifestDriftLoad?.Cancel.Cancel();
        using var cancel = new CancellationTokenSource();
        try
        {
            var load = CompareManifestAsync(workspaceId, comparison, cancel.Token);
            _manifestDriftLoad = (load, cancel);
            await load;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "Reading the Workspace definition differences failed for workspace {WorkspaceId}", workspaceId);
            ForgetManifestDrift(workspaceId, comparison);
        }
        finally
        {
            if (_manifestDriftLoad?.Cancel == cancel)
                _manifestDriftLoad = null;
        }

        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Ends the comparison of the load path and waits until it is over: it stores what it finds in the database, so nothing
    /// may clear or replace that before. Call on the dispatcher.
    /// </summary>
    private async Task StopManifestDriftLoadAsync()
    {
        if (_manifestDriftLoad is not { } load)
            return;
        load.Cancel.Cancel();
        await load.Task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        // Not answered: a banner that stays, because clearing it failed, compares again.
        InvalidateManifestDriftDetails();
    }

    /// <summary>The page can show another Workspace, or have compared again, while a comparison is awaited.</summary>
    private bool IsLatestManifestComparison(int workspaceId, int comparison) =>
        !_disposed && WorkspaceId == workspaceId && _manifestDriftComparison == comparison;

    /// <summary>Compares and shows what differs. The caller handles a failure and renders. Call on the dispatcher.</summary>
    private async Task CompareManifestAsync(int workspaceId, int comparison, CancellationToken cancellationToken = default)
    {
        var drift = await ManifestService.DetectDriftAsync(workspaceId, cancellationToken);
        string?[] parts =
        [
            await IncomingRepositories.DescribeAsync(workspaceId, drift, cancellationToken),
            drift.DescribeUnlistedRepositories(),
            drift.DescribeReferenceDifferences(),
        ];
        if (!IsLatestManifestComparison(workspaceId, comparison) || workspace is null)
            return;

        _manifestDrift = drift;
        _manifestDriftDetailText = string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        // What the comparison stored: the banner goes when nothing differs, and the page does not take its own comparison for a new one.
        workspace.ManifestDriftDetectedAt = _manifestDriftAskedFor = drift.DetectedAt;
    }

    private async Task ReloadWorkspaceHeaderRowAsync()
    {
        var refreshed = await ScopedExecutor.ExecuteAsync<WorkspaceRepository, Workspace?>(
            repo => repo.GetHeaderAsync(WorkspaceId));
        if (refreshed != null)
        {
            workspace = refreshed;
        }
    }

    /// <summary>Drift banner "Write Workspace definition to disk": adds the repositories it does not list, keeps the ones only it lists, then re-checks drift (D8).</summary>
    private async Task WriteWorkspaceDefinitionToDiskAsync()
    {
        if (_isResolvingManifestDrift)
            return;

        _isResolvingManifestDrift = true;
        var workspaceId = WorkspaceId;
        StateHasChanged();
        try
        {
            await StopManifestDriftLoadAsync();
            var files = await ManifestService.WriteSharedFilesAsync(workspaceId, new WorkspaceDefinitionEdit { AddAllUnlisted = true });
            if (files.Describe() is { } error)
            {
                ToastService.ShowError(error);
                return;
            }

            ToastService.Show("Workspace definition written to disk.");
            await CompareAfterWriteAsync(workspaceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Writing the Workspace definition failed for workspace {WorkspaceId}", WorkspaceId);
            ToastService.ShowError($"Could not write the Workspace definition: {ex.Message}");
        }
        finally
        {
            _isResolvingManifestDrift = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    /// <summary>The definition is written: a failure here says only that nobody knows what still differs.</summary>
    private async Task CompareAfterWriteAsync(int workspaceId)
    {
        var comparison = ++_manifestDriftComparison;
        try
        {
            await CompareManifestAsync(workspaceId, comparison);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Comparing the written Workspace definition failed for workspace {WorkspaceId}", workspaceId);
            ToastService.ShowError($"Could not compare the written Workspace definition with this Workspace: {ex.Message}");
            ForgetManifestDrift(workspaceId, comparison);
        }
    }

    /// <summary>The differences are not known any more: the plain banner is left, unless a later comparison has answered.</summary>
    private void ForgetManifestDrift(int workspaceId, int comparison)
    {
        if (!IsLatestManifestComparison(workspaceId, comparison))
            return;
        _manifestDrift = null;
        _manifestDriftDetailText = null;
    }

    /// <summary>Drift banner "Dismiss": clears <c>Workspaces.ManifestDriftDetectedAt</c> until the next detection.</summary>
    private async Task DismissManifestDriftAsync()
    {
        if (_isResolvingManifestDrift)
            return;

        _isResolvingManifestDrift = true;
        var workspaceId = WorkspaceId;
        StateHasChanged();
        try
        {
            await StopManifestDriftLoadAsync();
            await using var db = await DbContextFactory.CreateDbContextAsync();
            await db.Workspaces
                .Where(w => w.WorkspaceId == workspaceId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.ManifestDriftDetectedAt, (DateTime?)null));
            await ReloadWorkspaceHeaderRowAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Dismissing the Workspace definition banner failed for workspace {WorkspaceId}", WorkspaceId);
            ToastService.ShowError($"Could not dismiss the banner: {ex.Message}");
        }
        finally
        {
            _isResolvingManifestDrift = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    /// <summary>The clicked-state key of a Version cell: the repository and the value the cell shows (the effective version when inherited).</summary>
    internal static string VersionClickKey(int repositoryId, string? displayedVersion) => $"{repositoryId}:{displayedVersion}";

    /// <summary>Copies the value the Version cell shows: the effective version when inherited, otherwise GitVersion.</summary>
    private async Task CopyVersionToClipboard(int repositoryId, string? version)
    {
        if (string.IsNullOrEmpty(version))
            return;

        try
        {
            await JSRuntime.InvokeVoidAsync("navigator.clipboard.writeText", version);
            ToastService.Show($"{version} copied to the clipboard");
            clickedVersions.Add(VersionClickKey(repositoryId, version));
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Clipboard copy failed for version {Version}", version);
            ToastService.Show("Could not copy to clipboard.");
        }
    }

    /// <summary>Called by WorkspaceRepositoriesRow with pre-built dependency text to copy to clipboard.</summary>
    private async Task CopyDependenciesToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            await JSRuntime.InvokeVoidAsync("navigator.clipboard.writeText", text);
            ToastService.Show("Dependency list copied to the clipboard");
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Clipboard copy failed for dependencies");
            ToastService.Show("Could not copy to clipboard.");
        }
    }

    private void OnVersionMouseLeave(int repositoryId, string? version)
    {
        if (clickedVersions.Remove(VersionClickKey(repositoryId, version)))
        {
            StateHasChanged();
        }
    }

    private ContextErrors ErrorsOf(WorkspaceFeatureContextId contextId)
    {
        if (!_errors.TryGetValue(contextId, out var errors))
            _errors[contextId] = errors = new ContextErrors();
        return errors;
    }

    /// <summary>The errors of the context the page shows; null until it has one.</summary>
    private ContextErrors? ShownErrors => _selectedContextId is { } contextId ? ErrorsOf(contextId) : null;

    private bool HasAnyCalloutErrors => _loadError is not null || ShownErrors is { Any: true };

    /// <summary>What stands above the grid.</summary>
    private string? PageErrorText => ContextErrors.Append(_loadError, ShownErrors?.General);

    /// <summary>The last Update / Push run's failure for this context, kept outside the page so it survives leaving the page or a reload.</summary>
    private WorkspaceOperationOutcome? StoredOperationOutcome =>
        _selectedContextId is { } contextId ? OperationOutcomes.Get(WorkspaceId, contextId) : null;

    internal static string OperationOutcomeCornerKey(int workspaceId, WorkspaceFeatureContextId contextId) => $"outcome:{workspaceId}:{contextId.Value}";

    /// <summary>
    /// Shows the stored failure of the selected context as a result in the bottom-right corner ("Push stopped" and
    /// a line per level or repository), and takes it away when the store no longer has one. Runs after every render;
    /// the corner ignores a result that did not change. Closing it clears the store and the row and level errors.
    /// </summary>
    private void PostStoredOperationOutcome()
    {
        if (_disposed || _selectedContextId is not { } contextId)
            return;

        var key = OperationOutcomeCornerKey(WorkspaceId, contextId);
        if (StoredOperationOutcome is not { } outcome)
        {
            Corner.Remove(key);
            return;
        }

        PostOutcome(contextId, outcome, repositoryId => TryGetLink(repositoryId)?.Repository?.RepositoryName);
    }

    private void PostOutcome(WorkspaceFeatureContextId contextId, WorkspaceOperationOutcome outcome, Func<int, string?> nameOf)
    {
        var workspaceId = WorkspaceId;
        Corner.Post(new CornerResult(
            OperationOutcomeCornerKey(workspaceId, contextId),
            MessageSeverity.Error,
            outcome.Title,
            Text: null,
            outcome.DescribeLines(nameOf).Select(CornerLine.Parse).ToList(),
            outcome.StartedUtc,
            OnClose: () => DismissOperationOutcome(workspaceId, contextId)));
    }

    /// <summary>Shows the stored failure in the row and level callouts, as if the page had been present when it happened.</summary>
    private void ApplyStoredOperationOutcome()
    {
        if (_selectedContextId is not { } contextId || OperationOutcomes.Get(WorkspaceId, contextId) is not { } outcome)
            return;

        ApplyRepositoryErrors(contextId, outcome.RepositoryErrors);
        ApplyLevelErrors(contextId, outcome.LevelErrors);
    }

    /// <summary>The user closed the result card. It may be closed from another page, after this one was disposed.</summary>
    private void DismissOperationOutcome(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        OperationOutcomes.Clear(workspaceId, contextId);
        _ = InvokeAsync(() =>
        {
            if (_disposed || WorkspaceId != workspaceId)
                return;
            ErrorsOf(contextId).Clear();
            StateHasChanged();
        });
    }

    private void ClearRepositoryErrors()
    {
        if (!HasAnyCalloutErrors)
            return;

        ShownErrors?.Clear();
        _loadError = null;
        StateHasChanged();
    }

    private void ClearRepositoryError(WorkspaceFeatureContextId contextId, int repositoryId) => ErrorsOf(contextId).ClearRepository(repositoryId);

    private void ClearRepositoryErrorsFor(WorkspaceFeatureContextId contextId, IEnumerable<int> repositoryIds)
    {
        foreach (var repositoryId in repositoryIds)
            ClearRepositoryError(contextId, repositoryId);
    }

    private void SetRepositoryError(WorkspaceFeatureContextId contextId, int repositoryId, string? message) =>
        ErrorsOf(contextId).AddRepository(repositoryId, message);

    private void ShowHookError(WorkspaceFeatureContextId contextId, int repositoryId, string? message) =>
        ErrorsOf(contextId).SetHook(repositoryId, message);

    private void ApplyRepositoryErrors(WorkspaceFeatureContextId contextId, IReadOnlyDictionary<int, string>? errors)
    {
        foreach (var (repositoryId, message) in errors ?? new Dictionary<int, string>())
            SetRepositoryError(contextId, repositoryId, message);
    }

    private void SetLevelError(WorkspaceFeatureContextId contextId, int level, string? message)
    {
        // "Worker not connected" is not a level error: the Worker card in the corner says it.
        if (!WorkerNotice.TakeOver(message, MessageSeverity.Error))
            ErrorsOf(contextId).AddLevel(level, message);
    }

    private void ApplyLevelErrors(WorkspaceFeatureContextId contextId, IReadOnlyDictionary<int, string>? errors)
    {
        foreach (var (level, message) in errors ?? new Dictionary<int, string>())
            SetLevelError(contextId, level, message);
    }

    private void SetPageError(WorkspaceFeatureContextId contextId, string? message)
    {
        // "Worker not connected" is not a page error: the Worker card in the corner says it.
        if (!WorkerNotice.TakeOver(message, MessageSeverity.Error))
            ErrorsOf(contextId).AddGeneral(message);
    }

    private string? GetRepositoryError(int repositoryId) => ShownErrors?.OfRepository(repositoryId);

    private RepositorySsoPresentation? GetRepositorySso(int repositoryId) => ShownErrors?.Sso.GetValueOrDefault(repositoryId);

    private string? GetLevelError(int? levelKey) => ShownErrors?.Levels.GetValueOrDefault(levelKey ?? 0);

    /// <summary>
    /// Level errors (sync, push, update failures reported against a level or level 0) have no level header to
    /// render under in a flat grid, so they are shown as one page-level callout instead.
    /// </summary>
    private string? UngroupedLevelErrorMessage =>
        _presentation.GroupByDependencyLevel || ShownErrors is not { Levels.Count: > 0 } errors
            ? null
            : string.Join("\n", errors.Levels.OrderBy(kv => kv.Key).Select(kv => kv.Value));

    private RepoSyncStatus GetRepoSyncStatus(int repositoryId) =>
        repoSyncStatus.TryGetValue(repositoryId, out var status) ? status : RepoSyncStatus.NeedsSync;
}
