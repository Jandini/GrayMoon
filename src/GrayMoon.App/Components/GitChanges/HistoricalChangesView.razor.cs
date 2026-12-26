using System.Text;
using System.Text.Json;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

/// <summary>Names a file of the historical view, to select it again: after a reload, or when Activity opens one.</summary>
/// <param name="Path">The path after the change, or the old one of a deleted file.</param>
public sealed record HistoricalFileKey(int RepositoryId, string Path);

/// <summary>A commit to review instead of the uncommitted file that it took.</summary>
public sealed record ReviewedCommit(int RepositoryId, string Sha, string Path);

/// <summary>What a comparison changed in all repositories, for the header of the page.</summary>
public sealed record HistoricalSummary(int ChangedRepositoryCount, GitChangesSummaryStats Stats);

/// <summary>
/// Reviews the commits of one <see cref="HistoricalMoment"/>, or the uncommitted files it stands for, with the tree, diff and preview of
/// Changes. It has its own state and shares none with the page of working changes; what it can reach is limited to what it injects here.
/// What is shown never changes by itself: about uncommitted files that changed since it says so, and the person renews them.
/// </summary>
public sealed partial class HistoricalChangesView
{
    /// <summary>A repository with more changed files starts collapsed, so that opening the view does not draw them all.</summary>
    private const int CollapsedAbove = 2000;
    private const string PreferenceKey = "graymoon.git-changes.md-view";

    private static readonly MarkdownProsePreviewMode[] Modes =
        [MarkdownProsePreviewMode.Changes, MarkdownProsePreviewMode.After, MarkdownProsePreviewMode.Before];

    [Inject] private IHistoricalChangesReadService Reader { get; set; } = default!;
    [Inject] private IUncommittedChangesReadService Uncommitted { get; set; } = default!;
    [Inject] private HistoricalMarkdownRenderer Renderer { get; set; } = default!;
    [Inject] private WorkerNoticeService WorkerNotice { get; set; } = default!;
    [Inject] private IToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private ILogger<HistoricalChangesView> Logger { get; set; } = default!;

    [Parameter, EditorRequired] public HistoricalMoment Moment { get; set; } = default!;
    [Parameter] public HistoricalComparison Comparison { get; set; }
    [Parameter] public EventCallback<HistoricalComparison> ComparisonChanged { get; set; }

    /// <summary>Whatever the search shows. Null while it is not known what changed.</summary>
    [Parameter] public EventCallback<HistoricalSummary?> SummaryChanged { get; set; }

    /// <summary>The text of the page's search box.</summary>
    [Parameter] public string? FilterQuery { get; set; }

    /// <summary>Selected as soon as its repository is read, when it is one of the changed files. Read when the moment changes.</summary>
    [Parameter] public HistoricalFileKey? InitialFile { get; set; }

    /// <summary>For uncommitted files: the last commit that the text of <see cref="InitialFile"/> was of when the person read it. Without it, it cannot be said what became of a file that is gone.</summary>
    [Parameter] public string? InitialFileSha { get; set; }

    /// <summary>A file that is gone and that the view speaks of stays the selected one for the page.</summary>
    [Parameter] public EventCallback<HistoricalFileKey?> SelectedFileChanged { get; set; }

    /// <summary>The same as <see cref="InitialFileSha"/>, of the file that is selected.</summary>
    [Parameter] public EventCallback<string?> FileShaChanged { get; set; }

    /// <summary>The keys of the folders that are closed when the moment opens. Null: nobody chose, and only a repository with many files is closed.</summary>
    [Parameter] public IReadOnlyCollection<string>? InitialClosed { get; set; }

    /// <summary>All closed folders, when the person closed or opened one.</summary>
    [Parameter] public EventCallback<IReadOnlyCollection<string>> ClosedChanged { get; set; }

    /// <summary>The branch was rewritten since; the commit stays on screen for as long as Git has it.</summary>
    [Parameter] public bool IsNoLongerOnBranch { get; set; }
    [Parameter] public EventCallback OnBackToActivity { get; set; }

    /// <summary>For uncommitted files: another text when the stored list or the last commit of the repository can be another one.</summary>
    [Parameter] public string? Newest { get; set; }
    [Parameter] public EventCallback<ReviewedCommit> OnReviewCommit { get; set; }

    /// <summary>Every answer so far, in the order they came in.</summary>
    private readonly List<HistoricalRepositoryChanges> _loaded = [];
    private readonly Dictionary<int, List<GitChangesTreeRow>> _rowsOf = [];

    // For the steps from file to file: a comparison can have tens of thousands, and a held key asks for them each time. Null until they are asked for.
    private List<GitChangesTreeRow>? _files;
    private HashSet<string>? _found;
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private List<GitChangesTreeRow> _rows = [];

    /// <summary>The files that the search finds, also in folders that are closed; all without a search.</summary>
    private int _shownFileCount;
    private HistoricalMoment? _shownMoment;
    private HistoricalComparison _shownComparison;
    private string? _shownFilter;
    private bool _areFoldersChosen;
    private bool _isLoading;
    private string? _loadError;
    private HistoricalFileKey? _wanted;

    private Selection? _selected;

    /// <summary>The uncommitted file that was asked for and is not in the list. Nothing is selected then, and the line above the text says what became of it.</summary>
    private HistoricalFileKey? _missed;
    private HistoricalFileKey? FileOfTheNews => KeyOf(_selected?.File) ?? _missed;

    /// <summary>The tree still has to scroll to <see cref="_selected"/>.</summary>
    private bool _isRevealing;
    private int _revealAttempts;
    private GitRevisionFileDiff? _diff;
    private Linked? _linked;
    private readonly Stack<(Selection File, Linked? Linked)> _back = new();
    private bool _isDiffLoading;

    /// <summary>There was no Worker to read it. The Worker card says so, and the pane only that the diff is not there yet.</summary>
    private bool _isDiffNotRead;
    private string? _diffError;
    private bool _isPreviewLoading;
    private string? _previewError;
    private bool _preferPreview = true;
    private MarkdownProsePreviewMode _preferredMode;
    private bool _isPreferenceLoaded;
    private bool _expanded;

    /// <summary>What happened to the uncommitted files since they were read; null when nothing did.</summary>
    private News? _news;
    private string? _shownNewest;

    /// <summary>The last commit and the mark of the selected file that the shown text is known to be of; of a missed file the commit only.</summary>
    private (string? Sha, string? Mark) _seen;
    private bool _isCheckingNews;
    private bool _isNewsOwed;
    private bool _isRefreshing;
    private HistoricalMarkdownRenderer? _uncommittedRenderer;

    private GitDiffViewer? _diffViewer;
    private MarkdownDiffViewer? _markdownViewer;

    /// <summary>Each is replaced when its work starts again, so that an answer that comes late finds itself cancelled.</summary>
    private CancellationTokenSource _load = new();
    private CancellationTokenSource _file = new();
    private CancellationTokenSource _content = new();

    /// <summary>One at a time: two calls that wait for a viewer to start could otherwise reach it in the wrong order.</summary>
    private readonly SemaphoreSlim _viewers = new(1, 1);
    private bool _disposed;

    private sealed record Selection(GitChangesTreeRow Row, HistoricalFile File);

    /// <summary>A document that a link opened and that the comparison does not change.</summary>
    private sealed record Linked(HistoricalSide Side, string Text);

    /// <param name="Refresh">What the button that renews says; null when there is nothing newer.</param>
    /// <param name="Sha">The commit that took the changes.</param>
    /// <param name="Path">The path of the file in that commit.</param>
    private sealed record News(string Text, string? Refresh = null, string? Sha = null, string? Path = null);

    private static readonly News FileChanged = new("This file changed.", "Refresh");
    private static readonly News FileUnknown = new("It is not known now whether this file changed.", "Refresh");
    private static readonly News ListChanged = new("The list of files changed.", "Refresh");
    private static readonly News Unknown = new("The status of the files is not known now. What is shown can be out of date.");

    private IReviewSource Source => Moment.IsUncommitted ? Uncommitted : Reader;
    private HistoricalMarkdownRenderer Documents => Moment.IsUncommitted ? _uncommittedRenderer ??= Renderer.ReadingFrom(Uncommitted) : Renderer;

    private HistoricalComparison Shown => Moment.IsWorkspaceMoment ? Comparison : HistoricalComparison.ThisCommit;

    private List<HistoricalRepositoryChanges> Failed => _loaded.Where(l => l.Outcome != HistoricalOutcome.Ok).ToList();
    private List<HistoricalRepositoryChanges> Unreadable => Failed.Where(f => f.Outcome != HistoricalOutcome.WorkerUnavailable).ToList();
    private List<HistoricalRepositoryChanges> NotRead => Failed.Where(f => f.Outcome == HistoricalOutcome.WorkerUnavailable).ToList();
    private int FileCount => _loaded.Sum(l => l.Files.Count);
    private bool HasFiles => _loaded.Any(l => l.Files.Count > 0);

    /// <summary>Nothing changed is an answer only when all of it was compared.</summary>
    private HistoricalSummary? Summary => HasFiles || (!_isLoading && _loadError is null && WhyUnknown is null)
        ? new(_loaded.Count(l => l.Files.Count > 0),
            new GitChangesSummaryStats(GitChangesSummaryStats.ChipsOf(_loaded.SelectMany(l => l.Files).CountBy(f => f.Kind).ToDictionary()), 0, 0, HasLineStats: false))
        : null;
    private List<HistoricalRepository> Incomplete => Moment.Repositories.Where(r => r.Notice is not null).ToList();
    private List<string> Merged => Moment.Repositories.Where(r => r.IntegrationMergeCount > 0).Select(r => r.Name).ToList();

    private bool HasStrips => IsNoLongerOnBranch
        || (Moment.Commit.IsParentMissing && Shown == HistoricalComparison.ThisCommit)
        || Unreadable.Count > 0
        || (Shown == HistoricalComparison.BranchToHere && (Incomplete.Count > 0 || Merged.Count > 0));

    private string LoadingText => Moment.IsUncommitted ? "Reading the files..." : Shown == HistoricalComparison.ThisCommit
        ? "Reading the commit..."
        : $"Reading {_loaded.Count} of {Moment.RangesOf(Shown).Count} repositories...";

    /// <summary>
    /// Why there is no file to show although it is not known that nothing changed; null when there are files, and when every
    /// comparison was made and all were empty. "No changes" is said only in the last case.
    /// </summary>
    private string? WhyUnknown
    {
        get
        {
            if (HasFiles)
                return null;
            if (Shown == HistoricalComparison.ThisCommit && Moment.Commit.IsParentMissing)
                return "The files of this commit are not known.";
            var ranges = Moment.RangesOf(Shown);
            if (ranges.Count == 0)
                return "There is nothing that can be compared.";
            if (!ranges.All(r => _loaded.Any(l => l.Range.RepositoryId == r.RepositoryId && l.Outcome == HistoricalOutcome.Ok)))
                return "Not every repository could be compared.";
            return Shown == HistoricalComparison.BranchToHere && Incomplete.Count > 0 ? "Nothing changed in the part of the history that is known." : null;
        }
    }

    private string NoLongerOnBranchText => Failed.Any(f => f.Outcome == HistoricalOutcome.CommitGone)
        ? "The branch was rewritten, and Git no longer has the commit."
        : "The branch was rewritten. The commit can be reviewed until Git removes it.";

    /// <summary>What to know about the comparison, from the list and from the content.</summary>
    private string? Note =>
        string.Join(" ", new[] { _selected is { } selected ? UncommittedOf(selected.File)?.Note : null, _diff?.Note }.OfType<string>()) is { Length: > 0 } note ? note : null;

    private bool HasText => _linked is not null || _diff?.Document.State is GitDiffContentState.Normal or GitDiffContentState.NewFile or GitDiffContentState.DeletedFile;
    private bool IsMarkdown => _linked is not null || (_selected is not null && MarkdownLinkResolver.IsMarkdownPath(_selected.File.Change.Path));
    private bool IsReady => _selected is not null && !_isDiffLoading && !_isDiffNotRead && _diffError is null && HasText;
    private bool ShowPreview => IsReady && IsMarkdown && (_linked is not null || _preferPreview);
    private bool ShowSource => IsReady && !ShowPreview;

    /// <summary>The mode that is shown: the preferred one, or After or Before for a file that has only that side.</summary>
    private MarkdownProsePreviewMode Mode => IsAvailable(_preferredMode) ? _preferredMode
        : _selected?.File.Before is null ? MarkdownProsePreviewMode.After
        : MarkdownProsePreviewMode.Changes;

    private bool IsAvailable(MarkdownProsePreviewMode mode) => _selected?.File is { } file && mode switch
    {
        MarkdownProsePreviewMode.Before => file.Before is not null,
        MarkdownProsePreviewMode.After => file.After is not null,
        _ => file.Before is not null,
    };

    /// <summary>The document in the preview. With both sides in it, the one after; a link of the other side is marked.</summary>
    private HistoricalSide? PreviewSide => _linked?.Side
        ?? (_selected?.File is { } file ? Mode == MarkdownProsePreviewMode.Before ? file.Before : file.After ?? file.Before : null);

    private string BeforeLabel => _selected?.File.Range is not { } range ? string.Empty
        : range.FromSha is not { } from ? "(nothing before)"
        : Moment.IsUncommitted ? $"({Short(from)}, last commit)"
        : Shown == HistoricalComparison.ThisCommit ? $"({Short(from)}, parent)" : $"({Short(from)}, start of the branch)";

    private string AfterLabel => _selected is not { } selected ? string.Empty : Moment.IsUncommitted ? "(not committed)" : $"({Short(selected.File.Range.ToSha)})";

    private string PreviewLabel => _linked is { } linked ? $"({(linked.Side.Sha == HistoricalRange.Folder ? "in the folder" : $"at {Short(linked.Side.Sha)}")}, not changed here)"
        : Mode == MarkdownProsePreviewMode.Before ? BeforeLabel : AfterLabel;

    private string ExpandLabel => _expanded ? "Show file tree" : "Hide file tree for wider review";
    private string ExpandIcon => _expanded ? "bi-fullscreen-exit" : "bi-arrows-fullscreen";

    protected override async Task OnParametersSetAsync()
    {
        // By value: a page that makes the same moment again on every render changes nothing.
        if (Moment != _shownMoment || Shown != _shownComparison)
        {
            if (Moment != _shownMoment)
            {
                _collapsed.Clear();
                _collapsed.UnionWith(InitialClosed ?? []);
                _areFoldersChosen = InitialClosed is not null;
                _wanted = InitialFile;
            }

            _wanted ??= KeyOf(_selected?.File);
            _shownMoment = Moment;
            _shownComparison = Shown;
            _shownFilter = FilterQuery;
            _shownNewest = Newest;
            await LoadAsync();
            return;
        }

        if (FilterQuery != _shownFilter)
        {
            _shownFilter = FilterQuery;
            _rowsOf.Clear();
            _found = null;
            BuildRows();
        }

        if (Newest != _shownNewest)
        {
            _shownNewest = Newest;
            await CheckNewsAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // A file that was ready before the viewers were there.
        if (firstRender && IsReady)
            await ShowContentAsync();
        await RevealSelectionAsync();
    }

    // ---- the tree

    private async Task LoadAsync()
    {
        var selecting = await ReadTreeAsync();
        await selecting;
        // The list can be another one since it was read, and a check that came meanwhile had nothing to compare it with.
        await CheckNewsAsync();
    }

    /// <returns>The selection of the file that was asked for. It goes on beside the reads, and its errors are those of the load.</returns>
    private async Task<Task> ReadTreeAsync()
    {
        var selecting = Task.CompletedTask;
        var cancellation = Restart(ref _load);
        _loaded.Clear();
        _rowsOf.Clear();
        (_files, _found) = (null, null);
        _rows = [];
        _loadError = null;
        _isLoading = true;
        ClearSelection();
        await SummaryChanged.InvokeAsync(null);
        try
        {
            await foreach (var answer in Source.GetChangeTreeAsync(Moment, Shown, cancellation))
            {
                if (cancellation.IsCancellationRequested)
                    return selecting;
                _loaded.Add(answer);
                (_files, _found) = (null, null);
                if (answer.Files.Count > CollapsedAbove && !_areFoldersChosen)
                    _collapsed.Add(RepositoryKey(answer.Range.RepositoryId));
                BuildRows();
                if (_wanted is { } wanted && wanted.RepositoryId == answer.Range.RepositoryId)
                {
                    if (FindRow(answer, wanted.Path) is { } row)
                        selecting = SelectRowAsync(row, reveal: true);
                }

                StateHasChanged();
                if (answer.Files.Count > 0)
                    await SummaryChanged.InvokeAsync(Summary);
            }
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested)
        {
            Logger.LogDebug(ex, "A read of historical changes was replaced");
            return selecting;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Historical changes could not be read. Workspace={WorkspaceId}, ContextId={ContextId}", Moment.WorkspaceId, Moment.ContextId.Value);
            _loadError = $"The {(Moment.IsUncommitted ? "files" : "commit")} could not be read. See the log for details.";
        }

        if (cancellation.IsCancellationRequested)
            return selecting;
        _isLoading = false;
        if (!HasFiles)
            await SummaryChanged.InvokeAsync(Summary);
        // The card says why; here is only what is missing.
        if (NotRead.Count > 0)
            WorkerNotice.RefuseIfUnavailable();
        StateHasChanged();
        // The page took the counts meanwhile, and what is wanted can be of another moment by now.
        if (cancellation.IsCancellationRequested)
            return selecting;
        // A repository that could not be read can still have the file: it is selected after "Try again".
        if (_wanted is null || Failed.Count > 0 || _loadError is not null)
            return selecting;
        var missed = _wanted;
        _wanted = null;
        if (Moment.IsUncommitted)
        {
            _missed = missed;
            _seen = (InitialFileSha, null);
            return selecting;
        }

        await SelectedFileChanged.InvokeAsync(null);
        return selecting;
    }

    private Task RetryAsync()
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;
        _wanted ??= KeyOf(_selected?.File);
        // What was read already comes from memory.
        return LoadAsync();
    }

    private void BuildRows()
    {
        _rows = _loaded
            .Where(l => l.Files.Count > 0)
            .OrderBy(l => l.Range.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .SelectMany(l => _rowsOf.TryGetValue(l.Range.RepositoryId, out var rows) ? rows : _rowsOf[l.Range.RepositoryId] = RowsOf(l, _collapsed, FilterQuery))
            .ToList();
        _shownFileCount = Found?.Count ?? FileCount;
    }

    /// <summary>Every file in the order of the list, also those that the search hides.</summary>
    private List<GitChangesTreeRow> AllFiles => _files ??= _loaded
        .Where(l => l.Files.Count > 0)
        .OrderBy(l => l.Range.RepositoryName, StringComparer.OrdinalIgnoreCase)
        .SelectMany(l => RowsOf(l, NothingCollapsed, search: null))
        .Where(r => r.Kind == GitChangesTreeRowKind.File)
        .ToList();

    /// <summary>The keys of the files that the search finds. Null without a search.</summary>
    private HashSet<string>? Found => string.IsNullOrWhiteSpace(FilterQuery) ? null
        : _found ??= _loaded.SelectMany(AllRowsOf).Where(r => r.Kind == GitChangesTreeRowKind.File).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The rows of the tree of Changes for one repository, without its "Changed" heading. The kind of change is where that
    /// tree has it for a file that is not staged, and <see cref="GitChangesTreeRow.WorkspaceRepositoryId"/> holds the id of
    /// the repository: here it only tells the rows of two repositories apart.
    /// </summary>
    private List<GitChangesTreeRow> RowsOf(HistoricalRepositoryChanges changes, IReadOnlySet<string> collapsed, string? search) =>
        GitChangesTreeBuilder.Build(
                new WorkspaceGitChangesView
                {
                    WorkspaceId = Moment.WorkspaceId,
                    Repositories =
                    [
                        new WorkspaceGitChangesRepositoryView
                        {
                            WorkspaceRepositoryId = changes.Range.RepositoryId,
                            RepositoryId = changes.Range.RepositoryId,
                            RepositoryName = changes.Range.RepositoryName,
                            ChangedCount = changes.Files.Count,
                            Changes = changes.Files
                                .Select(f => new WorkspaceGitChangeEntryView { Path = f.Path, OriginalPath = f.OriginalPath, WorktreeChange = f.Kind, IsTracked = true })
                                .ToList(),
                        },
                    ],
                },
                search,
                collapsed)
            .Where(r => r.Kind != GitChangesTreeRowKind.Section)
            .Select(r => r with { Depth = r.Depth - 1 })
            .ToList();

    private static string RepositoryKey(int repositoryId) => $"changed/{repositoryId}";

    private Task ToggleExpanded(GitChangesTreeRow row)
    {
        if (!_collapsed.Remove(row.Key))
            _collapsed.Add(row.Key);
        _rowsOf.Remove(row.WorkspaceRepositoryId);
        BuildRows();
        return ClosedChanged.InvokeAsync([.. _collapsed]);
    }

    /// <summary>
    /// Scrolls the tree to a file that was not selected by a click in it. As in the working changes it goes by the index of the
    /// row, which need not be in the page yet, and it is tried again on the next renders until the row is in view.
    /// </summary>
    private async Task RevealSelectionAsync()
    {
        const int MaxAttempts = 12;
        if (!_isRevealing || _disposed || _selected is not { } selected)
            return;

        var index = _rows.FindIndex(r => r.Key == selected.Row.Key);
        var isInView = false;
        try
        {
            if (index >= 0)
                isInView = await Js.InvokeAsync<bool>("scrollSelectedGitChangesRowIntoView", index, FileTree.RowHeightPx);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The tree could not be scrolled to the selected file");
            _isRevealing = false;
            return;
        }

        // While repositories still come in, their rows can push the file out of view again.
        if (ReferenceEquals(_selected, selected) && !_isLoading && (isInView || ++_revealAttempts >= MaxAttempts))
            _isRevealing = false;
    }

    /// <summary>The row of a changed file. Also of one that the search hides: it is there, and only the tree does not show it.</summary>
    private GitChangesTreeRow? FindRow(HistoricalRepositoryChanges changes, string path) =>
        changes.Files.Any(f => f.Path == path)
            ? RowsOf(changes, NothingCollapsed, search: null).FirstOrDefault(r => r.Kind == GitChangesTreeRowKind.File && r.FilePath == path)
            : null;

    private static readonly IReadOnlySet<string> NothingCollapsed = new HashSet<string>();

    private List<GitChangesTreeRow> AllRowsOf(HistoricalRepositoryChanges changes) => RowsOf(changes, NothingCollapsed, FilterQuery);

    /// <summary>Paths in the repository: what a commit has is at no place on this computer.</summary>
    private async Task CopyPathAsync(GitChangesTreeRow row)
    {
        var prefix = row.Kind == GitChangesTreeRowKind.Folder ? GitChangesTreeBuilder.FolderRelativePathOf(row) + "/" : string.Empty;
        var paths = row.Kind == GitChangesTreeRowKind.File
            ? [row.FilePath!]
            : _loaded.Where(l => l.Range.RepositoryId == row.WorkspaceRepositoryId)
                .SelectMany(l => l.Files.Select(f => f.Path))
                .Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();
        try
        {
            await Js.InvokeVoidAsync("navigator.clipboard.writeText", string.Join('\n', paths));
            Toasts.Show(paths.Count == 1 ? "Path copied to the clipboard" : $"{paths.Count} paths copied to the clipboard");
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Clipboard copy failed for historical path(s)");
            Toasts.ShowError("Could not copy to clipboard.");
        }
    }

    // ---- the file

    private void ClearSelection()
    {
        _ = Restart(ref _file);
        _ = Restart(ref _content);
        _back.Clear();
        _selected = null;
        _missed = null;
        _linked = null;
        _diff = null;
        _diffError = null;
        _previewError = null;
        _isDiffLoading = false;
        _isDiffNotRead = false;
        _isPreviewLoading = false;
        _news = null;
    }

    private Task SelectRowAsync(GitChangesTreeRow row, bool reveal)
    {
        _back.Clear();
        return SelectAsync(row, heading: null, reveal);
    }

    /// <param name="reveal">Opens the folders of the file and scrolls to it. Not for a row that was clicked.</param>
    private async Task SelectAsync(GitChangesTreeRow row, string? heading, bool reveal, bool revealLast = false)
    {
        var changes = _loaded.FirstOrDefault(l => l.Range.RepositoryId == row.WorkspaceRepositoryId);
        if (changes?.Files.FirstOrDefault(f => f.Path == row.FilePath) is not { } change)
            return;

        var cancellation = Restart(ref _file);
        _ = Restart(ref _content);
        _wanted = null;
        var moment = Moment;
        var file = new HistoricalFile(changes.Range, change);
        _selected = new Selection(row, file);
        _missed = null;
        _news = null;
        _seen = (changes.Range.FromSha, UncommittedOf(file)?.Mark);
        _isRevealing = reveal;
        _revealAttempts = 0;
        if (reveal)
        {
            var closed = _collapsed.Count;
            _collapsed.ExceptWith(GitChangesTreeBuilder.AncestorKeysOf(row.FilePath!, row.WorkspaceRepositoryId, isStagedSection: false));
            if (_collapsed.Count != closed)
            {
                _rowsOf.Remove(row.WorkspaceRepositoryId);
                BuildRows();
            }
        }

        _linked = null;
        _diff = null;
        _diffError = null;
        _previewError = null;
        _isPreviewLoading = false;
        _isDiffNotRead = false;
        _isDiffLoading = true;
        StateHasChanged();
        await SelectedFileChanged.InvokeAsync(KeyOf(file));
        await TellFileShaAsync();
        await LoadPreferenceAsync();

        HistoricalAnswer<GitRevisionFileDiff> answer;
        try
        {
            answer = await Source.GetFileDiffAsync(moment, file, cancellation);
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested)
                return;
            Logger.LogError(ex, "A historical diff could not be read. ContextId={ContextId}", moment.ContextId.Value);
            answer = new(HistoricalOutcome.Failed, Error: "The diff could not be read. See the log for details.");
        }

        if (cancellation.IsCancellationRequested)
            return;
        _isDiffLoading = false;
        _diff = answer.Value;
        _isDiffNotRead = answer.Outcome == HistoricalOutcome.WorkerUnavailable;
        _diffError = answer.Value is null && !_isDiffNotRead ? answer.Error ?? "The diff could not be read." : null;
        if (_isDiffNotRead)
            WorkerNotice.RefuseIfUnavailable();
        StateHasChanged();
        await ShowContentAsync(heading, revealLast);
        await CheckNewsAsync();
    }

    private Task RetryDiffAsync() =>
        WorkerNotice.RefuseIfUnavailable() || _selected is not { } selected ? Task.CompletedTask : SelectAsync(selected.Row, heading: null, reveal: false);

    /// <summary>Gives what is selected to the viewer that is shown.</summary>
    /// <param name="keepPlace">It is a newer text of what the viewer has: the person goes on reading where they are.</param>
    private async Task ShowContentAsync(string? heading = null, bool revealLast = false, bool keepPlace = false)
    {
        var cancellation = Restart(ref _content);
        if (!IsReady || _selected is not { } selected)
            return;

        if (!ShowPreview)
        {
            await PushAsync(() => _diffViewer?.SetDiffAsync(_diff!.Document, revealLast, keepPlace), cancellation);
            return;
        }

        _isPreviewLoading = !keepPlace;
        _previewError = null;
        StateHasChanged();
        MarkdownProseDiffResult result;
        try
        {
            result = _linked is { } linked
                ? await Documents.RenderAsync(Moment, linked.Side, linked.Text, cancellation)
                : await Documents.RenderAsync(Moment, selected.File, _diff!.Document, Mode, cancellation);
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested)
                return;
            Logger.LogError(ex, "A historical document could not be rendered. ContextId={ContextId}", Moment.ContextId.Value);
            result = new MarkdownProseDiffResult { Success = false, ErrorMessage = "The document could not be rendered. See the log for details." };
        }

        if (cancellation.IsCancellationRequested)
            return;
        // A name for the text on screen is what lets the viewer keep the place. A commit has one text, and needs none.
        var name = Moment.IsUncommitted && _linked is null ? $"{selected.File.Range.RepositoryId}/{Mode}/{selected.File.Change.Path}" : null;
        await PushAsync(
            () => !result.Success ? _markdownViewer?.ClearAsync()
                : keepPlace && name is not null ? RenewDocumentAsync(result.Html ?? string.Empty, name)
                : _markdownViewer?.SetHtmlAsync(result.Html ?? string.Empty, heading, name),
            cancellation);
        if (cancellation.IsCancellationRequested)
            return;
        _previewError = result.Success ? null : result.ErrorMessage;
        _isPreviewLoading = false;
        StateHasChanged();
    }

    /// <summary>The person asked for it, so a selection that is in the way of an update is lost. The document keeps its place then too.</summary>
    private async Task RenewDocumentAsync(string html, string name)
    {
        if (_markdownViewer is { } viewer && !await viewer.UpdateHtmlAsync(html, name))
            await viewer.SetHtmlAsync(html, headingId: null, name);
    }

    private async Task PushAsync(Func<Task?> push, CancellationToken cancellation)
    {
        try
        {
            await _viewers.WaitAsync(cancellation);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (!cancellation.IsCancellationRequested && push() is { } pushing)
                await pushing;
        }
        finally
        {
            if (!_disposed)
                _viewers.Release();
        }
    }

    // ---- uncommitted files that change while they are reviewed

    private UncommittedFile? UncommittedOf(HistoricalFile file) =>
        _loaded.Find(l => l.Range.RepositoryId == file.Range.RepositoryId)?.Uncommitted.GetValueOrDefault(file.Change.Path);

    private async Task<HistoricalRepositoryChanges?> ReadUncommittedAsync(HistoricalMoment moment, CancellationToken cancellationToken)
    {
        await foreach (var answer in Uncommitted.GetChangeTreeAsync(moment, HistoricalComparison.ThisCommit, cancellationToken))
            return answer;
        return null;
    }

    /// <summary>Says what happened since. Nothing that is shown changes. A call while it runs is one more look at the end.</summary>
    private async Task CheckNewsAsync()
    {
        _isNewsOwed = true;
        if (_isCheckingNews)
            return;

        _isCheckingNews = true;
        try
        {
            // What is being read now is looked at when it is there.
            while (_isNewsOwed && !_disposed && Moment.IsUncommitted && _loaded.Count > 0 && !_isLoading && !_isDiffLoading)
            {
                _isNewsOwed = false;
                var (moment, selected, diff, list, cancellation) = (Moment, _selected, _diff, _loaded[0], _file.Token);
                News? news;
                try
                {
                    news = await FindNewsAsync(moment, list, selected, diff, cancellation);
                }
                catch (Exception ex)
                {
                    if (cancellation.IsCancellationRequested)
                        continue;
                    Logger.LogError(ex, "It could not be checked whether uncommitted files changed. ContextId={ContextId}", moment.ContextId.Value);
                    news = Unknown;
                }

                // Something else is shown by now, and that is looked at on its own.
                if (_disposed || cancellation.IsCancellationRequested || Moment != moment || !ReferenceEquals(_loaded.FirstOrDefault(), list) || _selected != selected || _news == news)
                    continue;
                _news = news;
                StateHasChanged();
            }
        }
        finally
        {
            _isCheckingNews = false;
        }
    }

    private Task TellFileShaAsync() => Moment.IsUncommitted ? FileShaChanged.InvokeAsync(_seen.Sha) : Task.CompletedTask;

    private async Task<News?> FindNewsAsync(
        HistoricalMoment moment, HistoricalRepositoryChanges shown, Selection? selected, GitRevisionFileDiff? diff, CancellationToken cancellationToken)
    {
        var asked = FileOfTheNews;
        if (await ReadUncommittedAsync(moment, cancellationToken) is not { } now)
            return Unknown;
        if (now.Outcome != HistoricalOutcome.Ok)
            return shown.Outcome == HistoricalOutcome.Ok ? new($"{now.Range.RepositoryName}: {now.Error} What is shown can be out of date.") : null;
        var list = shown.Outcome == now.Outcome && shown.Files.ToHashSet().SetEquals(now.Files) ? null : ListChanged;
        if (asked is null)
            return list;

        var path = asked.Path;
        var file = now.Uncommitted.GetValueOrDefault(path);
        var sha = now.Range.FromSha;
        // Nobody read a missed file without a commit, so any old commit of it could be meant.
        var end = selected is null && _seen.Sha is null ? null : await Uncommitted.FindEndAsync(moment, path, _seen.Sha, sha, cancellationToken);
        if (end is not null)
            return file is null ? new("This file was committed.", Sha: end.Sha, Path: end.Path) : new("This file was committed, and it has new changes.", "Show the new changes", end.Sha, end.Path);
        if (file is null)
        {
            return FindRenamed(now, selected?.File.Change.OriginalPath ?? path) is { } renamed ? new($"This file was renamed to {renamed.Path}.", "Refresh")
                // Discarded, stashed, or a new file that was moved: Git does not say which.
                : new("This file has no uncommitted changes any more.", "Refresh");
        }

        if (_seen == (sha, file.Mark))
            return list;
        if (_news == FileChanged || selected is null)
            return FileChanged;

        // A save that a scan saw only now can be in the text already, and another commit or a touched file need not change it.
        var newest = await Uncommitted.GetFileDiffAsync(moment, new HistoricalFile(now.Range, now.Files.First(f => f.Path == path)), cancellationToken);
        if (newest.Value is null)
            return diff is null ? list : FileUnknown;
        if (newest.Value.Document != diff?.Document)
            return FileChanged;
        if (_selected == selected && ReferenceEquals(_diff, diff))
        {
            _seen = (sha, file.Mark);
            await TellFileShaAsync();
        }

        return list;
    }

    private static GitRevisionFileChange? FindRenamed(HistoricalRepositoryChanges now, string path) =>
        now.Files.FirstOrDefault(f => f.Kind == GitChangeKind.Renamed && f.OriginalPath == path);

    /// <summary>The person asked for the newest list and text. What is shown stays until both are there, and when one cannot be read.</summary>
    private async Task RefreshAsync()
    {
        if (_isRefreshing || WorkerNotice.RefuseIfUnavailable())
            return;

        _isRefreshing = true;
        var (moment, selected, asked, cancellation) = (Moment, _selected, FileOfTheNews, _file.Token);
        try
        {
            var now = await ReadUncommittedAsync(moment, cancellation);
            if (cancellation.IsCancellationRequested)
                return;
            if (now is not { Outcome: HistoricalOutcome.Ok })
            {
                Toasts.ShowError(now?.Error ?? "The files could not be read.");
                return;
            }

            var change = asked is null ? null : now.Files.FirstOrDefault(f => f.Path == asked.Path) ?? FindRenamed(now, selected?.File.Change.OriginalPath ?? asked.Path);
            HistoricalAnswer<GitRevisionFileDiff>? answer = null;
            if (change is not null)
            {
                answer = await Uncommitted.GetFileDiffAsync(moment, new HistoricalFile(now.Range, change), cancellation);
                if (cancellation.IsCancellationRequested)
                    return;
                if (answer.Value is null)
                {
                    Toasts.ShowError(Said(answer.Error) ?? "The file could not be read.");
                    return;
                }
            }

            _loaded.Clear();
            _loaded.Add(now);
            _rowsOf.Clear();
            (_files, _found) = (null, null);
            BuildRows();
            var row = change is null ? null : FindRow(now, change.Path);
            if (row is null)
                ClearSelection();
            else
                ShowNewest(new Selection(row, new HistoricalFile(now.Range, change!)), answer!.Value!);
            // To close the file ended its reads, this one with them. From here on it is about what is shown now.
            cancellation = _file.Token;
            StateHasChanged();
            await SummaryChanged.InvokeAsync(Summary);
            if (cancellation.IsCancellationRequested)
                return;
            if (asked is not null && KeyOf(_selected?.File) != asked)
                await SelectedFileChanged.InvokeAsync(KeyOf(_selected?.File));
            if (_selected is not null)
                await TellFileShaAsync();
            if (cancellation.IsCancellationRequested)
                return;
            await ShowContentAsync(keepPlace: true);
            await CheckNewsAsync();
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested)
                return;
            Logger.LogError(ex, "Uncommitted files could not be read again. ContextId={ContextId}", moment.ContextId.Value);
            Toasts.ShowError("The files could not be read. See the log for details.");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ShowNewest(Selection selected, GitRevisionFileDiff diff)
    {
        _back.Clear();
        _linked = null;
        _selected = selected;
        _missed = null;
        _diff = diff;
        _diffError = _previewError = null;
        _isDiffNotRead = false;
        _news = null;
        _seen = (selected.File.Range.FromSha, UncommittedOf(selected.File)?.Mark);
    }

    private Task SetPreviewAsync(bool preview)
    {
        _preferPreview = preview;
        return ApplyPreferenceAsync();
    }

    private Task SetModeAsync(MarkdownProsePreviewMode mode)
    {
        _preferredMode = mode;
        return ApplyPreferenceAsync();
    }

    private async Task ApplyPreferenceAsync()
    {
        await ShowContentAsync();
        try
        {
            // The same preference as the view of working changes.
            await Js.InvokeVoidAsync("graymoonStorageSet", PreferenceKey, JsonSerializer.Serialize(new
            {
                surface = _preferPreview ? "preview" : "source",
                previewMode = _preferredMode.ToString().ToLowerInvariant(),
            }));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The preview preference was not saved");
        }
    }

    private async Task LoadPreferenceAsync()
    {
        if (_isPreferenceLoaded)
            return;
        _isPreferenceLoaded = true;
        try
        {
            if (await Js.InvokeAsync<string?>("graymoonStorageGet", PreferenceKey) is not { Length: > 0 } saved)
                return;
            using var preference = JsonDocument.Parse(saved);
            if (preference.RootElement.TryGetProperty("surface", out var surface))
                _preferPreview = surface.GetString() != "source";
            if (preference.RootElement.TryGetProperty("previewMode", out var mode) && Enum.TryParse<MarkdownProsePreviewMode>(mode.GetString(), ignoreCase: true, out var parsed))
                _preferredMode = parsed;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The preview preference was not read");
        }
    }

    private Task ZoomAsync(string action) => _markdownViewer?.ZoomAsync(action) ?? Task.CompletedTask;

    private void ToggleExpandedReview() => _expanded = !_expanded;

    /// <summary>The tree comes back from a wider review. False when it was there.</summary>
    public bool ShowTree()
    {
        if (!_expanded)
            return false;
        _expanded = false;
        StateHasChanged();
        return true;
    }

    // ---- links of a document

    /// <summary>
    /// Follows a link inside the commit and side the document is of: to a file of the comparison, or to the file as that
    /// commit has it. Links with a scheme or a host do not come here; the browser opens them in a new tab.
    /// </summary>
    private async Task OpenLinkAsync(string href)
    {
        if (_selected is not { } selected || PreviewSide is not { } shown)
            return;
        var isBefore = _linked is null && Mode == MarkdownProsePreviewMode.Changes && Documents.IsBeforeLink(href);
        var current = isBefore ? selected.File.Before ?? shown : shown;
        var target = MarkdownLinkResolver.Resolve(current.Path, href);
        switch (target.Kind)
        {
            case MarkdownLinkKind.Markdown when target.FilePath != current.Path:
                await OpenDocumentAsync(selected, current with { Path = target.FilePath! }, target.Fragment);
                return;
            case MarkdownLinkKind.Markdown or MarkdownLinkKind.Heading:
                if (target.Fragment is { } heading && _markdownViewer is not null)
                    await _markdownViewer.ScrollToHeadingAsync(heading);
                return;
            case MarkdownLinkKind.NotMarkdown:
                Toasts.Show($"{target.FilePath} is not a markdown file, so it does not open in the Preview.");
                return;
            case MarkdownLinkKind.OutsideRepository:
                Toasts.Show("The link points outside the repository.");
                return;
        }
    }

    private async Task OpenDocumentAsync(Selection from, HistoricalSide side, string? heading)
    {
        var cameFrom = (from, _linked);
        var changes = _loaded.FirstOrDefault(l => l.Range.RepositoryId == side.RepositoryId);
        var changed = changes?.Files.Select(f => new HistoricalFile(changes.Range, f))
            .FirstOrDefault(f => (side.Kind == HistoricalSideKind.Before ? f.Before : f.After) == side);
        if (changed is not null && FindRow(changes!, changed.Change.Path) is { } row)
        {
            _back.Push(cameFrom);
            await SelectAsync(row, heading, reveal: true);
            return;
        }

        // The document on screen stays until the new one is there; another link or another file replaces this read.
        var cancellation = Restart(ref _content);
        _isPreviewLoading = true;
        HistoricalAnswer<HistoricalFileContent> answer;
        try
        {
            answer = await Source.GetFileAsync(Moment, side, cancellation);
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested)
                return;
            Logger.LogError(ex, "A linked historical document could not be read. ContextId={ContextId}", Moment.ContextId.Value);
            answer = new(HistoricalOutcome.Failed, Error: "The document could not be read. See the log for details.");
        }

        if (cancellation.IsCancellationRequested)
            return;
        _isPreviewLoading = false;
        if (answer.Value is not { } file)
        {
            Toasts.ShowError(answer.Error ?? "The document could not be read.");
            return;
        }

        if (RevisionAssetSource.IsLfsPointer(file.Bytes))
        {
            Toasts.Show($"{side.Path} is kept in Git LFS, and only a pointer to it is here.");
            return;
        }

        _back.Push(cameFrom);
        using var reader = new StreamReader(new MemoryStream(file.Bytes), Encoding.UTF8);
        _linked = new Linked(side, await reader.ReadToEndAsync(CancellationToken.None));
        StateHasChanged();
        await ShowContentAsync(heading);
    }

    private async Task GoBackAsync()
    {
        if (!_back.TryPop(out var previous))
            return;
        if (previous.File != _selected || _diff is null)
        {
            await SelectAsync(previous.File.Row, heading: null, reveal: true);
            if (_selected != previous.File)
                return;
        }

        _linked = previous.Linked;
        StateHasChanged();
        await ShowContentAsync();
    }

    // ---- next and previous change, for the buttons and keys of the page

    public Task GoToNextChangeAsync() => StepAsync(+1);

    public Task GoToPreviousChangeAsync() => StepAsync(-1);

    /// <summary>To the next change of the file, and from the last one to the next file under the filter. The filter can hide the file itself.</summary>
    private async Task StepAsync(int direction)
    {
        if (_linked is null && IsReady && (!ShowPreview || Mode == MarkdownProsePreviewMode.Changes))
        {
            var moved = (ShowPreview, direction) switch
            {
                (true, > 0) when _markdownViewer is not null => await _markdownViewer.GoToNextChangeAsync(),
                (true, _) when _markdownViewer is not null => await _markdownViewer.GoToPreviousChangeAsync(),
                (_, > 0) when _diffViewer is not null => await _diffViewer.GoToNextChangeAsync(),
                _ when _diffViewer is not null => await _diffViewer.GoToPreviousChangeAsync(),
                _ => false,
            };
            if (moved)
                return;
        }

        var (files, found) = (AllFiles, Found);
        var next = _selected is { } selected
            ? files.FindIndex(r => r.Key == selected.Row.Key) is var at and >= 0 ? at + direction : -1
            : direction > 0 ? 0 : files.Count - 1;
        while (found is not null && next >= 0 && next < files.Count && !found.Contains(files[next].Key))
            next += direction;
        if (next < 0 || next >= files.Count)
            return;
        _back.Clear();
        await SelectAsync(files[next], heading: null, reveal: true, revealLast: direction < 0);
        StateHasChanged();
    }

    // ---- helpers

    /// <summary>The key of a file, as <see cref="InitialFile"/> takes it.</summary>
    private static HistoricalFileKey? KeyOf(HistoricalFile? file) => file is null ? null : new(file.Range.RepositoryId, file.Change.Path);

    /// <summary>The view can be left while something runs. What still starts work after that gets a token that is cancelled already.</summary>
    private CancellationToken Restart(ref CancellationTokenSource source)
    {
        if (_disposed)
            return new CancellationToken(canceled: true);
        source.Cancel();
        source.Dispose();
        source = new CancellationTokenSource();
        return source.Token;
    }

    /// <summary>
    /// A callout whose text says that the Worker is not connected is not shown, because the Worker card says it. What a
    /// repository failed with can sound like that, and the repository must stay on the page.
    /// </summary>
    private static string? Said(string? reason) => MessageText.IsWorkerUnavailable(reason) ? "The Worker did not answer." : reason;

    private static string AriaPressed(bool isPressed) => isPressed ? "true" : "false";
    private static string Pressed(bool isPressed) => isPressed ? "btn-secondary" : "btn-outline-secondary";
    private static string? FileNameOf(string? path) => path is null ? null : Path.GetFileName(path);
    private static string Short(string sha) => sha[..Math.Min(7, sha.Length)];
    private static string Counted(int repositories) => repositories == 1 ? "1 repository" : $"{repositories} repositories";

    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _disposed = true;
        foreach (var source in new[] { _load, _file, _content })
        {
            source.Cancel();
            source.Dispose();
        }

        _viewers.Dispose();
        return ValueTask.CompletedTask;
    }
}
