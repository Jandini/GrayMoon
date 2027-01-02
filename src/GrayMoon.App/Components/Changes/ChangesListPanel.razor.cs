using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.Changes;

public sealed partial class ChangesListPanel : IDisposable
{
    /// <summary>The element that <c>mount</c> of <c>activity-host.js</c> gets as <c>panelElement</c>.</summary>
    public ElementReference Element { get; private set; }

    [Parameter] public bool IsOpen { get; set; } = true;
    [Parameter, EditorRequired] public ChangesStop Stop { get; set; } = null!;

    /// <summary>The list of this stop. Null while it is not known which one it is: what was there stays, unless it is of another context.</summary>
    [Parameter] public IChangeListSource? Files { get; set; }

    /// <summary>The Workspace and context that the page shows now.</summary>
    [Parameter, EditorRequired] public int WorkspaceId { get; set; }
    [Parameter, EditorRequired] public WorkspaceFeatureContextId ContextId { get; set; }

    /// <summary>What the guard of a change would let pass. Off Now there is nothing, whatever this says.</summary>
    [Parameter] public ChangeListActions Actions { get; set; }

    // ---- the heads

    /// <summary>The head at Now. Null without anything to commit.</summary>
    [Parameter] public RenderFragment? CommitBox { get; set; }

    /// <summary><see cref="ChangesCommitHead.Moment"/></summary>
    [Parameter] public HistoricalMoment? Moment { get; set; }
    [Parameter] public HistoricalComparison Comparison { get; set; }
    [Parameter] public EventCallback<HistoricalComparison> ComparisonChanged { get; set; }
    [Parameter] public bool ListsCommits { get; set; }
    [Parameter] public EventCallback<bool> ListsCommitsChanged { get; set; }

    /// <summary>The details are there in the place of the list of a commit. At Now there are none: the list, the map and the messages say all of it.</summary>
    [Parameter] public bool ShowsDetails { get; set; }
    [Parameter] public EventCallback<bool> ShowsDetailsChanged { get; set; }

    // ---- what is known of Now

    [Parameter, EditorRequired] public BranchActivityNowText Now { get; set; } = null!;
    [Parameter] public EventCallback OnRetryHistory { get; set; }

    // ---- the map, for the details and the list of the commits

    [Parameter, EditorRequired] public BranchActivityReport Report { get; set; } = null!;
    [Parameter] public BranchActivityStatus? Status { get; set; }

    /// <summary>The mounted map. It is there when <see cref="IsMapReady"/>.</summary>
    [Parameter] public BranchActivityScript? Script { get; set; }
    [Parameter] public bool IsMapReady { get; set; }
    [Parameter] public string NoMapText { get; set; } = "";

    /// <summary>The file that the viewer shows; null while the map is shown.</summary>
    [Parameter] public (int RepositoryId, string Path)? OpenFile { get; set; }

    /// <summary>A file in the details, or its icon, was clicked.</summary>
    [Parameter] public EventCallback<BranchActivityFileClick> OnFileOfDetails { get; set; }

    /// <summary>"Refresh" of one repository.</summary>
    [Parameter] public EventCallback<int> OnRefresh { get; set; }

    // ---- the search of the page

    [Parameter] public string? SearchText { get; set; }
    [Parameter] public bool IsSearching { get; set; }

    /// <summary>How many uncommitted files a search in the database found.</summary>
    [Parameter] public string? SearchSummary { get; set; }

    /// <summary>What the map found for the same text, or null.</summary>
    [Parameter] public BranchActivitySearch? ShownSearch { get; set; }

    // ---- the list

    [Parameter] public GitChangesTreeRow? SelectedRow { get; set; }
    [Parameter] public GitChangesTreeReveal Reveal { get; set; }

    /// <summary><see cref="GitChangesTree.OpenFileKey"/></summary>
    [Parameter] public string? OpenFileKey { get; set; }
    [Parameter] public Func<GitChangesTreeRow, bool> IsMultiSelected { get; set; } = _ => false;
    [Parameter] public int MultiSelectionCount { get; set; }
    [Parameter] public Func<int, bool> IsMutating { get; set; } = _ => false;
    [Parameter] public Func<GitChangesTreeRow, bool, bool> IsRowMutating { get; set; } = (_, _) => false;

    /// <summary><see cref="GitChangesTree.FoundActionOf"/></summary>
    [Parameter] public Func<GitChangesTreeRow, GitChangesRowAction, GitChangesFoundAction?> FoundActionOf { get; set; } = (_, _) => null;

    [Parameter] public EventCallback<GitChangesFileSelectEventArgs> OnSelectFile { get; set; }
    [Parameter] public EventCallback<GitChangesTreeRow> OnOpenFile { get; set; }
    [Parameter] public EventCallback<GitChangesTreeRow> OnShowOnMap { get; set; }
    [Parameter] public EventCallback<GitChangesTreeRow> OnCopyPath { get; set; }
    [Parameter] public EventCallback<GitChangesStageEventArgs> OnStage { get; set; }
    [Parameter] public EventCallback<GitChangesStageEventArgs> OnUnstage { get; set; }
    [Parameter] public EventCallback<GitChangesStageEventArgs> OnUndo { get; set; }
    [Parameter] public EventCallback OnStageSelected { get; set; }
    [Parameter] public EventCallback OnUnstageSelected { get; set; }
    [Parameter] public EventCallback OnUndoSelected { get; set; }
    [Parameter] public EventCallback OnStageAll { get; set; }
    [Parameter] public EventCallback OnUnstageAll { get; set; }
    [Parameter] public EventCallback OnUndoAll { get; set; }

    private IChangeListSource? _heard;
    private IChangeListSource? _shownFiles;
    private ChangeListState? _shown;
    private bool _isKept; // the rows are those of the stop before
    private bool _isTouched; // the person opened or closed something in this list

    /// <summary>The list on the screen. Another stop has another one, which begins at its beginning. The commits that are played share one, so it stays where the person scrolled it.</summary>
    private object _tree = new();
    private int _arrivals;
    private bool _isDisposed;

    /// <summary>The stop and the list come one after the other, in any order, so both have to say it.</summary>
    private bool CanChangeFiles => Stop.IsNow && !_isKept && _shownFiles is { CanBeChanged: true };

    /// <summary>The selected file in the rows that are shown. The page can still have its row of another stop: then it is the same file of the same repository.</summary>
    private GitChangesTreeRow? Marked
    {
        get
        {
            if (SelectedRow is not { Kind: GitChangesTreeRowKind.File } selected || _shown is null || selected.IsOfCommit != _shownFiles?.CanBeChanged)
                return SelectedRow;
            var same = _shown.Rows.Where(r => r.Kind == GitChangesTreeRowKind.File && r.RepositoryId == selected.RepositoryId && r.FilePath == selected.FilePath).ToList();
            return same.Find(r => r.IsStagedSection == selected.IsStagedSection) ?? same.FirstOrDefault() ?? selected;
        }
    }

    private bool IsSearch => !string.IsNullOrWhiteSpace(SearchText);
    private bool HasNoMatch => Stop.IsNow && IsSearch && !IsSearching && !_isKept && _shown is { Phase: ChangeListPhase.Ready, Rows.Count: 0 };

    protected override void OnParametersSet()
    {
        if (!ReferenceEquals(Files, _heard))
        {
            if (_heard is not null)
                _heard.Changed -= OnFilesChanged;
            _heard = Files;
            if (_heard is not null)
                _heard.Changed += OnFilesChanged;
        }

        Take();
    }

    private void OnFilesChanged()
    {
        if (_isDisposed)
            return;
        Take();
        StateHasChanged();
    }

    /// <summary>The rows of the stop before stay until the next list has something, and never those of another context.</summary>
    private void Take()
    {
        var next = Files?.State;
        var context = new ChangeListIdentity(WorkspaceId, ContextId.Value);
        var isSame = ReferenceEquals(Files, _shownFiles);
        if (!isSame && next is null or { Phase: ChangeListPhase.Reading } && _shown is { Rows.Count: > 0 } before && context.Equals(before.Identity))
        {
            _isKept = true;
            return;
        }

        if (!isSame && !(Stop.IsPlaying && Files is CommitListSource && _shownFiles is CommitListSource))
        {
            _isTouched = false;
            _tree = new();
        }

        if (!isSame || _shown?.Arrivals != next?.Arrivals)
            _arrivals++;
        (_shownFiles, _shown, _isKept) = (Files, next is not null && context.Equals(next.Identity) ? next : null, false);
    }

    private Task ToggleDetailsAsync() => ShowsDetailsChanged.InvokeAsync(!ShowsDetails);

    private Task ToggleAsync(GitChangesTreeRow folder)
    {
        _isTouched = true;
        return Files?.ToggleAsync(folder) ?? Task.CompletedTask;
    }

    private Task RetryAsync(GitChangesTreeRow? row)
    {
        _isTouched = true;
        return Files?.RetryAsync(row) ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        _isDisposed = true;
        if (_heard is not null)
            _heard.Changed -= OnFilesChanged;
    }
}
