using System.Text.Json;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.Documents;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The reading view of Documents: one rendered document, the way back through followed links, the optional
/// folder tree and outline. It only ever shows the rendered document; the source view stays on Changes, and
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
        string? Content);

    private enum ShowOutcome
    {
        Shown,
        Missing,
        Failed,
        Superseded,
    }

    private const string PreferenceKey = "graymoon.documents.view";

    private MarkdownDiffViewer? _viewer;

    private DocumentLocation? _current;
    private LoadedDocument? _loaded;
    private GitDiffDocument? _currentDiff;

    /// <summary>The documents the user came from by following links, most recent on top. A new choice in the grid or the tree starts over.</summary>
    private readonly Stack<DocumentLocation> _history = new();

    private int _readVersion;
    private bool _isDocumentLoading;
    private bool _statusChangedHint;
    private string? _lastReadPath;
    private int _walkIndex = -1;

    private MarkdownProsePreviewMode _mode = MarkdownProsePreviewMode.Changes;
    private IReadOnlyList<DocumentHeading> _outline = [];
    private DocumentReadingStats? _stats;

    private bool _showOutline = true;
    private bool _showTree;
    private bool _treeStale = true;
    private DocumentTree _tree = DocumentTree.Empty;
    private List<DocumentTreeRow> _treeRows = [];
    private readonly HashSet<string> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);

    private bool _queryMatchesAny = true;

    private bool IsReading => _current is not null;

    private DocumentRow? CurrentRow =>
        _current is { } current && _rowByPath.TryGetValue(current.RelativePath, out var row) ? row : null;

    private IEnumerable<string> CurrentCrumbs =>
        _current is { } current ? current.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries) : [];

    private (int Index, int Count)? WalkPosition => _walkIndex >= 0 ? (_walkIndex, _visible.Count) : null;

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
            if (_mode == MarkdownProsePreviewMode.Before && IsBeforeModeDisabled)
                return MarkdownProsePreviewMode.Changes;
            if (_mode == MarkdownProsePreviewMode.After && IsAfterModeDisabled)
                return MarkdownProsePreviewMode.Changes;
            return _mode;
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

    private async Task OpenFromGridAsync(DocumentRow row)
    {
        _history.Clear();
        await ShowAsync(new DocumentLocation(row.RelativePath, Staged: false), heading: null, cameFrom: null);
    }

    private async Task OpenFromTreeAsync(DocumentRow row)
    {
        if (_current?.RelativePath == row.RelativePath)
            return;

        // A choice in the tree starts a new way back, as a choice in the Changes tree does.
        _history.Clear();
        await ShowAsync(new DocumentLocation(row.RelativePath, Staged: false), heading: null, cameFrom: null);
    }

    /// <summary>The previous or next document of the list as it is filtered and sorted now.</summary>
    private async Task WalkAsync(int step)
    {
        var index = _walkIndex + step;
        if (_walkIndex < 0 || index < 0 || index >= _visible.Count)
            return;

        _history.Clear();
        await ShowAsync(new DocumentLocation(_visible[index].RelativePath, Staged: false), heading: null, cameFrom: null);
    }

    private Task ReloadCurrentAsync() =>
        _current is { } current ? ShowAsync(current, heading: null, cameFrom: null) : Task.CompletedTask;

    private Task SwitchSectionAsync(bool staged) =>
        _current is { } current && current.Staged != staged
            ? ShowAsync(current with { Staged = staged }, heading: null, cameFrom: null)
            : Task.CompletedTask;

    /// <summary>
    /// Reads and shows a document. When it cannot be shown, the document on screen and the way back stay as they
    /// are and the reason is reported.
    /// </summary>
    /// <param name="cameFrom">The document to go back to; pushed only after the new one was read. Null for a new choice or for going back.</param>
    private async Task<ShowOutcome> ShowAsync(DocumentLocation location, string? heading, DocumentLocation? cameFrom)
    {
        if (_disposed || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return ShowOutcome.Superseded;

        var generation = _contextBinding.Generation;
        var version = ++_readVersion;
        var ct = session.Token;
        // A newer choice, another context or leaving the page wins over this read.
        bool Superseded() => version != _readVersion || !IsCurrent(generation);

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

            var mode = ModeFor(loaded);
            var (html, renderProblem) = await RenderAsync(loaded, mode, contextId, ct);
            if (Superseded())
                return ShowOutcome.Superseded;

            if (html is null)
            {
                ToastService.ShowError(renderProblem ?? $"Could not render {location.RelativePath}.");
                return ShowOutcome.Failed;
            }

            if (cameFrom is not null)
                _history.Push(cameFrom);

            _loaded = loaded;
            _current = loaded.Location;
            _currentDiff = loaded.Diff;
            _lastReadPath = loaded.Location.RelativePath;
            _statusChangedHint = false;
            _outline = DocumentOutline.Extract(html);
            _stats = DocumentOutline.Measure(loaded.Diff is { } diff ? diff.ModifiedContent ?? diff.OriginalContent : loaded.Content);
            UpdateWalkIndex();
            if (_showTree)
                RevealInTree(loaded.Location.RelativePath);

            // The reader is made visible first: the viewer lays out diagrams against its real size.
            _isDocumentLoading = false;
            StateHasChanged();
            if (_viewer is not null)
                await _viewer.SetHtmlAsync(html, heading);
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
        return (new LoadedDocument(location with { Staged = false }, repository, boundaryPath, null, null, file.Content ?? string.Empty),
            ShowOutcome.Shown, null);
    }

    private MarkdownProsePreviewMode ModeFor(LoadedDocument loaded)
    {
        // Evaluate the mode rules against the document that is about to be shown, not the one on screen.
        var (previousLoaded, previousDiff) = (_loaded, _currentDiff);
        (_loaded, _currentDiff) = (loaded, loaded.Diff);
        try
        {
            return EffectiveMode;
        }
        finally
        {
            (_loaded, _currentDiff) = (previousLoaded, previousDiff);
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

        await ShowAsync(new DocumentLocation(path, loaded.Location.Staged), target.Fragment, cameFrom: loaded.Location);
    }

    /// <summary>Back: the document the user came from. One that has gone missing is reported and skipped.</summary>
    private async Task GoBackAsync()
    {
        while (!_disposed && _history.TryPop(out var previous))
        {
            var outcome = await ShowAsync(previous, heading: null, cameFrom: null);
            if (outcome == ShowOutcome.Missing)
                continue;
            if (outcome == ShowOutcome.Failed)
                _history.Push(previous);
            break;
        }

        StateHasChanged();
    }

    /// <summary>Return to documents: the grid as it was left, with the focus on the row that was read.</summary>
    private async Task ReturnToGridAsync()
    {
        if (!IsReading)
            return;

        var path = _lastReadPath;
        await ResetReadingAsync();
        StateHasChanged();
        if (path is not null)
            await InvokeModuleAsync("focusRow", _pageElement, path);
    }

    /// <summary>Drops the document on screen, the way back and any read that is still running.</summary>
    private async Task ResetReadingAsync()
    {
        _readVersion++;
        _history.Clear();
        _current = null;
        _loaded = null;
        _currentDiff = null;
        _isDocumentLoading = false;
        _statusChangedHint = false;
        _outline = [];
        _stats = null;
        _walkIndex = -1;
        if (_viewer is not null)
            await _viewer.ClearAsync();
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
        await SavePreferencesAsync();
        if (_loaded is not { } loaded || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return;

        var generation = _contextBinding.Generation;
        var version = ++_readVersion;
        _isDocumentLoading = true;
        StateHasChanged();
        try
        {
            var (html, problem) = await RenderAsync(loaded, EffectiveMode, contextId, session.Token);
            if (version != _readVersion || !IsCurrent(generation))
                return;

            if (html is null)
            {
                ToastService.ShowError(problem ?? "The markdown could not be rendered.");
                return;
            }

            _outline = DocumentOutline.Extract(html);
            if (_viewer is not null)
                await _viewer.SetHtmlAsync(html);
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

    /// <summary>Builds the tree from all rows (never from the filtered list) when the rows changed since it was built.</summary>
    private async Task EnsureTreeAsync()
    {
        if (!_treeStale)
            return;

        var rows = _rows;
        var tree = await Task.Run(() => DocumentTree.Build(rows));
        if (!ReferenceEquals(rows, _rows))
            return;

        _tree = tree;
        _treeStale = false;
        _treeRows = _tree.Flatten(_expandedFolders);
    }

    private void RevealInTree(string relativePath)
    {
        foreach (var folder in DocumentTree.AncestorsOf(relativePath))
        {
            _expandedFolders.Add(folder);
        }

        _treeRows = _tree.Flatten(_expandedFolders);
        _ = InvokeModuleAsync("revealTreeRow", _pageElement, relativePath);
    }

    private void ToggleFolder(DocumentTreeRow row)
    {
        if (!_expandedFolders.Remove(row.Path))
            _expandedFolders.Add(row.Path);
        _treeRows = _tree.Flatten(_expandedFolders);
    }

    // ---- After the rows changed ----

    private async Task OnRowsChangedAsync(int generation)
    {
        UpdateWalkIndex();
        if (_showTree)
        {
            await EnsureTreeAsync();
            if (!IsCurrent(generation))
                return;
        }

        // The document stays as it is shown; the user decides when to load its new state.
        if (_loaded is { } loaded)
        {
            _rowByPath.TryGetValue(loaded.Location.RelativePath, out var row);
            if (!Equals(row?.Change, loaded.Change))
                _statusChangedHint = true;
        }

        StateHasChanged();
        StartAutomaticScanIfNothingMatches(generation);
    }

    private void UpdateWalkIndex() =>
        _walkIndex = _current is { } current
            ? _visible.FindIndex(r => string.Equals(r.RelativePath, current.RelativePath, StringComparison.OrdinalIgnoreCase))
            : -1;

    // ---- Preferences: Documents keeps its own, apart from the Changes preview ----

    private sealed record ViewPreference(bool Outline, string? Mode);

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
            JsonSerializer.Serialize(new ViewPreference(_showOutline, _mode.ToString()), JsonSerializerOptions.Web));
}
