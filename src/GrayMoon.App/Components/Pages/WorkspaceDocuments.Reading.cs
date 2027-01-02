using System.Text.Json;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.Documents;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The reading view of Documents: one rendered document, the trail of documents read (Back and Forward), the
/// optional folder tree and outline. It only ever shows the rendered document; the source view stays on Changes, and
/// there is no stage, commit, discard or edit control here.
/// </summary>
public sealed partial class WorkspaceDocuments
{
    /// <summary>A document the reading view has shown, and the side its change was shown from.</summary>
    private sealed record DocumentLocation(string RelativePath, bool Staged)
    {
        public string Name => RelativePath[(RelativePath.LastIndexOf('/') + 1)..];
    }

    /// <summary>What was read for the document on screen. A mode switch renders it again without reading.</summary>
    private sealed record LoadedDocument(
        DocumentLocation Location,
        DocumentRepositoryRoot? Repository,
        string BoundaryPath,
        DocumentChange? Change,
        GitDiffDocument? Diff,
        string? Content,
        long? ModifiedUtcTicks = null)
    {
        public bool IsDeletion => Diff?.State == GitDiffContentState.DeletedFile;

        /// <summary>The same text on both sides, from the same place. Only the time may differ.</summary>
        public bool ShowsTheSameAs(LoadedDocument other) =>
            Location == other.Location
            && Equals(Repository, other.Repository)
            && Equals(Change, other.Change)
            && string.Equals(Content, other.Content, StringComparison.Ordinal)
            && Diff?.State == other.Diff?.State
            && string.Equals(Diff?.OriginalContent, other.Diff?.OriginalContent, StringComparison.Ordinal)
            && string.Equals(Diff?.ModifiedContent, other.Diff?.ModifiedContent, StringComparison.Ordinal);
    }

    private enum ShowOutcome
    {
        Shown,
        Missing,
        Failed,
        Superseded,
    }

    private const int MaxTrailLength = 100;

    private const string PreferenceKey = "graymoon.documents.view";

    private MarkdownDiffViewer? _viewer;

    private DocumentLocation? _current;
    private LoadedDocument? _loaded;
    private GitDiffDocument? _currentDiff;

    /// <summary>The documents read in this session (from the list, the tree, a link or previous / next): what Back and Forward move along.</summary>
    private readonly DocumentTrail<DocumentLocation> _trail = new(
        MaxTrailLength, (a, b) => string.Equals(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));

    private int _readVersion;
    private bool _isDocumentLoading;
    /// <summary>Says when the open document is read again after a change on disk.</summary>
    private DocumentReloadPacer _reloads = default!;
    /// <summary>How many times in a row the open document could not be read again.</summary>
    private int _failedReloads;
    /// <summary>Why the text on screen is no longer what is on disk; shown above it.</summary>
    private (string Title, string Text)? _documentNotice;
    private string? _lastReadPath;
    private int _walkIndex = -1;

    /// <summary>The mode the user chose, for every document.</summary>
    private MarkdownProsePreviewMode _mode = MarkdownProsePreviewMode.Changes;
    /// <summary>
    /// The mode the open document had on screen when it was reloaded in place. It wins over <see cref="_mode"/>, so
    /// a document that is edited while it is read does not switch to the Changes mode by itself.
    /// </summary>
    private MarkdownProsePreviewMode? _heldMode;
    private IReadOnlyList<DocumentHeading> _outline = [];
    private DocumentReadingStats? _stats;

    private bool _showOutline = true;
    private bool _showTree;
    private bool _treeStale = true;
    private int _treeBuildVersion;
    private DocumentTree _tree = DocumentTree.Empty;
    private List<DocumentTreeRow> _treeRows = [];
    /// <summary>The filter of the tree only; the list does not see it.</summary>
    private string _treeQuery = string.Empty;
    /// <summary>On: the tree shows the documents of the list (its query and toggle). Off: every document.</summary>
    private bool _treeFollowsList = true;
    /// <summary>The folders the user opened.</summary>
    private readonly HashSet<string> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The folders a narrowed tree opens by itself to show its matches. Replaced with every build, so they close again when the filter goes.</summary>
    private HashSet<string> _matchFolders = new(StringComparer.OrdinalIgnoreCase);

    private bool _queryMatchesAny = true;

    private bool IsReading => _current is not null;

    private bool CanNavigateBack => _trail.CanGoBack(IsReading);

    private bool CanNavigateForward => _trail.CanGoForward;

    private DocumentRow? CurrentRow =>
        _current is { } current && _rowByPath.TryGetValue(current.RelativePath, out var row) ? row : null;

    /// <summary>True while a document of the list is read and the list has one before (-1) or after (+1) it.</summary>
    private bool CanWalk(int step) =>
        IsReading && _walkIndex >= 0 && _walkIndex + step >= 0 && _walkIndex + step < _visible.Count;

    /// <summary>The tooltip of a walk button, with the place of the open document in the list.</summary>
    private string WalkTitle(string text) =>
        IsReading && _walkIndex >= 0 ? $"{text} - {_walkIndex + 1:N0} of {_visible.Count:N0}" : text;

    // ---- Preview mode: the same rules as the Changes preview ----

    /// <summary>Status letter A: a staged add or an untracked file. Neither has a previous version.</summary>
    private bool IsAddedDocument =>
        _loaded is { Change: { } change, Location.Staged: var staged }
        && (staged ? change.IndexChange : change.WorktreeChange) is GitChangeKind.Added or GitChangeKind.Untracked;

    private bool IsChangesModeDisabled => IsAddedDocument;

    private bool IsBeforeModeDisabled =>
        IsAddedDocument
        || _currentDiff?.State is GitDiffContentState.NewFile
        || string.IsNullOrEmpty(_currentDiff?.OriginalContent);

    private bool IsAfterModeDisabled =>
        !IsAddedDocument
        && (_currentDiff?.State is GitDiffContentState.DeletedFile || string.IsNullOrEmpty(_currentDiff?.ModifiedContent));

    private MarkdownProsePreviewMode EffectiveMode
    {
        get
        {
            if (_currentDiff is null || IsAddedDocument)
                return MarkdownProsePreviewMode.After;
            var mode = _heldMode ?? _mode;
            if (mode == MarkdownProsePreviewMode.Before && IsBeforeModeDisabled)
                return MarkdownProsePreviewMode.Changes;
            if (mode == MarkdownProsePreviewMode.After && IsAfterModeDisabled)
                return MarkdownProsePreviewMode.Changes;
            return mode;
        }
    }

    private string SideLabel
    {
        get
        {
            if (_currentDiff is null || _current is not { } current)
                return string.Empty;
            var before = EffectiveMode == MarkdownProsePreviewMode.Before;
            return current.Staged ? (before ? "(HEAD)" : "(Index)") : (before ? "(Index)" : "(Working Tree)");
        }
    }

    // ---- Opening ----

    private Task OpenFromGridAsync(DocumentRow row) =>
        ShowAsync(new DocumentLocation(row.RelativePath, Staged: false), heading: null, DocumentTrailStep.Push);

    private async Task OpenFromTreeAsync(DocumentRow row)
    {
        if (_current?.RelativePath == row.RelativePath)
            return;

        await ShowAsync(new DocumentLocation(row.RelativePath, Staged: false), heading: null, DocumentTrailStep.Push);
    }

    /// <summary>The previous or next document of the list as it is filtered and sorted now.</summary>
    private async Task WalkAsync(int step)
    {
        var index = _walkIndex + step;
        if (_walkIndex < 0 || index < 0 || index >= _visible.Count)
            return;

        await ShowAsync(new DocumentLocation(_visible[index].RelativePath, Staged: false), heading: null, DocumentTrailStep.Push);
    }

    private Task SwitchSectionAsync(bool staged) =>
        _current is { } current && current.Staged != staged
            ? ShowAsync(current with { Staged = staged }, heading: null, DocumentTrailStep.Replace)
            : Task.CompletedTask;

    /// <summary>
    /// Reads and shows a document. When it cannot be shown, the document on screen and the trail stay as they
    /// are and the reason is reported.
    /// </summary>
    /// <param name="step">What the trail does once the document was read; nothing before that.</param>
    /// <param name="jumpIndex">The trail position to move to, for <see cref="DocumentTrailStep.Jump"/>.</param>
    private async Task<ShowOutcome> ShowAsync(DocumentLocation location, string? heading, DocumentTrailStep step, int jumpIndex = -1)
    {
        if (_disposed || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return ShowOutcome.Superseded;

        var generation = _contextBinding.Generation;
        var version = ++_readVersion;
        var ct = session.Token;
        // A newer choice, another context or leaving the page wins over this read.
        bool Superseded() => version != _readVersion || !IsStillShown(generation);

        _isDocumentLoading = true;
        StateHasChanged();
        try
        {
            var (loaded, outcome, problem) = await ReadDocumentAsync(location, contextId, ct);
            if (Superseded())
                return ShowOutcome.Superseded;

            if (loaded is null)
            {
                if (outcome == ShowOutcome.Missing)
                    await ForgetMissingDocumentAsync(location.RelativePath, generation);
                ToastService.ShowError(problem ?? $"Could not open {location.RelativePath}.");
                return outcome;
            }

            // The other side of the same document keeps its mode; another document gets the one the user chose.
            var heldMode = step == DocumentTrailStep.Replace ? _heldMode : null;
            var mode = ModeFor(loaded, heldMode);
            var (html, renderProblem) = await RenderAsync(loaded, mode, contextId, ct);
            if (Superseded())
                return ShowOutcome.Superseded;

            if (html is null)
            {
                ToastService.ShowError(renderProblem ?? $"Could not render {location.RelativePath}.");
                return ShowOutcome.Failed;
            }

            _trail.Record(loaded.Location, step, jumpIndex);
            _loaded = loaded;
            _current = loaded.Location;
            _currentDiff = loaded.Diff;
            _lastReadPath = loaded.Location.RelativePath;
            _heldMode = heldMode;
            _documentNotice = null;
            _failedReloads = 0;
            _outline = DocumentOutline.Extract(html);
            _stats = MeasureText(loaded);
            UpdateWalkIndex();
            RememberView();
            if (_showTree)
                RevealInTree(loaded.Location.RelativePath);

            // The reader is made visible first: the viewer lays out diagrams against its real size.
            _isDocumentLoading = false;
            StateHasChanged();
            if (_viewer is not null)
            {
                // A document starts at its beginning. Back and Forward return to where it was left.
                await _viewer.SetHtmlAsync(
                    html, heading, loaded.Location.RelativePath, restorePosition: step == DocumentTrailStep.Jump, isolateDiagrams: false);
            }
            return ShowOutcome.Shown;
        }
        catch (OperationCanceledException)
        {
            return ShowOutcome.Superseded;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to open the document {Path}", location.RelativePath);
            if (!Superseded())
                ToastService.ShowError($"Could not open {location.RelativePath}.");
            return ShowOutcome.Failed;
        }
        finally
        {
            if (version == _readVersion && !_disposed)
            {
                _isDocumentLoading = false;
                StateHasChanged();
            }
        }
    }

    private static DocumentReadingStats? MeasureText(LoadedDocument loaded) =>
        DocumentOutline.Measure(loaded.Diff is { } diff ? diff.ModifiedContent ?? diff.OriginalContent : loaded.Content);

    // ---- The open document changed on disk ----

    /// <summary>The timer of a reload fired, on the thread pool. Whether one is due is decided on the dispatcher.</summary>
    private void OnReloadDue()
    {
        if (_disposed)
            return;

        _ = InvokeAsync(() => !_disposed && _reloads.IsReloadDue() ? ReloadInPlaceAsync() : Task.CompletedTask);
    }

    /// <summary>
    /// Reads the open document again and shows what changed, without a loading panel and without moving the text.
    /// The same content does nothing. What the user does meanwhile (another document, another mode) wins: the read
    /// is dropped, and done again for the document that is open then.
    /// </summary>
    private async Task ReloadInPlaceAsync()
    {
        _reloads.OnReloadStarted();
        try
        {
            if (_loaded is not { } shown || _viewer is not { } viewer
                || _selectedContextId is not { } contextId || _sessionCts is not { } session)
                return;

            if (_isDocumentLoading)
            {
                _reloads.Signal();
                return;
            }

            var generation = _contextBinding.Generation;
            var version = _readVersion;
            var ct = session.Token;
            bool Superseded()
            {
                if (version == _readVersion && IsStillShown(generation))
                    return false;
                _reloads.Signal();
                return true;
            }

            var (loaded, outcome, problem) = await ReadDocumentAsync(shown.Location, contextId, ct);
            if (Superseded())
                return;

            if (loaded is null || (loaded.IsDeletion && !shown.IsDeletion))
            {
                await OnReloadFailedAsync(shown, isGone: loaded is not null || outcome == ShowOutcome.Missing, problem, generation);
                return;
            }

            _failedReloads = 0;
            if (loaded.ShowsTheSameAs(shown))
            {
                _loaded = loaded;
                ClearDocumentNotice();
                return;
            }

            var mode = ModeFor(loaded, EffectiveMode);
            var (html, renderProblem) = await RenderAsync(loaded, mode, contextId, ct);
            if (Superseded())
                return;

            if (html is null)
            {
                ShowDocumentNotice("The new version of this document cannot be shown.", renderProblem ?? "The markdown could not be rendered.");
                return;
            }

            // False: replaced meanwhile, or text is selected in a part that changed. Then the page keeps the state of
            // the text on screen, so the reload that follows finds the difference again.
            var updated = await viewer.UpdateHtmlAsync(html, shown.Location.RelativePath, isolateDiagrams: false);
            if (Superseded() || !updated)
                return;

            _loaded = loaded;
            _current = loaded.Location;
            _currentDiff = loaded.Diff;
            _heldMode = mode;
            _documentNotice = null;
            _trail.Record(loaded.Location, DocumentTrailStep.Replace);
            _outline = DocumentOutline.Extract(html);
            _stats = MeasureText(loaded);
            StateHasChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to reload the open document");
        }
        finally
        {
            _reloads.OnReloadEnded();
        }
    }

    /// <summary>
    /// The text on screen stays. Many editors save by replacing the file, so one failure is only a reason to look
    /// again; the second one in a row is reported.
    /// </summary>
    private async Task OnReloadFailedAsync(LoadedDocument shown, bool isGone, string? problem, int generation)
    {
        if (++_failedReloads == 1)
        {
            _reloads.Signal();
            return;
        }

        if (isGone)
        {
            ShowDocumentNotice("This document was deleted.", "The text below is what was read last.");
            await ForgetMissingDocumentAsync(shown.Location.RelativePath, generation);
        }
        else
        {
            ShowDocumentNotice("This document could not be read again.", problem ?? "The text below is what was read last.");
        }
    }

    private void ShowDocumentNotice(string title, string text)
    {
        _documentNotice = (title, text);
        StateHasChanged();
    }

    private void ClearDocumentNotice()
    {
        if (_documentNotice is null)
            return;

        _documentNotice = null;
        StateHasChanged();
    }

    /// <summary>
    /// The rows changed: true when the row of the open document says something else than what is on screen. For a
    /// document in no repository that is its time, because no Git signal ever names it.
    /// </summary>
    private bool IsOpenDocumentBehindItsRow()
    {
        if (_loaded is not { } shown)
            return false;

        _rowByPath.TryGetValue(shown.Location.RelativePath, out var row);
        return !Equals(row?.Change, shown.Change)
               || (shown.Repository is null && row?.ModifiedUtcTicks > (shown.ModifiedUtcTicks ?? 0));
    }

    /// <summary>
    /// A changed document is read as its Git versions (the read the Changes page uses); any other document as the
    /// file on disk, which also keeps its catalog row current.
    /// </summary>
    private async Task<(LoadedDocument? Loaded, ShowOutcome Outcome, string? Problem)> ReadDocumentAsync(
        DocumentLocation location, WorkspaceFeatureContextId contextId, CancellationToken ct)
    {
        var path = location.RelativePath;
        var (repository, boundaryPath) = OwnerOf(path);
        _rowByPath.TryGetValue(path, out var row);

        if (row is { Change: { } change } && repository is not null)
        {
            // The requested side when the file is a change there, else the side it is a change on.
            var staged = change.IsStaged && (location.Staged || !change.IsChanged);
            var result = await Operations.GetDiffAsync(contextId, repository.WorkspaceRepositoryId, boundaryPath, staged, ct);
            if (!result.Success || result.Diff is not { } diff)
                return (null, ShowOutcome.Failed, result.ErrorMessage ?? $"Could not read the change of {path}.");

            var unreadable = diff.State switch
            {
                GitDiffContentState.Binary => $"{path} is a binary file.",
                GitDiffContentState.TooLarge => $"{path} is too large to show.",
                GitDiffContentState.UnsupportedEncoding => $"The encoding of {path} is not supported.",
                GitDiffContentState.Error => diff.ErrorMessage ?? $"Could not read the change of {path}.",
                _ => null,
            };
            if (unreadable is not null)
                return (null, ShowOutcome.Failed, unreadable);

            return (new LoadedDocument(location with { Staged = staged }, repository, boundaryPath, change, diff, null), ShowOutcome.Shown, null);
        }

        var file = await Operations.ReadFileAsync(contextId, path, asImage: false, ct);
        if (file.IsMissing)
            return (null, ShowOutcome.Missing, $"{path} no longer exists.");
        if (!file.IsOk)
            return (null, ShowOutcome.Failed, file.Message ?? $"Could not read {path}.");

        RememberModifiedTime(path, file.ModifiedUtcTicks);
        return (new LoadedDocument(location with { Staged = false }, repository, boundaryPath, null, null, file.Content ?? string.Empty, file.ModifiedUtcTicks),
            ShowOutcome.Shown, null);
    }

    /// <param name="heldMode">The mode to keep where the document allows it; null for the one the user chose.</param>
    private MarkdownProsePreviewMode ModeFor(LoadedDocument loaded, MarkdownProsePreviewMode? heldMode)
    {
        // Evaluate the mode rules against the document that is about to be shown, not the one on screen.
        var (previousLoaded, previousDiff, previousHeld) = (_loaded, _currentDiff, _heldMode);
        (_loaded, _currentDiff, _heldMode) = (loaded, loaded.Diff, heldMode);
        try
        {
            return EffectiveMode;
        }
        finally
        {
            (_loaded, _currentDiff, _heldMode) = (previousLoaded, previousDiff, previousHeld);
        }
    }

    /// <summary>Renders the document and embeds its images. Null with the reason when it cannot be rendered.</summary>
    private async Task<(string? Html, string? Problem)> RenderAsync(
        LoadedDocument loaded, MarkdownProsePreviewMode mode, WorkspaceFeatureContextId contextId, CancellationToken ct)
    {
        var original = loaded.Diff?.OriginalContent;
        var modified = loaded.Diff is { } diff ? diff.ModifiedContent : loaded.Content;
        var result = await Task.Run(() => ProseDiff.Render(original, modified, mode), ct);
        if (!result.Success)
        {
            return (null, result.TooLarge
                ? result.ErrorMessage ?? "This markdown file is too large for the rendered view."
                : result.ErrorMessage ?? "The markdown could not be rendered.");
        }

        var html = result.Html ?? string.Empty;
        if (html.Length == 0)
            return (html, null);

        var prefix = loaded.Repository?.RelativePrefix ?? string.Empty;
        var token = loaded.Repository is { } repository
            ? await Operations.GetImageTokenAsync(repository.WorkspaceRepositoryId, ct)
            : null;

        // An image path is relative to the repository (or to the context root for a document outside every
        // repository). The Worker reads it by its context path and refuses one that leaves the root.
        html = await Embedder.EmbedAsync(
            html,
            loaded.BoundaryPath,
            async (imagePath, imageCt) =>
            {
                var file = await Operations.ReadFileAsync(contextId, DocumentCatalogMerger.Join(prefix, imagePath), asImage: true, imageCt);
                return file is { IsOk: true, Bytes: { } bytes } ? new MarkdownLocalImage(bytes, file.ContentType) : null;
            },
            token,
            ct);
        return (html, null);
    }

    /// <summary>
    /// The repository that owns a path and the path inside it. For a path under no repository the boundary is the
    /// context root and the path is unchanged.
    /// </summary>
    private (DocumentRepositoryRoot? Repository, string BoundaryPath) OwnerOf(string relativePath)
    {
        var owner = DocumentCatalogMerger.FindOwner(_repositoriesLongestFirst, relativePath);
        return owner is null
            ? (null, relativePath)
            : (owner, DocumentCatalogMerger.StripPrefix(owner.RelativePrefix, relativePath));
    }

    /// <summary>The Worker read the file: its catalog row has this time now, so the list shows it too.</summary>
    private void RememberModifiedTime(string path, long? modifiedUtcTicks)
    {
        if (modifiedUtcTicks is not { } ticks || !MarkdownFileExtensions.IsMarkdownPath(path))
            return;
        if (_rowByPath.TryGetValue(path, out var row) && row.InCatalog && row.ModifiedUtcTicks == ticks)
            return;

        var entries = new List<DocumentCatalogEntry>(_entries.Count + 1);
        var found = false;
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.RelativePath, path, StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(entry with { ModifiedUtcTicks = ticks });
                found = true;
            }
            else
            {
                entries.Add(entry);
            }
        }

        if (!found)
            entries.Add(new DocumentCatalogEntry(path, ticks));
        _entries = entries;
        _ = RebuildRowsQuietlyAsync(_contextBinding.Generation);
    }

    /// <summary>The Worker confirmed the file is gone and dropped its row. A Git deletion row for the path stays.</summary>
    private async Task ForgetMissingDocumentAsync(string path, int generation)
    {
        if (!_entries.Any(e => string.Equals(e.RelativePath, path, StringComparison.OrdinalIgnoreCase)))
            return;

        _entries = _entries.Where(e => !string.Equals(e.RelativePath, path, StringComparison.OrdinalIgnoreCase)).ToList();
        await RebuildRowsAsync(generation);
    }

    private async Task RebuildRowsQuietlyAsync(int generation)
    {
        try
        {
            await RebuildRowsAsync(generation);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to update the documents list after a read");
        }
    }

    // ---- Links and the way back ----

    /// <summary>A link to a file was clicked in the document or in a diagram.</summary>
    private async Task OpenLinkAsync(string href)
    {
        if (_disposed || _loaded is not { } loaded)
            return;

        var target = MarkdownLinkResolver.Resolve(loaded.BoundaryPath, href);
        switch (target.Kind)
        {
            case MarkdownLinkKind.Markdown:
                break;
            case MarkdownLinkKind.Heading:
                if (target.Fragment is { } sameDocumentHeading)
                    await ScrollToHeadingAsync(sameDocumentHeading);
                return;
            case MarkdownLinkKind.NotMarkdown:
                ToastService.Show($"{target.FilePath} is not a markdown file, so it does not open here.");
                return;
            case MarkdownLinkKind.OutsideRepository:
                ToastService.Show(loaded.Repository is null
                    ? "The link points outside this folder."
                    : "The link points outside the repository.");
                return;
            default:
                return;
        }

        var path = DocumentCatalogMerger.Join(loaded.Repository?.RelativePrefix ?? string.Empty, target.FilePath!);
        // A repository nested below this one is another repository: the list and the tree are the way across.
        if (OwnerOf(path).Repository != loaded.Repository)
        {
            ToastService.Show("The link points into another repository. Open that document from the list or the tree.");
            return;
        }

        if (string.Equals(path, loaded.Location.RelativePath, StringComparison.Ordinal))
        {
            // A link to the document that is already shown only moves to its heading.
            if (target.Fragment is { } heading)
                await ScrollToHeadingAsync(heading);
            return;
        }

        await ShowAsync(new DocumentLocation(path, loaded.Location.Staged), target.Fragment, DocumentTrailStep.Push);
    }

    private Task NavigateBackAsync() => NavigateAsync(-1);

    private Task NavigateForwardAsync() => NavigateAsync(1);

    /// <summary>
    /// Back or Forward along the trail. From the list, Back shows the document that was being read. A document
    /// that has gone missing is reported, taken out of the trail and skipped.
    /// </summary>
    private async Task NavigateAsync(int direction)
    {
        if (_disposed || (direction < 0 ? !CanNavigateBack : !CanNavigateForward))
            return;

        var target = _trail.TargetIndex(direction, IsReading);
        while (!_disposed && target >= 0 && target < _trail.Count)
        {
            var outcome = await ShowAsync(_trail[target], heading: null, DocumentTrailStep.Jump, target);
            if (outcome != ShowOutcome.Missing || target >= _trail.Count)
                break;

            _trail.RemoveAt(target);
            // Going forward, the next entry has moved into this position.
            if (direction < 0)
                target--;
        }

        StateHasChanged();
    }

    /// <summary>Return to documents: the grid as it was left, with the focus on the row that was read.</summary>
    private async Task ReturnToGridAsync()
    {
        if (!IsReading)
            return;

        var path = _lastReadPath;
        await CloseReaderAsync();
        RememberView();
        StateHasChanged();
        if (path is not null)
            await InvokeModuleAsync("focusRow", _pageElement, path);
    }

    /// <summary>A session ended: no document, no trail.</summary>
    private async Task ResetReadingAsync()
    {
        _trail.Clear();
        _treeQuery = string.Empty;
        await CloseReaderAsync(forgetPositions: true);
    }

    /// <summary>Shows the list again: drops the document on screen and any read that is still running. The trail stays.</summary>
    /// <param name="forgetPositions">True when the session ended: where each document was left is forgotten with the trail.</param>
    private async Task CloseReaderAsync(bool forgetPositions = false)
    {
        _readVersion++;
        _current = null;
        _loaded = null;
        _currentDiff = null;
        _isDocumentLoading = false;
        _heldMode = null;
        _documentNotice = null;
        _failedReloads = 0;
        _outline = [];
        _stats = null;
        _walkIndex = -1;
        if (_viewer is not null)
            await _viewer.ClearAsync(forgetPositions);
    }

    // ---- Reader controls ----

    private async Task SetModeAsync(MarkdownProsePreviewMode mode)
    {
        if ((mode == MarkdownProsePreviewMode.Changes && IsChangesModeDisabled)
            || (mode == MarkdownProsePreviewMode.Before && IsBeforeModeDisabled)
            || (mode == MarkdownProsePreviewMode.After && IsAfterModeDisabled)
            || _mode == mode && EffectiveMode == mode)
            return;

        _mode = mode;
        _heldMode = null;
        // A context that is chosen while the preference is stored loads its own document in the new mode.
        var generation = _contextBinding.Generation;
        var context = _selectedContextId;
        await SavePreferencesAsync();
        if (!IsStillShown(generation) || _loaded is not { } loaded || context is not { } contextId || _sessionCts is not { } session)
            return;

        var version = ++_readVersion;
        _isDocumentLoading = true;
        StateHasChanged();
        try
        {
            var (html, problem) = await RenderAsync(loaded, EffectiveMode, contextId, session.Token);
            if (version != _readVersion || !IsStillShown(generation))
                return;

            if (html is null)
            {
                ToastService.ShowError(problem ?? "The markdown could not be rendered.");
                return;
            }

            _outline = DocumentOutline.Extract(html);
            if (_viewer is not null)
                await _viewer.SetHtmlAsync(html, isolateDiagrams: false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (version == _readVersion && !_disposed)
            {
                _isDocumentLoading = false;
                StateHasChanged();
            }
        }
    }

    private async Task StepChangeAsync(bool forward)
    {
        if (_viewer is null)
            return;
        if (forward)
            await _viewer.GoToNextChangeAsync(wrap: true);
        else
            await _viewer.GoToPreviousChangeAsync(wrap: true);
    }

    private Task ZoomAsync(string action) => _viewer is null ? Task.CompletedTask : _viewer.ZoomAsync(action);

    private Task ScrollToHeadingAsync(string headingId) =>
        _viewer is null ? Task.CompletedTask : _viewer.ScrollToHeadingAsync(headingId);

    private async Task CopyPathAsync()
    {
        if (_current is not { } current)
            return;

        await InvokeModuleAsync("copyText", current.RelativePath);
        ToastService.Show("Path copied.");
    }

    /// <summary>The document has the whole page: the page header is hidden while a document is read.</summary>
    private bool _expanded;

    private bool IsExpanded => _expanded && IsReading;

    private void ToggleExpanded() => _expanded = !_expanded;

    private async Task ToggleOutlineAsync()
    {
        _showOutline = !_showOutline;
        await SavePreferencesAsync();
    }

    // ---- Tree ----

    private async Task ToggleTreeAsync()
    {
        _showTree = !_showTree;
        if (!_showTree)
            return;

        await EnsureTreeAsync();
        if (_current is { } current)
            RevealInTree(current.RelativePath);
    }

    private bool HasTreeQuery => !string.IsNullOrWhiteSpace(_treeQuery);

    /// <summary>The tree shows fewer documents than there are: by its own filter, or by the list's.</summary>
    private bool IsTreeNarrowed => HasTreeQuery || TreeFollowsFilter;

    /// <summary>The tree follows the list and the list is filtered by something the tree follows (see <see cref="TreeListQuery"/>).</summary>
    private bool TreeFollowsFilter => _treeFollowsList && (HasStatusFilter || !string.IsNullOrWhiteSpace(TreeListQuery));

    /// <summary>True for a document the tree shows while it follows the list.</summary>
    private bool IsInFollowedList(DocumentRow row) =>
        (!HasStatusFilter || DocumentStatusFilter.Matches(row, _statusFilter))
        && (string.IsNullOrWhiteSpace(TreeListQuery) || DocumentSearchMatcher.Matches(row, TreeListQuery));

    private string TreeFollowsListTitle =>
        _treeFollowsList
            ? TreeFollowsFilter
                ? "The tree shows only the documents of the list. Click to show all documents."
                : "The tree follows the search of the list (no search is active). Click to always show all documents."
            : "The tree shows all documents. Click to show only the documents of the list.";

    private string TreeCountText =>
        IsTreeNarrowed
            ? $"{_tree.DocumentCount:N0} of {_rows.Count:N0} documents"
            : $"{_tree.DocumentCount:N0} {(_tree.DocumentCount == 1 ? "document" : "documents")}";

    private string TreeEmptyText =>
        HasTreeQuery
            ? "Nothing in the tree matches."
            : TreeFollowsFilter ? "The list is empty, so the tree is too." : "No documents.";

    /// <summary>The list changed (rows, query or switch): the tree shows the same documents.</summary>
    private async Task RebuildTreeAsync()
    {
        MarkTreeStale();
        if (_showTree)
            await EnsureTreeAsync();
    }

    /// <summary>What the tree is built from changed. A build that runs now has the old input, so its result is dropped.</summary>
    private void MarkTreeStale()
    {
        _treeStale = true;
        _treeBuildVersion++;
    }

    /// <summary>
    /// Builds the tree when what it shows changed: the documents of the list (or all of them when the tree does
    /// not follow the list), narrowed by the tree's own filter.
    /// </summary>
    private async Task EnsureTreeAsync()
    {
        if (!_treeStale)
            return;

        var generation = _contextBinding.Generation;
        var version = ++_treeBuildVersion;
        var source = _treeFollowsList ? _visible : _rows;
        // After a folder click the list holds one folder; the tree follows the search without that folder.
        var listQuery = TreeListQuery;
        var followsPhrase = _treeFollowsList && !string.Equals(listQuery, _query, StringComparison.Ordinal);
        var (allRows, statusFilter, column, descending) = (_rows, _statusFilter, _sortColumn, _sortDescending);
        var query = _treeQuery;
        var narrowed = IsTreeNarrowed;
        var (tree, matchFolders) = await Task.Run(() =>
        {
            if (followsPhrase)
                source = DocumentRowQuery.Apply(allRows, listQuery, statusFilter, column, descending);
            var rows = string.IsNullOrWhiteSpace(query)
                ? source
                : source.Where(r => DocumentSearchMatcher.MatchesInTree(r, query)).ToList();
            var built = DocumentTree.Build(rows);
            // A short narrowed tree opens down to its matches: they are what the user asked to see.
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (narrowed && rows.Count <= MaxAutoExpandedMatches)
            {
                foreach (var row in rows)
                {
                    folders.UnionWith(DocumentTree.AncestorsOf(row.RelativePath));
                }
            }

            return (built, folders);
        });
        // A newer build was started while this one ran, or the next one has to: this one has the old input. So has the one of the next context.
        if (version != _treeBuildVersion || !IsStillShown(generation))
            return;

        _tree = tree;
        _treeStale = false;
        _matchFolders = matchFolders;
        FlattenTree();
    }

    private const int MaxAutoExpandedMatches = 200;

    private void FlattenTree()
    {
        if (_matchFolders.Count == 0)
        {
            _treeRows = _tree.Flatten(_expandedFolders);
            return;
        }

        var open = new HashSet<string>(_expandedFolders, StringComparer.OrdinalIgnoreCase);
        open.UnionWith(_matchFolders);
        _treeRows = _tree.Flatten(open);
    }

    private async Task OnTreeQueryChangedAsync(string value)
    {
        value ??= string.Empty;
        if (string.Equals(value, _treeQuery, StringComparison.Ordinal))
            return;

        _treeQuery = value;
        await RebuildTreeAsync();
    }

    private async Task OnTreeFilterKeyDownAsync(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && _treeQuery.Length > 0)
        {
            _treeQuery = string.Empty;
            await RebuildTreeAsync();
        }
    }

    private async Task ToggleTreeFollowsListAsync()
    {
        _treeFollowsList = !_treeFollowsList;
        await SavePreferencesAsync();
        await RebuildTreeAsync();
        if (_current is { } current && IsInTree(current.RelativePath))
            RevealInTree(current.RelativePath);
    }

    /// <summary>Everything: no tree filter, and the tree no longer follows the list.</summary>
    /// <param name="currentToTop">Where the open document goes: to the top of the panel, or only into view.</param>
    private async Task ShowWholeTreeAsync(bool currentToTop = false)
    {
        _treeQuery = string.Empty;
        if (TreeFollowsFilter)
        {
            _treeFollowsList = false;
            await SavePreferencesAsync();
        }

        await RebuildTreeAsync();
        if (_current is { } current)
            RevealInTree(current.RelativePath, currentToTop);
    }

    /// <summary>
    /// Shows the open document in the tree, at the top of the panel as far as the tree can scroll: the user asked
    /// where the document is, so its place is not left at the bottom edge. When a filter hides it, the filter gives way.
    /// </summary>
    private async Task LocateCurrentInTreeAsync()
    {
        if (_current is not { } current)
            return;

        if (!IsInTree(current.RelativePath))
        {
            await ShowWholeTreeAsync(currentToTop: true);
            return;
        }

        RevealInTree(current.RelativePath, toTop: true);
    }

    private bool IsInTree(string relativePath)
    {
        if (!_rowByPath.TryGetValue(relativePath, out var row))
            return false;
        if (_treeFollowsList && !IsInFollowedList(row))
            return false;
        return !HasTreeQuery || DocumentSearchMatcher.MatchesInTree(row, _treeQuery);
    }

    private void CollapseTree()
    {
        _expandedFolders.Clear();
        _matchFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        FlattenTree();
    }

    /// <param name="toTop">True when the user asked for the place: it goes to the top of the panel. False: it is only kept in view.</param>
    private void RevealInTree(string relativePath, bool toTop = false)
    {
        foreach (var folder in DocumentTree.AncestorsOf(relativePath))
        {
            _expandedFolders.Add(folder);
        }

        FlattenTree();
        ScrollTreeTo(DocumentTree.IndexOfDocument(_treeRows, relativePath), toTop);
    }

    /// <summary>
    /// Scrolls the tree to one of its lines. The rows are virtualized, so the line may not be rendered: the script
    /// gets its position in the list, not an element to look for.
    /// </summary>
    /// <param name="toTop">True: the line goes to the top of the panel, as far as the tree can scroll. False: it is only brought into view.</param>
    private void ScrollTreeTo(int index, bool toTop)
    {
        if (index >= 0)
            _ = InvokeModuleAsync("revealTreeRow", _pageElement, index, _treeRows.Count, FileTree.RowHeightPx, toTop);
    }

    /// <summary>The breadcrumb of the open document: each folder of its path, then its name.</summary>
    private IReadOnlyList<DocumentCrumb> CurrentCrumbs =>
        _current is { } current ? DocumentCrumb.Of(current.RelativePath) : [];

    /// <summary>
    /// A breadcrumb was clicked: the tree shows that folder (the document's own crumb shows the document). The
    /// tree is shown when it was hidden, a filter that hides the place gives way, and the document stays open.
    /// </summary>
    private async Task ShowCrumbInTreeAsync(DocumentCrumb crumb)
    {
        if (_current is not { } current)
            return;

        if (!_showTree)
        {
            _showTree = true;
            await EnsureTreeAsync();
        }

        if (crumb.IsDocument)
        {
            await LocateCurrentInTreeAsync();
            return;
        }

        // The folder holds the open document, so it is in the tree exactly when the document is.
        if (!IsInTree(current.RelativePath))
            await ShowWholeTreeAsync();

        RevealFolderInTree(crumb.Path);
    }

    /// <summary>Opens the tree down to a folder, opens the folder and puts it at the top of the panel.</summary>
    private void RevealFolderInTree(string folderPath)
    {
        foreach (var folder in DocumentTree.AncestorsOf(folderPath + "/"))
        {
            _expandedFolders.Add(folder);
        }

        FlattenTree();
        var index = DocumentTree.IndexOfFolder(_treeRows, folderPath);
        // A folder joined with its only sub-folder is shown by the joined line, which has the longer path.
        if (index >= 0 && !_treeRows[index].IsExpanded)
        {
            _expandedFolders.Add(_treeRows[index].Path);
            FlattenTree();
            index = DocumentTree.IndexOfFolder(_treeRows, folderPath);
        }

        ScrollTreeTo(index, toTop: true);
    }

    /// <summary>
    /// A folder line was clicked: it opens or closes. While the list is shown the search also becomes that folder,
    /// so the list holds its documents; while a document is read the click changes the tree only.
    /// </summary>
    private async Task OnFolderClickAsync(DocumentTreeRow row)
    {
        ToggleFolder(row);
        if (!IsReading)
            await SearchFolderAsync(row.Path);
    }

    private void ToggleFolder(DocumentTreeRow row)
    {
        if (row.IsExpanded)
        {
            _expandedFolders.Remove(row.Path);
            _matchFolders.Remove(row.Path);
        }
        else
        {
            _expandedFolders.Add(row.Path);
        }

        FlattenTree();
    }

    // ---- After the rows changed ----

    private async Task OnRowsChangedAsync(int generation)
    {
        UpdateWalkIndex();
        await RebuildTreeAsync();
        if (!IsStillShown(generation))
            return;

        if (IsOpenDocumentBehindItsRow())
            _reloads.Signal();

        StateHasChanged();
        StartAutomaticScanIfNothingMatches(generation);
    }

    private void UpdateWalkIndex() =>
        _walkIndex = _current is { } current
            ? _visible.FindIndex(r => string.Equals(r.RelativePath, current.RelativePath, StringComparison.OrdinalIgnoreCase))
            : -1;

    // ---- Preferences: Documents keeps its own, apart from the Changes preview ----

    private sealed record ViewPreference(bool Outline, string? Mode, bool? TreeFollowsList = null);

    private async Task LoadPreferencesAsync()
    {
        if (_module is null)
            return;

        try
        {
            var json = await _module.InvokeAsync<string?>("readPreference", PreferenceKey);
            if (string.IsNullOrEmpty(json))
                return;

            var preference = JsonSerializer.Deserialize<ViewPreference>(json, JsonSerializerOptions.Web);
            if (preference is null)
                return;

            _showOutline = preference.Outline;
            _treeFollowsList = preference.TreeFollowsList ?? true;
            if (Enum.TryParse<MarkdownProsePreviewMode>(preference.Mode, ignoreCase: true, out var mode))
                _mode = mode;
            StateHasChanged();
        }
        catch (JsonException)
        {
            // An unreadable stored preference is the same as none.
        }
    }

    private Task SavePreferencesAsync() =>
        InvokeModuleAsync(
            "writePreference",
            PreferenceKey,
            JsonSerializer.Serialize(new ViewPreference(_showOutline, _mode.ToString(), _treeFollowsList), JsonSerializerOptions.Web));
}
