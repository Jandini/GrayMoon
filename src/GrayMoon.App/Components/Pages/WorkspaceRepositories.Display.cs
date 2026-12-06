using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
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
    /// does not have (with why one could not be added), then the read-only differences. Null until it ran or when
    /// there is nothing to name.
    /// </summary>
    private string? _manifestDriftDetailText;
    private bool _manifestDriftDetailsRequested;

    /// <summary>
    /// After a job that can change the definition or the Workspace's repositories (Sync, Pull): the banner compares
    /// again on the next render. Call on the dispatcher.
    /// </summary>
    private void InvalidateManifestDriftDetails() => _manifestDriftDetailsRequested = false;

    /// <summary>The banner's detail text: incoming repositories first, read-only differences after. Null when both are empty.</summary>
    internal static string? JoinManifestDriftDetails(string? incomingText, string? referenceText)
    {
        var parts = new[] { incomingText, referenceText }.Where(part => !string.IsNullOrWhiteSpace(part)).ToList();
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    /// <summary>
    /// The database stores only that the definition differs, not how. While the banner is shown the page compares once
    /// more to name the read-only differences. A failure (no Worker, unreadable file) leaves the plain banner.
    /// </summary>
    private async Task LoadManifestDriftDetailsOnceAsync()
    {
        if (!ShowManifestDriftBanner)
        {
            _manifestDriftDetailsRequested = false;
            _manifestDriftDetailText = null;
            return;
        }

        if (_manifestDriftDetailsRequested || _isResolvingManifestDrift)
            return;

        _manifestDriftDetailsRequested = true;
        try
        {
            var drift = await ManifestService.DetectDriftAsync(WorkspaceId);
            _manifestDriftDetailText = JoinManifestDriftDetails(
                await IncomingRepositories.DescribeAsync(WorkspaceId, drift),
                drift.DescribeReferenceDifferences());
            if (!drift.HasDrift)
                await ReloadWorkspaceHeaderRowAsync();
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "Reading the Workspace definition differences failed for workspace {WorkspaceId}", WorkspaceId);
        }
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

    /// <summary>Drift banner "Write Workspace definition to disk": rewrites .gitignore and the manifest (D5, D12), then re-checks drift (D8).</summary>
    private async Task WriteWorkspaceDefinitionToDiskAsync()
    {
        if (_isResolvingManifestDrift)
            return;

        _isResolvingManifestDrift = true;
        StateHasChanged();
        try
        {
            var error = await ManifestService.SyncDefinitionToDiskAsync(WorkspaceId);
            if (error is not null)
            {
                ToastService.ShowError(error);
                return;
            }

            await ManifestService.DetectDriftAsync(WorkspaceId);
            await ReloadWorkspaceHeaderRowAsync();
            ToastService.Show("Workspace definition written to disk.");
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

    /// <summary>Drift banner "Dismiss": clears <c>Workspaces.ManifestDriftDetectedAt</c> until the next detection.</summary>
    private async Task DismissManifestDriftAsync()
    {
        if (_isResolvingManifestDrift)
            return;

        _isResolvingManifestDrift = true;
        StateHasChanged();
        try
        {
            await using var db = await DbContextFactory.CreateDbContextAsync();
            await db.Workspaces
                .Where(w => w.WorkspaceId == WorkspaceId)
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

    private bool HasAnyCalloutErrors =>
        repositoryErrors.Count > 0 || repositorySso.Count > 0 || levelErrors.Count > 0 || !string.IsNullOrWhiteSpace(errorMessage);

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

        var workspaceId = WorkspaceId;
        Corner.Post(new CornerResult(
            key,
            MessageSeverity.Error,
            outcome.Title,
            Text: null,
            outcome.DescribeLines(repositoryId => TryGetLink(repositoryId)?.Repository?.RepositoryName).Select(CornerLine.Parse).ToList(),
            outcome.StartedUtc,
            OnClose: () => DismissOperationOutcome(workspaceId, contextId)));
    }

    /// <summary>Shows the stored failure in the row and level callouts, as if the page had been present when it happened.</summary>
    private void ApplyStoredOperationOutcome()
    {
        if (StoredOperationOutcome is not { } outcome)
            return;

        foreach (var (repositoryId, message) in outcome.RepositoryErrors)
            SetRepositoryError(repositoryId, message);
        foreach (var (level, message) in outcome.LevelErrors)
            SetLevelError(level, message);
    }

    /// <summary>The user closed the result card. It may be closed from another page, after this one was disposed.</summary>
    private void DismissOperationOutcome(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        OperationOutcomes.Clear(workspaceId, contextId);
        _ = InvokeAsync(() =>
        {
            if (!_disposed && WorkspaceId == workspaceId && _selectedContextId == contextId)
                ClearRepositoryErrors();
        });
    }

    private void ClearRepositoryErrors()
    {
        if (!HasAnyCalloutErrors)
            return;

        repositoryErrors.Clear();
        repositorySso.Clear();
        levelErrors.Clear();
        errorMessage = null;
        StateHasChanged();
    }

    private void ClearRepositoryError(int repositoryId)
    {
        repositoryErrors.Remove(repositoryId);
        repositorySso.Remove(repositoryId);
    }

    private void ApplyRepositorySyncResult(int repositoryId, RepoGitVersionInfo info) =>
        RepositorySyncAlert.Apply(repositoryErrors, repositorySso, repositoryId, info);

    private RepositorySsoPresentation? GetRepositorySso(int repositoryId) =>
        repositorySso.TryGetValue(repositoryId, out var presentation) ? presentation : null;

    private void ClearRepositoryErrorsFor(IEnumerable<int> repositoryIds)
    {
        foreach (var repositoryId in repositoryIds)
        {
            repositoryErrors.Remove(repositoryId);
            repositorySso.Remove(repositoryId);
        }
    }

    private void SetRepositoryError(int repositoryId, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        repositoryErrors.TryGetValue(repositoryId, out var existing);
        var next = AppendErrorText(existing, message);
        if (next is null || string.Equals(existing, next, StringComparison.Ordinal))
            return;
        repositoryErrors[repositoryId] = next;
    }

    private void SetLevelError(int level, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        // "Worker not connected" is not a level error: the Worker card in the corner says it.
        if (WorkerNotice.TakeOver(message, MessageSeverity.Error))
            return;
        levelErrors.TryGetValue(level, out var existing);
        var next = AppendErrorText(existing, message);
        if (next is null || string.Equals(existing, next, StringComparison.Ordinal))
            return;
        levelErrors[level] = next;
    }

    private void ApplyLevelErrors(IReadOnlyDictionary<int, string>? errors)
    {
        if (errors is not { Count: > 0 })
            return;
        foreach (var (level, err) in errors)
            SetLevelError(level, err);
    }

    private void SetPageError(string? message)
    {
        // "Worker not connected" is not a page error: the Worker card in the corner says it.
        if (WorkerNotice.TakeOver(message, MessageSeverity.Error))
            return;
        var next = AppendErrorText(errorMessage, message);
        if (next is null || string.Equals(errorMessage, next, StringComparison.Ordinal))
            return;
        errorMessage = next;
    }

    private void ApplyRepositoryErrors(IReadOnlyDictionary<int, string>? repoErrors)
    {
        if (repoErrors is not { Count: > 0 })
            return;
        foreach (var (id, err) in repoErrors)
            SetRepositoryError(id, err);
    }

    private static string? AppendErrorText(string? existing, string? incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming))
            return existing;
        var trimmed = incoming.Trim();
        if (string.IsNullOrWhiteSpace(existing))
            return trimmed;
        if (existing.Contains(trimmed, StringComparison.Ordinal))
            return existing;
        return existing + "\n" + trimmed;
    }

    private string? GetRepositoryError(int repositoryId) =>
        repositoryErrors.TryGetValue(repositoryId, out var msg) ? msg : null;

    private string? GetLevelError(int? levelKey)
    {
        var key = levelKey ?? 0;
        return levelErrors.TryGetValue(key, out var msg) ? msg : null;
    }

    /// <summary>
    /// Level errors (sync, push, update failures reported against a level or level 0) have no level header to
    /// render under in a flat grid, so they are shown as one page-level callout instead.
    /// </summary>
    private string? UngroupedLevelErrorMessage =>
        _presentation.GroupByDependencyLevel || levelErrors.Count == 0
            ? null
            : string.Join("\n", levelErrors.OrderBy(kv => kv.Key).Select(kv => kv.Value));

    private RepoSyncStatus GetRepoSyncStatus(int repositoryId) =>
        repoSyncStatus.TryGetValue(repositoryId, out var status) ? status : RepoSyncStatus.NeedsSync;
}
