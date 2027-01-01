using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    private const string DiffReviewExpandedStorageKey = "graymoon.git-changes.diff-review-expanded";

    private ChangesFileViewer? _fileViewer;
    private GitDiffViewer? _diffViewerRef => _fileViewer?.DiffViewer;
    private GitDiffDocument? _selectedDiff;
    private bool _isDiffReading;

    /// <summary>The file, and the context it is in, whose diff was asked for last. Everything about "still to be read" follows from it.</summary>
    private (WorkspaceFeatureContextId? ContextId, string Key)? _diffAskedFor;
    private string? _diffError;

    /// <summary>When true, the file tree column is hidden so the diff/preview can use full width.</summary>
    private bool _diffReviewExpanded;
    private bool _diffReviewExpandedLoaded;

    /// <summary>
    /// True from the start of LoadAsync until a remembered file is selected (or restore gives up), when
    /// wider review is on. Covers Summary hydration's intermediate RefreshTreeAsync paints so the file
    /// tree never appears before the restored selection owns DiffReviewHidesFileTree.
    /// </summary>
    private bool _hideTreePendingRestore;

    /// <summary>
    /// Wider review hides the file tree while a file is selected, or while a remembered selection is
    /// being prepared during load. With no file and no pending restore, the empty "Select a file" pane
    /// has no control to bring the tree back (that button lives on the diff).
    /// </summary>
    private bool DiffReviewHidesFileTree =>
        _diffReviewExpanded
        && (_selectedRow is { Kind: GitChangesTreeRowKind.File } || _hideTreePendingRestore);

    private DotNetObjectReference<WorkspaceGitChanges>? _diffReviewEscDotNetRef;

    // Normal/NewFile/DeletedFile all have valid Original/Modified content (one side may simply be
    // empty) and render in Monaco. Binary/TooLarge/UnsupportedEncoding/Error never send content and
    // must show a placeholder instead of attempting to diff nothing.
    internal static bool RendersInMonaco(GitDiffContentState state) =>
        state is GitDiffContentState.Normal or GitDiffContentState.NewFile or GitDiffContentState.DeletedFile;

    private int _diffRequestVersion;

    /// <summary>
    /// The selected file has no diff yet and nobody asked for it: a file that was remembered, or one that is selected in the
    /// context the page changed to. It is read once Working Changes is shown (<see cref="CompletePendingPaintAsync"/>).
    /// </summary>
    private bool IsDiffOwed =>
        _selectedRow is { Kind: GitChangesTreeRowKind.File } row && _diffAskedFor != (_selectedContextId, row.Key);

    private bool IsDiffLoading => _isDiffReading || IsDiffOwed;

    /// <summary>From now on this file's diff is the one that counts; the answer to an earlier request is dropped.</summary>
    private int AskForDiff(GitChangesTreeRow row, bool isRead)
    {
        ForgetDiff();
        _diffAskedFor = (_selectedContextId, row.Key);
        _isDiffReading = isRead;
        return _diffRequestVersion;
    }

    private void ForgetDiff()
    {
        _diffRequestVersion++;
        _diffAskedFor = null;
        _isDiffReading = false;
        _selectedDiff = null;
        _diffError = null;
    }

    private async Task EnsureDiffReviewExpandedLoadedAsync()
    {
        if (_diffReviewExpandedLoaded || _disposed)
        {
            return;
        }

        _diffReviewExpandedLoaded = true;

        try
        {
            var raw = await Js.InvokeAsync<string?>("graymoonStorageGet", DiffReviewExpandedStorageKey);
            _diffReviewExpanded = string.Equals(raw, "1", StringComparison.Ordinal)
                || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to load diff review expand preference");
        }

        await SyncDiffReviewEscListenerAsync();
    }

    private Task ZoomMarkdownPreviewAsync(string action)
        => _markdownViewerRef?.ZoomAsync(action) ?? Task.CompletedTask;

    private async Task ToggleDiffReviewExpandedAsync()
        => await SetDiffReviewExpandedAsync(!_diffReviewExpanded);

    /// <summary>
    /// When wider review can no longer hide the tree (no selected file), persist collapsed so the next
    /// file selection does not hide the tree again. Matches Escape / the show-tree control.
    /// </summary>
    private Task CollapseDiffReviewWhenTreeForcedVisibleAsync()
    {
        if (_disposed || !_diffReviewExpanded)
            return Task.CompletedTask;

        if (_selectedRow is { Kind: GitChangesTreeRowKind.File } || _hideTreePendingRestore)
            return Task.CompletedTask;

        return SetDiffReviewExpandedAsync(false);
    }

    private async Task SetDiffReviewExpandedAsync(bool expanded)
    {
        if (_disposed)
        {
            return;
        }

        _diffReviewExpanded = expanded;

        try
        {
            await Js.InvokeVoidAsync(
                "graymoonStorageSet",
                DiffReviewExpandedStorageKey,
                _diffReviewExpanded ? "1" : "0");
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to persist diff review expand preference");
        }

        await SyncDiffReviewEscListenerAsync();
    }

    private async Task SyncDiffReviewEscListenerAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (IsWorkingShown && DiffReviewHidesFileTree)
            {
                _diffReviewEscDotNetRef ??= DotNetObjectReference.Create(this);
                await Js.InvokeVoidAsync("graymoonGitChangesBindDiffReviewEscape", _diffReviewEscDotNetRef);
            }
            else if (_mode.IsHistorical || IsMapExpanded)
            {
                _diffReviewEscDotNetRef ??= DotNetObjectReference.Create(this);
                await Js.InvokeVoidAsync("graymoonGitChangesBindReviewEscape", _diffReviewEscDotNetRef);
            }
            else
            {
                await Js.InvokeVoidAsync("graymoonGitChangesUnbindDiffReviewEscape");
            }
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to sync diff review Escape listener");
        }
    }

    /// <summary>Invoked from JS when Escape is pressed while the file tree is hidden.</summary>
    [JSInvokable]
    public Task CollapseDiffReviewFromEscapeAsync()
    {
        if (_disposed || !_diffReviewExpanded)
        {
            return Task.CompletedTask;
        }

        return InvokeAsync(async () =>
        {
            await SetDiffReviewExpandedAsync(false);
            StateHasChanged();
        });
    }

    /// <summary>
    /// Invoked from JS when Escape is pressed in the review of a commit, or while the map has the whole page, and nothing over it took the key. In the review
    /// the button is not there while the file tree is hidden: then the tree comes back first, as in the working changes. A map with a search shows all again
    /// first; its search box is in the header, which is hidden.
    /// </summary>
    [JSInvokable]
    public Task BackFromEscapeAsync() => InvokeAsync(async () =>
    {
        if (_disposed)
            return;
        if (IsMapExpanded)
        {
            if (SearchText.Length > 0)
                OnSearchTextChanged(string.Empty);
            else
                _isMapExpanded = false;
            StateHasChanged();
            return;
        }

        if (!_mode.IsHistorical || _historicalView?.ShowTree() == true)
            return;
        await BackToActivityAsync();
        if (!_disposed)
            StateHasChanged();
    });

    internal async Task UnbindDiffReviewEscListenerAsync()
    {
        try
        {
            await Js.InvokeVoidAsync("graymoonGitChangesUnbindDiffReviewEscape");
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception)
        {
        }

        _diffReviewEscDotNetRef?.Dispose();
        _diffReviewEscDotNetRef = null;
    }

    /// <param name="followedLink">The file was reached by a link of the markdown Preview (or its Back button): the way back is kept.</param>
    /// <param name="heading">Heading the markdown Preview scrolls to; only with <paramref name="followedLink"/>.</param>
    private async Task LoadDiffAsync(
        GitChangesTreeRow row, DiffLanding landing = DiffLanding.Default, bool followedLink = false, string? heading = null)
    {
        // A row of the context before: its diff stays owed until the tree shows the files of this one.
        if (!IsTreeOfShownContext)
        {
            return;
        }

        var contextId = _selectedContextId;
        // Without the Worker nothing is read: the pane shows DiffNeedsWorkerText and the diff loads when it is back.
        var canRead = WorkerBridge.IsWorkerConnected;
        var requestVersion = AskForDiff(row, canRead);

        // Any other way to a file (the tree, the change walk, the restored selection) starts a new history.
        ResetMarkdownLinkState(keepHistory: followedLink);
        _pendingMdHeading = heading;

        _markdownPreviewError = null;

        if (!canRead)
        {
            StateHasChanged();
            return;
        }

        // Load before the loading paint so a persisted wider-review preference does not flash the
        // file tree while the Worker fetches the diff (including on navigate-back restore).
        await EnsureDiffReviewExpandedLoadedAsync();
        StateHasChanged();

        try
        {
            if (_diffViewerRef != null)
            {
                await _diffViewerRef.ClearAsync();
            }

            await ClearMarkdownViewerAsync();
            await EnsureMdPreferenceLoadedAsync();
            // Preference load syncs Escape only the first time. A later file selection has to
            // re-bind it after an empty selection unbound it while the tree was forced visible.
            await SyncDiffReviewEscListenerAsync();

            await using var db = await DbContextFactory.CreateDbContextAsync();
            var link = await db.WorkspaceRepositories
                .Include(l => l.Workspace)
                .Include(l => l.Repository)
                .FirstOrDefaultAsync(l => l.WorkspaceRepositoryId == row.WorkspaceRepositoryId);

            if (requestVersion != _diffRequestVersion)
            {
                return;
            }

            if (link?.Workspace == null || link.Repository == null || contextId is null)
            {
                _diffError = "Repository not found.";
                return;
            }

            var refusal = await FeatureMembership.RefusalByLinkAsync(db, contextId.Value, link.WorkspaceRepositoryId, CancellationToken.None);
            if (requestVersion != _diffRequestVersion)
            {
                return;
            }

            if (refusal is not null)
            {
                _diffError = refusal.Message;
                return;
            }

            var workerArgs = await PathResolver.GetWorkerArgsAsync(contextId.Value);
            var root = workerArgs.WorkspaceRoot;
            var folderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            if (requestVersion != _diffRequestVersion)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                _diffError = "Workspace root path is not configured.";
                return;
            }

            var comparison = row.IsStagedSection ? GitDiffComparison.Staged : GitDiffComparison.Unstaged;
            GitChangesDiffResult result;
            using (TerminalSinkContext.Suppress())
            {
                // File content, not a command log - never let this leak into a background job's
                // LoadingOverlay terminal, even when LoadDiffAsync runs inside one (e.g. restoring a
                // remembered selection right after a Refresh job's reload).
                result = await WorkerClient.GetDiffAsync(
                    root, folderName, link.Repository.RepositoryName, workspaceRepositoryName, row.FilePath!, comparison, CancellationToken.None);
            }

            if (requestVersion != _diffRequestVersion)
            {
                // A newer file selection superseded this one while the fetch was in flight - discard
                // this stale response instead of clobbering the current selection's diff.
                return;
            }

            if (!result.Success || result.Diff == null)
            {
                _diffError = result.ErrorMessage ?? "Failed to load diff.";
                return;
            }

            _selectedDiff = result.Diff;
            CoerceMdPreviewModeForDocument();

            if (RendersInMonaco(_selectedDiff.State))
            {
                // Reveal the active surface before pushing content so layout/observers see non-zero size.
                _isDiffReading = false;
                StateHasChanged();

                if (_diffViewerRef != null)
                {
                    await _diffViewerRef.SetDiffAsync(_selectedDiff, landing == DiffLanding.Last);
                }

                if (IsMarkdownPath(row.FilePath!) && _mdSurface == MdSurface.Preview)
                {
                    await PushMarkdownPreviewAsync();

                    if (landing != DiffLanding.Default && requestVersion == _diffRequestVersion && CanNavigateDiffChanges)
                    {
                        await StepWithinFileAsync(landing == DiffLanding.First, wrap: false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to load diff for {Path}", row.FilePath);
            // Another file was chosen meanwhile: it says for itself how its own reading went.
            if (requestVersion != _diffRequestVersion)
                return;
            _diffError = "Failed to load diff.";
        }
        finally
        {
            if (requestVersion == _diffRequestVersion)
            {
                _isDiffReading = false;
                // No document comes any more, and nobody waits for one.
                if (_diffError is not null)
                    _isMarkdownPreviewLoading = false;
                StateHasChanged();
            }
        }
    }
}
