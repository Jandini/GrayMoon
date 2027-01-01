using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>
/// Branch Activity of one context. The map runs in the browser (<c>activity-host.js</c>) and reports what this component shows around it.
/// The page opens the context in <see cref="BranchActivityBridge"/> and says there whether Activity is in view; this component listens to the bridge itself,
/// loads newer commits, and tells it which commits were seen. A change of <see cref="ContextId"/> starts another map.
/// </summary>
/// <remarks>The scripts of <c>wwwroot/js/activity</c> have to be in the page, not prerendered: model, layout, scene, camera, playback, state, sound, renderer, host.</remarks>
public sealed partial class BranchActivityView(
    IJSRuntime js, BranchActivityBridge bridge, WorkerNoticeService workerNotice, ILogger<BranchActivityView> logger) : IAsyncDisposable
{

    [Parameter, EditorRequired] public int WorkspaceId { get; set; }
    [Parameter, EditorRequired] public WorkspaceFeatureContextId ContextId { get; set; }

    /// <summary>
    /// False while the page shows something else in place of the map and keeps it, for example the review of a moment. Nothing is loaded or drawn then, and
    /// everything is as it was afterwards. The page hides the element around this component.
    /// </summary>
    [Parameter] public bool IsShown { get; set; } = true;

    /// <summary>
    /// The element of the timeline for the map with this number, which the page renders outside of this component. Null while it is not in the page; no map
    /// starts then. It is a question and not a value: the element is known only after the render that gives this parameter.
    /// </summary>
    [Parameter, EditorRequired] public Func<int, ElementReference?> TimelineElement { get; set; } = null!;

    /// <summary>
    /// The element of the panel, which the page renders outside of this component and beside it. It stays there for every map. The element around both can have
    /// the splitter (<c>data-activity="handle"</c>) and the space behind both (<c>data-activity="space"</c>). No map starts while the answer is null.
    /// Without this parameter the panel is in this component.
    /// </summary>
    [Parameter] public Func<ElementReference?>? PanelElement { get; set; }

    /// <summary>What the panel of the page shows. Raised in the same turn as the change.</summary>
    [Parameter] public EventCallback<BranchActivityPanelState> OnPanelChanged { get; set; }

    /// <summary>
    /// The page shows a file over the map, and the timeline and the panel beside it are still in use. The map is not drawn and takes no input; everything else
    /// goes on. Unlike <see cref="IsShown"/>, which stops all of it.
    /// </summary>
    [Parameter] public bool IsCovered { get; set; }

    /// <summary>The timeline is at another stop, or its playback begins or ends. Without a timeline the stop is Now. Raised in the same turn as the change.</summary>
    [Parameter] public EventCallback<ChangesStop> OnStopChanged { get; set; }

    /// <summary>Enter or a double click on a file of the map. The path is that of the file at the stop, where the playback waits now. With this there is no <see cref="OnReviewRequested"/> and no <see cref="OnChangesRequested"/>.</summary>
    [Parameter] public EventCallback<BranchActivityWorkingFile> OnOpenFile { get; set; }

    /// <summary>What the timeline shows. Raised in the same turn as the change, so both are in one render.</summary>
    [Parameter] public EventCallback<BranchActivityTimelineState> OnTimelineChanged { get; set; }

    /// <summary>The map has the whole page, without the page header.</summary>
    [Parameter] public bool IsExpanded { get; set; }

    /// <summary>The button for <see cref="IsExpanded"/> was pressed. The page also ends it with Escape.</summary>
    [Parameter] public EventCallback OnToggleExpanded { get; set; }

    /// <summary>The text of the search box of the page. Empty ends the search, and the map goes back to where it was before it.</summary>
    [Parameter] public string SearchText { get; set; } = "";

    /// <summary>What was found, when it changed; null when there is no search. For the count and the previous and next buttons of the page.</summary>
    [Parameter] public EventCallback<BranchActivitySearch?> OnSearchChanged { get; set; }

    /// <summary>Another file comes after or before the selected one, or none does any more.</summary>
    [Parameter] public EventCallback<BranchActivityFileSteps> OnFileStepsChanged { get; set; }

    /// <summary>The person pressed the key of the search: the page gives the focus to its box.</summary>
    [Parameter] public EventCallback OnSearchRequested { get; set; }

    /// <summary>"Review": the page opens the read-only Changes and sets <see cref="IsShown"/> to false. The playback is paused already.</summary>
    [Parameter] public EventCallback<BranchActivityReview> OnReviewRequested { get; set; }

    /// <summary>Enter while <see cref="BranchActivityReport.OpensChanges"/>, or <see cref="LeaveToChangesAsync"/>: the page shows the working changes, with this file.</summary>
    [Parameter] public EventCallback<BranchActivityWorkingFile> OnChangesRequested { get; set; }

    /// <summary>What the page shows on the map as soon as that is open. Each object is taken once.</summary>
    [Parameter] public BranchActivityFileToShow? FileToShow { get; set; }

    /// <summary>The file was looked for. False when it has no place on the map.</summary>
    [Parameter] public EventCallback<(BranchActivityFileToShow File, bool IsOnMap)> OnFileShown { get; set; }

    /// <summary>
    /// The tree of the working changes, which the page has. It is the list of files of the outline while the map shows what is not committed. It gets what is
    /// selected on the map, and selects there with <see cref="SelectFileAsync"/>.
    /// </summary>
    [Parameter] public RenderFragment<BranchActivitySelection?>? WorkingChanges { get; set; }

    /// <summary>What the browser remembers of this context. It says what the panel shows until the map is open.</summary>
    [Parameter] public BranchActivityRemembered? Remembered { get; set; }

    /// <summary>What the page has of the files that <see cref="WorkingChanges"/> shows.</summary>
    [Parameter] public BranchActivityWorkingFiles WorkingFiles { get; set; }

    /// <summary>There are files, and the search of the page finds none of them.</summary>
    [Parameter] public bool HasNoMatch { get; set; }

    /// <summary>What the page says of the uncommitted files. The panel says the same.</summary>
    [Parameter] public BranchActivityNowText Now { get; set; } = BranchActivityNowText.Of(null, BranchActivityWorkingFiles.Reading, false);

    /// <summary>The histories of the context could not be opened. No map starts then, and the panel has the uncommitted files.</summary>
    [Parameter] public bool IsHistoryFailed { get; set; }

    /// <summary>"Try again" after <see cref="IsHistoryFailed"/>.</summary>
    [Parameter] public EventCallback OnRetryHistory { get; set; }

    private readonly string _helpId = "branch-activity-help-" + Guid.NewGuid().ToString("N");
    private readonly string _visit = Guid.NewGuid().ToString("N"); // the maps of one visit share what they know about the speed of the machine
    private ElementReference _root;
    private ElementReference _pageSpace; // one for all maps: it is outside the element that a new map replaces
    private ChangesPanel? _panel;
    private BranchActivityTimelineState? _timelineThere; // what the page has, as the two below
    private BranchActivityPanelState? _panelThere;
    private ChangesStop? _stopThere;
    private BranchActivityReport _report = new();
    private BranchActivityStatus? _status;
    private BranchActivityStatus? _latest; // of whatever context the bridge spoke last
    private BranchActivityScript? _script;
    private IJSObjectReference? _timelineModule;
    private DotNetObjectReference<BranchActivityView>? _self;
    private IDisposable? _subscription;
    private (int, WorkspaceFeatureContextId)? _context;
    private int _mapNumber;
    private int _startedNumber = -1;
    private (int Number, WorkspaceFeatureContextId ContextId)? _ending; // a map that is ending has a last word
    private string? _startError;
    private string? _refreshError;
    private bool _showsOutline;
    private bool _listsCommits;
    private BranchActivityPanelTabs? _tabsOfMap; // what the map that runs had at its start
    private bool _hasNews;
    private bool _isShownThere = true;
    private bool _isCoveredThere;
    private string _searchThere = "";
    private BranchActivityFileToShow? _fileTaken;
    private bool _isPanelChosen; // the person chose a tab here, which counts more than what is remembered
    private bool _staysAtFiles; // there was no map, and it is not open since
    private bool _isDisposed;

    /// <summary>The button that tries the histories again.</summary>
    public const string RetryHistoryId = "git-changes-retry-activity";

    /// <summary>The map is open and takes a selection. Until then the page keeps one in <see cref="FileToShow"/>.</summary>
    public bool IsMapReady => !_isDisposed && IsOpen && _script is not null;

    private bool IsOpen => _report.Phase is BranchActivityPhase.Open;

    /// <summary>The map is on its way. One that could not start is not, whatever the last report says.</summary>
    private bool IsWaiting => !HasNoMap && _report.Phase is (BranchActivityPhase.Loading or BranchActivityPhase.Waiting);

    /// <summary>No map was started, or could be.</summary>
    private bool HasNoMap => IsHistoryFailed || _startError is not null;

    /// <summary>There is no timeline, and none is on its way.</summary>
    private bool HasFailed => HasNoMap || _report.Phase is BranchActivityPhase.Failed;

    private BranchActivityRemembered Stored => Remembered ?? BranchActivityRemembered.Nothing;

    /// <summary>The panel does not wait for the map. Only without repositories, or without the Feature, there is nothing for it.</summary>
    private bool HasPanel => (IsOpen ? _report.IsInspectorOpen : Stored.IsInspectorOpen) && _report.Phase is not (BranchActivityPhase.Empty or BranchActivityPhase.Gone);

    /// <summary>Nothing has to be waited for: there is no timeline in this context.</summary>
    private bool HasNoTimeline => HasFailed || _report.Phase is (BranchActivityPhase.Empty or BranchActivityPhase.Gone);

    /// <summary>At Now or on the way there. Without a timeline the uncommitted files are all that there is, wherever the person was.</summary>
    private bool IsNow => IsOpen ? _report.IsNow : HasNoTimeline || _staysAtFiles || Stored.IsNow;

    private bool LeadsToChanges => IsOpen ? _report.OpensChanges : IsNow;

    private bool ShowsFiles => _showsOutline && !_listsCommits && IsNow && WorkingChanges is not null;

    private bool IsSearchWithoutFile => !string.IsNullOrWhiteSpace(SearchText) && WorkingFiles is BranchActivityWorkingFiles.Some or BranchActivityWorkingFiles.None;

    /// <summary>What the map found for the text that is in the box now.</summary>
    private BranchActivitySearch? ShownSearch => IsMapReady && _report.Search is { } search && search.Text == SearchText.Trim() ? search : null;

    /// <summary>What the tree of the page marks. Until the map is open it is what was selected on it last, if that is still a row there.</summary>
    private BranchActivitySelection? Selection => IsOpen ? _report.Selection
        : Stored.Selected is { Path.Length: > 0 } file ? new() { Kind = BranchActivityNodeKind.File, RepositoryId = file.RepositoryId, Path = file.Path, Title = file.Path } : null;

    /// <summary>Why a tab that needs the map is empty.</summary>
    private string NoMapText => HasFailed ? "There is no map, so this cannot be shown." : _report.Phase is BranchActivityPhase.Waiting && NotReadTitle is not null ? "The map waits for the histories of the repositories." : "The map is loading.";

    private ChangesStop Stop => IsOpen ? new(_report.Stop.IsNow, _report.Stop.Arrived, _report.Stop.IsPlaying, _report.Stop.Moment) : new(IsNow, HasNoTimeline, IsPlaying: false, Moment: null);

    private string? NoTimelineReason => IsHistoryFailed ? "The histories could not be opened." : _startError is not null ? "The map could not be started." : _report.Phase switch
    {
        BranchActivityPhase.Failed => "The history could not be loaded.",
        BranchActivityPhase.Empty => "There are no repositories.",
        BranchActivityPhase.Gone => "This Feature is not here any more.",
        _ => null,
    };

    private bool HasCommits => IsOpen ? _report.StepCount > 0 : _status is { HasCommits: true };

    /// <summary>One failed repository is said where it is; when it is all of them the page has nothing else to show.</summary>
    private bool HasFailedCompletely => IsOpen && _report.RepositoryCount > 0 && _status is { Repositories.Count: > 0 } status && status.Repositories.All(r => r.State == "Failed");

    private bool HasStrips => _startError is not null || _report.RendererError is not null || _report.LoadError is not null || _refreshError is not null
        || _status is { IsReadFailed: true } || HasFailedCompletely || _report.Notice is not null;

    private string? NoticeText => _report.Notice switch
    {
        "earlier" => "The commit you were at is no longer on the branch. This is the last one before it.",
        "end" => "The commit you were at is no longer on the branch. This is the newest one.",
        "rewritten" => "The commit you were at is no longer on the branch: its history was rewritten. This is the last one before it.",
        _ => null,
    };

    /// <summary>The bar of the script, for all that is done before the map is there. Not while nobody works on it.</summary>
    private bool ShowsProgress => IsWaiting && (_report.Phase is BranchActivityPhase.Loading || NotReadTitle is null);

    /// <summary>Why the histories that the map waits for are not being read. Null while they are.</summary>
    private string? NotReadTitle => _status?.Monitoring switch
    {
        // The page says why, and has the button that asks again.
        _ when _status is { HasCheckFailed: true } => "Not read yet",
        BranchActivityMonitoring.Paused => "GrayMoon is creating or removing these folders",
        // That the Worker is away is said by its card.
        BranchActivityMonitoring.WorkerAway => "Not read yet",
        _ => null,
    };

    private static string Bool(bool value) => value ? "true" : "false";

    protected override void OnInitialized() => _subscription = bridge.Subscribe(InvokeAsync, OnUpdateAsync);

    protected override async Task OnParametersSetAsync()
    {
        var context = (WorkspaceId, ContextId);
        if (_context != context)
        {
            var before = _context;
            _context = context;
            _isPanelChosen = _staysAtFiles = false;
            // The bridge can have been told of the context before this component was.
            var status = _latest is not null && IsOfThisContext(_latest) ? _latest : null;
            if (before is { } old)
                await EndMapAsync(old.Item2, status);
            else
                _status = status;
        }

        TakeTabs();
        await TellPageAsync();

        if (IsHistoryFailed && _startedNumber == _mapNumber)
            await EndMapAsync(ContextId);
        await TellAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_startedNumber == _mapNumber || _isDisposed || IsHistoryFailed || TimelineElement(_mapNumber) is not { } timeline || (PanelElement is { } ask ? ask() : _panel?.Element) is not { } panel)
            return;
        _startedNumber = _mapNumber;
        await StartMapAsync(_mapNumber, timeline, panel);
    }

    private async Task StartMapAsync(int number, ElementReference timeline, ElementReference panel)
    {
        BranchActivityScript? script = null;
        try
        {
            _timelineModule ??= await js.InvokeAsync<IJSObjectReference>("import", "./Components/BranchActivity/BranchActivityTimeline.razor.js");
            if (_isDisposed)
            {
                await ReleaseModuleAsync();
                return;
            }

            if (number != _mapNumber)
                return;
            _self ??= DotNetObjectReference.Create(this);
            script = new BranchActivityScript(
                await js.InvokeAsync<IJSObjectReference>("grayMoonActivity.host.mount", _root, new
                {
                    workspaceId = WorkspaceId,
                    contextId = ContextId.Value,
                    visit = _visit,
                    calls = _self,
                    number,
                    timeline = _timelineModule,
                    timelineElement = timeline,
                    panelElement = panel,
                    opensFiles = OnOpenFile.HasDelegate,
                    pageSpace = _pageSpace,
                }),
                logger);
        }
        catch (Exception ex) when (BranchActivityScript.IsGone(ex))
        {
            logger.LogDebug(ex, "Branch Activity: the browser went away while the map started");
            return;
        }
        catch (JSException ex)
        {
            logger.LogError(ex, "Branch Activity could not start the map");
            if (number != _mapNumber || _isDisposed)
                return;
            _startError = "A script of this page is missing or failed. Reload the page if it happens again.";
            TakeTabs();
            StateHasChanged();
            await TellPageAsync();
            return;
        }

        if (_isDisposed || number != _mapNumber)
        {
            await script.DisposeAsync(); // The page went on while it started.
            return;
        }

        _script = script;
        (_isShownThere, _isCoveredThere, _searchThere) = (true, false, "");
        if (_isPanelChosen)
            await KeepPanelAsync(); // chosen before there was anybody to keep it
        if (_status is { } status)
            await TellPendingAsync(status);
        if (_hasNews)
            await RunAsync("load");
        await TellAsync();
        StateHasChanged();
        await TellPageAsync();
    }

    /// <summary>Ends this map. The next render has new elements, and another map starts in them. That can be before this returns, so all that it starts with is set before the page is told.</summary>
    private async Task EndMapAsync(WorkspaceFeatureContextId contextId, BranchActivityStatus? status = null)
    {
        var (script, number, last) = (_script, _mapNumber, _report);
        _script = null;
        _mapNumber++;
        _tabsOfMap = null;
        _report = new BranchActivityReport();
        _status = status;
        _startError = _refreshError = null;
        _hasNews = false;
        await Task.WhenAll(EndScriptAsync(script, number, contextId, last), TellPageAsync());
    }

    /// <summary>
    /// The page shows the timeline, the panel and the stop of this map, as they are now. It can start the next map while it hears one of them: that one tells
    /// it the newer ones, and the rest of these is not said any more.
    /// </summary>
    private Task TellPageAsync()
    {
        var (timeline, panel, stop) = (
            new BranchActivityTimelineState(_mapNumber, _report.Playback, IsWaiting, IsUnavailable: !IsOpen && !IsWaiting, NoTimelineReason),
            new BranchActivityPanelState(_mapNumber, _report, _status, IsMapReady ? _script : null, NoMapText, HasCommits, Selection),
            Stop);
        var (isTimeline, isPanel, isStop) = (_timelineThere != timeline, _panelThere != panel, _stopThere != stop);
        // An equal one stays the same object: a page that renders while it hears of the first must not take the place of the others.
        (_timelineThere, _panelThere, _stopThere) = (timeline, isPanel ? panel : _panelThere, isStop ? stop : _stopThere);
        return Task.WhenAll(
            isTimeline ? OnTimelineChanged.InvokeAsync(timeline) : Task.CompletedTask,
            isPanel && ReferenceEquals(_panelThere, panel) ? OnPanelChanged.InvokeAsync(panel) : Task.CompletedTask,
            isStop && ReferenceEquals(_stopThere, stop) ? OnStopChanged.InvokeAsync(stop) : Task.CompletedTask);
    }

    /// <summary>What was found belongs to the map that ends, and so does the last word about what was seen.</summary>
    private async Task EndScriptAsync(BranchActivityScript? script, int number, WorkspaceFeatureContextId contextId, BranchActivityReport last)
    {
        // Said before the wait: when the script has ended, the next map can have a search of its own.
        var telling = Task.WhenAll(last.Search is not null ? OnSearchChanged.InvokeAsync(null) : Task.CompletedTask, StepsOf(last) != default ? OnFileStepsChanged.InvokeAsync(default) : Task.CompletedTask);
        if (script is not null)
        {
            _ending = (number, contextId);
            await script.DisposeAsync();
            if (_ending?.Number == number)
                _ending = null;
        }

        await telling;
    }

    private async Task RestartAsync()
    {
        _fileTaken = null; // one that the page still waits for is shown on the new map
        await EndMapAsync(ContextId, _status);
    }

    private bool IsOfThisContext(BranchActivityStatus status) => status.WorkspaceId == WorkspaceId && status.ContextId == ContextId.Value;

    /// <summary>Passes on the parameters that are for the script.</summary>
    private async Task TellAsync()
    {
        if (_script is null)
            return;
        if (_isShownThere != IsShown)
        {
            _isShownThere = IsShown;
            await RunAsync("setShown", IsShown);
        }

        if (_isCoveredThere != IsCovered)
        {
            _isCoveredThere = IsCovered;
            await RunAsync("setCovered", IsCovered);
        }

        var text = SearchText.Trim();
        if (_searchThere != text)
        {
            _searchThere = text;
            await RunAsync("search", text);
        }

        ShowWantedFile();
    }

    /// <summary>Nobody waits for it: the answer of the map can take long, and the reports of the script and the statuses that it needs for it go on meanwhile.</summary>
    private void ShowWantedFile()
    {
        if (!IsOpen || !IsShown || _script is not { } script || FileToShow is not { } file || ReferenceEquals(file, _fileTaken))
            return;
        _fileTaken = file;
        _ = ShowWantedFileAsync((script, file));
    }

    private async Task ShowWantedFileAsync((BranchActivityScript Script, BranchActivityFileToShow File) wanted)
    {
        try
        {
            var (script, file) = wanted;
            if (file.Folders is { Count: > 0 } folders)
                await script.RunAsync("setOutlineFolders", folders);
            if (!Shows(wanted))
                return;
            var isOnMap = file.Path is null ? true : await script.ShowFileAsync(file);
            if (!Shows(wanted))
                return;
            if (isOnMap is { } answer) // without one there is nothing to say about the file
                await OnFileShown.InvokeAsync((file, answer));
        }
        catch (Exception ex)
        {
            await DispatchExceptionAsync(ex);
        }
    }

    /// <summary>It is still this map, and the page still wants this file.</summary>
    private bool Shows((BranchActivityScript Script, BranchActivityFileToShow File) wanted) =>
        !_isDisposed && ReferenceEquals(wanted.Script, _script) && ReferenceEquals(wanted.File, FileToShow);

    /// <summary>Runs a command of the map, by its name in <c>activity-host.js</c>. Nothing without a map.</summary>
    public Task RunAsync(string command, params object?[] arguments) => _script?.RunAsync(command, arguments) ?? Task.CompletedTask;

    private Task TryAgainAsync() => RunAsync("tryAgain");

    private async Task ShowOutlineAsync()
    {
        _showsOutline = true;
        await ChoosePanelAsync();
        if (!_report.IsInspectorOpen)
            await RunAsync("setInspectorOpen", true);
    }

    private Task ShowFilesAsync()
    {
        (_showsOutline, _listsCommits) = (true, false);
        return ChoosePanelAsync();
    }

    /// <summary>The tabs that nobody chose here: the files when there is no map, since the others would be empty, and then until one is open; else those of the last visit.</summary>
    private void TakeTabs()
    {
        _staysAtFiles = !IsOpen && (HasFailed || _staysAtFiles);
        if (!_isPanelChosen)
            (_showsOutline, _listsCommits) = _staysAtFiles ? (true, false) : _tabsOfMap is { } tabs ? (tabs.ShowsOutline, tabs.ListsCommits) : (Stored.ShowsOutline, Stored.ListsCommits);
    }

    private Task ChooseOutlineAsync(bool showsOutline)
    {
        _showsOutline = showsOutline;
        return ChoosePanelAsync();
    }

    private Task ChooseCommitsAsync(bool listsCommits)
    {
        _listsCommits = listsCommits;
        return ChoosePanelAsync();
    }

    private Task ChoosePanelAsync()
    {
        _isPanelChosen = true;
        return KeepPanelAsync();
    }

    private Task ReviewAsync() => RunAsync("review", null, null);

    /// <summary>The browser keeps the tabs of the panel for this context.</summary>
    private Task KeepPanelAsync() => RunAsync("keepPanel", _showsOutline, _listsCommits);

    /// <summary>The next result of the search, or the one before.</summary>
    public Task ShowNextResultAsync() => RunAsync("stepResult", 1);

    /// <inheritdoc cref="ShowNextResultAsync"/>
    public Task ShowPreviousResultAsync() => RunAsync("stepResult", -1);

    /// <summary>Checks the histories against the checkouts, for the Refresh of the page too. One repository, or all of them.</summary>
    public async Task RefreshAsync(int? repositoryId = null)
    {
        if (workerNotice.RefuseIfUnavailable())
            return;
        // The page can go on to another context while this is on its way.
        var (number, contextId) = (_mapNumber, ContextId);
        _refreshError = null;
        try
        {
            await bridge.RefreshAsync(repositoryId is { } id ? [id] : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Branch Activity could not refresh the histories of context {ContextId}", contextId);
            if (number == _mapNumber && !_isDisposed)
                _refreshError = "The log has the reason.";
        }

        if (!_isDisposed)
            StateHasChanged();
    }

    private async Task OnUpdateAsync(BranchActivityUpdate update)
    {
        if (_isDisposed)
            return;
        _latest = update.Status;
        if (!IsOfThisContext(update.Status))
            return;
        _status = update.Status;
        StateHasChanged();
        if (_script is null)
        {
            // The map loads what is there when it starts; this can have come after that.
            _hasNews |= update.HistoryChanged && _startedNumber == _mapNumber;
            await TellPageAsync();
            return;
        }

        // The page first: the browser can take long to answer.
        await TellPageAsync();
        await TellPendingAsync(update.Status);
        if (update.HistoryChanged)
            await RunAsync("load");
    }

    private Task TellPendingAsync(BranchActivityStatus status) =>
        RunAsync("setPending", status.Repositories.Select(r => new { repositoryId = r.Id, count = r.PendingCount, state = r.PendingState.ToString(), version = r.PendingVersion, gap = r.Gap }).ToList(), status.IsClean);

    // Calls of the script. A map that ended can still have one on its way: it has another number.

    [JSInvokable]
    public async Task OnReport(int number, BranchActivityReport report)
    {
        if (_isDisposed || number != _mapNumber)
            return;
        var before = _report.Search;
        var steps = StepsOf(_report);
        _report = report;
        _tabsOfMap ??= report.Panel;
        TakeTabs();

        StateHasChanged();
        var isSame = before is null || report.Search is null
            ? before == report.Search
            : (before.Text, before.Total, before.Index) == (report.Search.Text, report.Search.Total, report.Search.Index);
        // Both before a wait: after it another map or a newer report can be here.
        await Task.WhenAll(
            TellPageAsync(),
            StepsOf(report) == steps ? Task.CompletedTask : OnFileStepsChanged.InvokeAsync(StepsOf(report)),
            isSame ? Task.CompletedTask : OnSearchChanged.InvokeAsync(report.Search));
        ShowWantedFile();
    }

    private static BranchActivityFileSteps StepsOf(BranchActivityReport report) => new(report.CanNextFile, report.CanPreviousFile);

    /// <summary>The next file of the map (1) or the one before (-1).</summary>
    public Task StepFileAsync(int way) => RunAsync("stepFile", way);

    [JSInvokable]
    public Task OnReview(int number, BranchActivityReview review) =>
        _isDisposed || number != _mapNumber ? Task.CompletedTask : OnReviewRequested.InvokeAsync(review);

    [JSInvokable]
    public Task OnChanges(int number, BranchActivityWorkingFile file) =>
        _isDisposed || number != _mapNumber ? Task.CompletedTask : OnChangesRequested.InvokeAsync(file);

    [JSInvokable]
    public Task OnOpen(int number, BranchActivityWorkingFile file) =>
        _isDisposed || number != _mapNumber ? Task.CompletedTask : OnOpenFile.InvokeAsync(file);

    /// <summary>Selects a file on the map. One without a place leads to its folder or its repository. False when that is not there either, or there is no map.</summary>
    public Task<bool> SelectFileAsync(int repositoryId, string path) => _script?.VisitAsync(repositoryId, path) ?? Task.FromResult(false);

    /// <summary>Goes to Changes with what is selected here, through <see cref="OnChangesRequested"/>. False when there is no map yet.</summary>
    public Task<bool> LeaveToChangesAsync() => _script?.LeaveToChangesAsync() ?? Task.FromResult(false);

    [JSInvokable]
    public Task OnFocusSearch(int number) => _isDisposed || number != _mapNumber ? Task.CompletedTask : OnSearchRequested.InvokeAsync();

    [JSInvokable]
    public void OnLastSeen(int number, IReadOnlyList<BranchActivityLastSeen> lastSeen)
    {
        if (_ending is { } ending && number == ending.Number)
            bridge.SetLastSeen(ending.ContextId, lastSeen);
        else if (!_isDisposed && number == _mapNumber)
            bridge.SetLastSeen(ContextId, lastSeen);
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _subscription?.Dispose();
        await EndScriptAsync(_script, _mapNumber, ContextId, _report);
        await ReleaseModuleAsync();
        _self?.Dispose();
    }

    private async Task ReleaseModuleAsync()
    {
        var module = _timelineModule;
        _timelineModule = null;
        if (module is null)
            return;
        try
        {
            await module.DisposeAsync();
        }
        catch (Exception ex) when (BranchActivityScript.IsGone(ex) || ex is JSException)
        {
            logger.LogDebug(ex, "Branch Activity: the browser could not release the script of the timeline");
        }
    }
}
