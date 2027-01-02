using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.Pages;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Regression tests for the page-job findings of the 2026-11-10 review on the Repositories, Actions and
/// Git Changes pages: reload applies on the dispatcher (4), the sync hub attaches after the load (5), a job
/// uses the context it was queued with (13), and the sync status dictionary is written on the dispatcher (14).
/// </summary>
public sealed class WorkspacePageJobDisciplineTests
{
    private static readonly Regex CaptureLine = new(@"^var \w+ = RequireSelectedContextId\(\);$", RegexOptions.Compiled);

    /// <summary>
    /// Uses of <c>RequireSelectedContextId()</c> that are not a capture into a local. Each one runs on the
    /// dispatcher before the first <c>await</c> of its event handler, so it reads the context the user acted in.
    /// A read after an <c>await</c> does not belong here: capture it at the top of the method. File name, trimmed line.
    /// </summary>
    private static readonly (string File, string Line)[] AllowedDirectUses =
    [
        ("WorkspaceRepositories.Update.cs", "RequireSelectedContextId(),"),
    ];

    [Theory]
    [InlineData(false, 3, 3, true)]
    [InlineData(true, 3, 3, false)]
    [InlineData(false, 3, 4, false)]
    public void Apply_guard_drops_a_result_for_a_disposed_page_or_a_switched_context(
        bool disposed, int capturedGeneration, int currentGeneration, bool expected)
    {
        Assert.Equal(expected, PageStateApplyGuard.ShouldApply(disposed, capturedGeneration, currentGeneration));
    }

    [Fact]
    public void Hub_attaches_on_a_later_render_once_the_data_is_loaded()
    {
        // First render: OnInitializedAsync is still awaiting the load.
        Assert.False(PageRealtimeGate.ShouldAttachHub(hubAttached: false, dataLoaded: false, disposed: false));
        // A later render (firstRender is false by then) with the data present must attach.
        Assert.True(PageRealtimeGate.ShouldAttachHub(hubAttached: false, dataLoaded: true, disposed: false));
        // Never twice, never after dispose.
        Assert.False(PageRealtimeGate.ShouldAttachHub(hubAttached: true, dataLoaded: true, disposed: false));
        Assert.False(PageRealtimeGate.ShouldAttachHub(hubAttached: false, dataLoaded: true, disposed: true));
    }

    [Fact]
    public void Background_refresh_starts_once_after_the_rows_are_loaded()
    {
        Assert.False(PageRealtimeGate.ShouldStartOnce(alreadyStarted: false, isLoading: true, hasRows: false, disposed: false));
        Assert.True(PageRealtimeGate.ShouldStartOnce(alreadyStarted: false, isLoading: false, hasRows: true, disposed: false));
        Assert.False(PageRealtimeGate.ShouldStartOnce(alreadyStarted: true, isLoading: false, hasRows: true, disposed: false));
        Assert.False(PageRealtimeGate.ShouldStartOnce(alreadyStarted: false, isLoading: false, hasRows: true, disposed: true));
    }

    [Fact]
    public void Pages_do_not_gate_the_hub_on_first_render()
    {
        var actions = ReadPage("WorkspaceActions.razor.cs");
        var realtime = ReadPage("WorkspaceRepositories.Realtime.cs");

        Assert.Contains("PageRealtimeGate.ShouldAttachHub(", actions);
        Assert.Contains("PageRealtimeGate.ShouldAttachHub(", realtime);
        Assert.DoesNotContain("if (!firstRender) return;", actions);
        Assert.DoesNotContain("firstRender && workspace != null", realtime);
    }

    [Fact]
    public void Job_context_is_captured_when_the_job_is_queued()
    {
        var offenders = new List<string>();
        var captures = 0;
        foreach (var file in PageFiles("WorkspaceRepositories*.cs").Concat(PageFiles("WorkspaceGitChanges*.cs")))
        {
            var name = Path.GetFileName(file);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (!line.Contains("RequireSelectedContextId()", StringComparison.Ordinal))
                    continue;
                if (line.StartsWith("private WorkspaceFeatureContextId RequireSelectedContextId()", StringComparison.Ordinal))
                    continue;
                if (CaptureLine.IsMatch(line))
                {
                    captures++;
                    continue;
                }
                if (AllowedDirectUses.Contains((name, line)))
                    continue;
                offenders.Add($"{name}:{i + 1}: {line}");
            }
        }

        Assert.True(captures > 0, "The scan found no context captures at all; it is broken.");
        Assert.True(offenders.Count == 0,
            "RequireSelectedContextId() must be captured into a local before the job is queued, not read inside the job:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// A field of the page is what the page shows now. After an await, and in the body of a job, that can be another context
    /// than the one the work is for, so the context is a local by then. Asking whether the page still shows it is fine, and
    /// so is using it right after that answer.
    /// </summary>
    [Fact]
    public void No_page_uses_the_selected_context_after_an_await_or_in_a_job()
    {
        // The files of one page are one class: a member can be in another file than its use.
        var late = PageFiles("Workspace*.cs").Concat(PageFiles("Workspace*.razor"))
            .GroupBy(file => Path.GetFileName(file).Split('.')[0])
            .SelectMany(page => LateUses(page.Select(File.ReadAllText)).Select(use => $"{page.Key}.{use}"))
            .Distinct().ToList();

        var unexpected = late.Except(LateOnPurpose.Keys).ToList();
        Assert.True(unexpected.Count == 0, "Capture the context before the first await or the job:" + Environment.NewLine + string.Join(Environment.NewLine, unexpected));
        Assert.Empty(LateOnPurpose.Keys.Except(late));
    }

    /// <summary>These are about the context the page shows then, not about one that was clicked in before. Each has its reason.</summary>
    private static readonly Dictionary<string, string> LateOnPurpose = new()
    {
        ["WorkspaceRepositories.ResetAndLoadFromTopAsync: ShownContext"] = "Waits for its turn, then loads what is shown then, and asks IsShown before it applies.",
        ["WorkspaceRepositories.RefreshFromSync: LoadWorkspaceReloadSnapshotAsync"] = "Shows the page again: reads what is shown then; the snapshot names its context and is dropped when it was left.",
        ["WorkspaceRepositories.OnVirtualScroll: EnsureSlotsHydratedAsync"] = "Reads rows of the slots that are there then, and drops them when the slots or the context changed.",
        ["WorkspaceRepositories.RunPrPollingLoopAsync: ShownContext"] = "Every round is about the rows on screen; ids and context are read in one turn.",
        ["WorkspaceRepositories.OnParametersSetAsync: ShownContext"] = "ResolveSelectedContextAsync has just said that its context is the newest.",
        ["WorkspaceRepositories.OnParametersSetAsync: BoundContextQueryFromSelection"] = "ResolveSelectedContextAsync has just said that its context is the newest.",
        ["WorkspaceRepositories.StartApprovedContinuationAsync: IsJobRunning"] = "Asks whether the page can start a job now; the approval carries the context it is for.",
        ["WorkspaceVersions.ReloadDefinitionFromDiskAsync: _selectedContextId"] = "RunDefinitionActionAsync runs what it is given at once, so this is the click.",
        ["WorkspaceVersions.UpdateVersionsAsync: _selectedContextId"] = "RunDefinitionActionAsync runs what it is given at once, so this is the click.",
        ["WorkspaceVersions.RemoveFileAsync: _selectedContextId"] = "RunDefinitionActionAsync runs what it is given at once, so this is the click.",
        ["WorkspaceDocuments.OpenLinkAsync: ShowAsync"] = "The waits before it are on branches that return.",
        ["WorkspaceGitChanges.GenerateCommitMessageAsync: ConsultCommitApplyAsync"] = "Asks first whether the page still shows the context of its key.",
    };

    [Theory]
    // Itself, through a property, through a method, through both.
    [InlineData("await ReadAsync(); Use(_selectedContextId);", "LoadAsync: _selectedContextId")]
    [InlineData("await ReadAsync(); Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("await ReadAsync(); await RowsAsync();", "LoadAsync: RowsAsync")]
    [InlineData("await ReadAsync(); Use(Shown);", "LoadAsync: Shown")]
    [InlineData("StartJob(async (handle, ct) => { Use(ContextForCi); });", "LoadAsync: ContextForCi")]
    [InlineData("RunAsync(async () => { await ReadAsync(); Use(_selectedContextId); });", "LoadAsync: _selectedContextId")]
    // The answer to a question before the wait says nothing after it.
    [InlineData("if (!IsShown(clicked)) return; await ReadAsync(); Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("var context = _selectedContextId; await ReadAsync(); Use(context);", null)]
    [InlineData("await ReadAsync(); if (!IsStillShown(clicked)) return; Use(ContextForCi);", null)]
    [InlineData("await ReadAsync(); if (_disposed || !IsShown(clicked)) { Say(); return; } Use(ContextForCi);", null)]
    [InlineData("await ReadAsync(); if (IsShown(clicked)) Use(ContextForCi);", null)]
    [InlineData("await ReadAsync(); if (IsShown(clicked)) { Say(); Use(ContextForCi); }", null)]
    // A job without arguments, and with other ones.
    [InlineData("RunAsync(async () => { Use(ContextForCi); });", "LoadAsync: ContextForCi")]
    [InlineData("RunAsync(async handle => { Use(ContextForCi); });", "LoadAsync: ContextForCi")]
    // The question changes nothing, or is about what the page shows now.
    [InlineData("await ReadAsync(); var shown = IsShown(clicked); Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("await ReadAsync(); if (!IsShown(clicked)) Say(); Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("await ReadAsync(); if (IsShown(clicked)) { Say(); } Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("await ReadAsync(); if (IsShown(clicked)) Say(); Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("await ReadAsync(); if (!IsShown(ShownContext)) return; Use(ContextForCi);", "LoadAsync: ContextForCi")]
    // The page can be left as well.
    [InlineData("await ReadAsync(); if (!_contextBinding.IsCurrent(generation)) return; Use(ContextForCi);", "LoadAsync: ContextForCi")]
    [InlineData("await ReadAsync(); if (!_contextBinding.IsCurrent(generation, _disposed)) return; Use(ContextForCi);", null)]
    [InlineData("await ReadAsync(); Use(row.ContextForCi);", null)]
    [InlineData("await RowsAsync();", null)]
    // It begins there with what the page shows then.
    [InlineData("await ReadAsync(); await ShowAgainAsync();", null)]
    public void The_rule_sees_a_late_use_of_the_context(string body, string? late)
    {
        var source = $$"""
            public sealed partial class WorkspaceThings
            {
                private WorkspaceFeatureContextId? ContextForCi => _isFeatureContext ? _selectedContextId : null;

                private ContextView Shown
                {
                    get { return new(ContextForCi); }
                }

                private Task<int> RowsAsync() => Query.GetAsync(Shown);

                private Task ShowAgainAsync() => ApplyAsync(Shown);

                private async Task LoadAsync()
                {
                    {{body}}
                }
            }
            """;

        Assert.Equal(late is null ? [] : [late], LateUses([source]));
    }

    /// <summary>
    /// A member that gives a value of the page's context gives it late when it is asked late: a property, or a method that
    /// returns something. A method that returns nothing does its own work, which begins when it is called; it is looked at by itself.
    /// </summary>
    private static List<string> LateUses(IEnumerable<string> sources)
    {
        var all = sources.ToList();
        var members = all.SelectMany(source => Methods(source).Select(m => (m.Name, m.Body)).Concat(Properties(source))).ToList();
        var doing = all.SelectMany(source => Regex.Matches(source, @"\b(?:void|Task|ValueTask)\s+(\w+)\s*\(")).Select(m => m.Groups[1].Value).ToHashSet();
        var giving = members.Where(m => !doing.Contains(m.Name)).ToList();
        var asking = giving.Where(m => ContextUse.IsMatch(m.Body)).Select(m => m.Name).ToHashSet();
        while (giving.Where(m => !asking.Contains(m.Name) && Uses(m.Body).Any()).Select(m => m.Name).ToList() is { Count: > 0 } more)
            asking.UnionWith(more);

        var late = new List<string>();
        foreach (var (name, body) in members)
            late.AddRange(ContextUse.Matches(body).Concat(Uses(body)).Where(use => IsLate(body, use.Index))
                .Select(use => $"{name}: {use.Value.TrimEnd('(')}").Distinct());
        return late;

        IEnumerable<Match> Uses(string body) => asking.SelectMany(name => Regex.Matches(body, $@"(?<![\w.""]){name}\b(?!\s*(=(?!=)|:)| (!=|==) )"));
    }

    /// <summary>After an await or in a job, without a question between them whether the page still shows the context.</summary>
    private static bool IsLate(string body, int use)
    {
        // What an await calls is over at its semicolon; a body that is handed to it begins late.
        var from = Regex.Matches(body, @"\bawait\b").Select(wait => body.IndexOfAny([';', '{'], wait.Index))
            .Concat(Regex.Matches(body, @"\basync (\([^)]*\)|\w+) =>").Select(job => job.Index))
            .Where(end => end >= 0 && end < use).DefaultIfEmpty(-1).Max();
        return from >= 0 && !IsGuarded(body, from, use);
    }

    /// <summary>A question whether the page still shows a context, about one that was captured: not about what the page shows now.
    /// One that leaves out whether the page was left is none.</summary>
    private const string Question =
        @"(?:(?:PageStateApplyGuard\.|_contextBinding\.)?\b(?:IsShown|IsStillShown|ShouldApply|IsCurrent(?=\([^(),]+,)|IsNewestChoice|IsNewest|IsAnswerForShown)\((?!ShownContext\b|_selectedContextId\b|RequireSelectedContextId\b)[^()]*\))";

    /// <summary>
    /// The question alone changes nothing. It counts when "no" ends the method before the use, or when the use is in what
    /// only "yes" reaches.
    /// </summary>
    private static bool IsGuarded(string body, int from, int use)
    {
        var no = $@"\bif \((?:[^;{{}}]*\|\| )?(?:!{Question}|Superseded\(\)|\w*[gG]eneration != _\w+|CurrentCommitGenerationKey != key|_selectedContextId != \w+(?:\.\w+)?)(?:(?!&&)[^;{{}}])*?\)\s*(?:return\b|continue;|break;|throw\b|\{{[^{{}}]*?\b(?:return\b[^;]*;|continue;|break;|throw\b[^;]*;)\s*\}})";
        if (Regex.Matches(body[from..use], no).Any())
            return true;

        foreach (Match yes in Regex.Matches(body[from..use], $@"(?<!!){Question}[^;{{}}]*?(?<block>\{{)?(?=[^{{}};]*(?:;|\}}|$)|(?<=\{{))"))
        {
            var end = from + yes.Index + yes.Length;
            if (yes.Groups["block"].Success ? IsOpenAt(body, end, use) : body.IndexOf(';', from + yes.Index) >= use)
                return true;
        }

        return false;
    }

    private static bool IsOpenAt(string body, int from, int use)
    {
        for (var (i, depth) = (from, 1); i < use; i++)
        {
            depth += body[i] switch { '{' => 1, '}' => -1, _ => 0 };
            if (depth == 0)
                return false;
        }

        return true;
    }

    /// <summary>The properties of a class that compute what they give.</summary>
    private static IEnumerable<(string Name, string Body)> Properties(string source)
    {
        source = Regex.Replace(source, @"//.*", "");
        return Regex.Matches(source, @"^ {4}(?:private|public|protected|internal)[^\n;={]*?\b(\w+)\s*(?:=>\s*(?<body>[^;]*);|\{\s*(?<body>get\s*(?:=>|\{).*?)^ {4}\})", RegexOptions.Multiline | RegexOptions.Singleline)
            .Select(m => (m.Groups[1].Value, m.Groups["body"].Value));
    }

    /// <summary>
    /// A dialog can be closed, or opened for something else, while it waits between the click and its answer. The answer of a
    /// dialog that is gone started work in the context that was shown then.
    /// </summary>
    [Fact]
    public void No_dialog_answers_after_a_wait_without_asking_whether_it_is_still_the_same()
    {
        var late = Directory.EnumerateFiles(Path.Combine(PagesDirectory(), ".."), "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => LateAnswers(File.ReadAllText(file) + (File.Exists(file + ".cs") ? File.ReadAllText(file + ".cs") : "")).Select(answer => $"{Path.GetFileNameWithoutExtension(file)}.{answer}"))
            .Distinct().ToList();

        var unexpected = late.Except(LateAnswersOnPurpose.Keys).ToList();
        Assert.True(unexpected.Count == 0, "Ask after the wait whether the dialog is still the one of the click:" + Environment.NewLine + string.Join(Environment.NewLine, unexpected));
        Assert.Empty(LateAnswersOnPurpose.Keys.Except(late));
    }

    private const string SaysItIsDone = "The work is done by now and the page has to show it; the answer starts nothing.";
    private const string TestDropsItself = "RunEndpointTestAsync gives nothing when the dialog was closed or opened again.";

    private static readonly Dictionary<string, string> LateAnswersOnPurpose = new()
    {
        ["ConnectorModal.HandleValidSubmitAsync: OnSubmit"] = TestDropsItself,
        ["ConnectorModal.SubmitProGetAsync: OnSubmit"] = TestDropsItself,
        ["ReturnToDefaultOptionsModal.HandleProceedClick: OnProceed"] = "Closing the dialog, or other repositories in it, ends the countdown.",
        ["WorkspaceModal.OnTypeChosenAsync: UseGitVersionChanged"] = "Three values of one choice, set one after the other.",
        ["WorkspaceModal.OnTypeChosenAsync: UseGitHubActionsChanged"] = "Three values of one choice, set one after the other.",
        ["WorkspaceSettingsHost.SaveAsync: OnSaved"] = SaysItIsDone,
        ["FilterSearchInput.CommandKeyFromClient: OnCommandKeyDown"] = "One press of a key: the text it was pressed in, then the key.",
        ["FilterSearchInput.ClearFromClient: OnClear"] = "A box on the page, not a dialog: one click empties it and says so.",
        ["ChangesViewer.StepChangeAsync: OnPastLastChange"] = "A viewer on the page, not a dialog. Asks first whether another file came while its editor answered.",
        ["CreateFeatureModal.CreateAsync: OnCreated"] = SaysItIsDone,
        ["RemoveFeatureModal.RemoveAsync: OnRemoved"] = SaysItIsDone,
        ["WorkspaceContextBar.SelectContextAsync: SelectedContextIdChanged"] = "Asks first whether a newer choice was made.",
        ["WorkspaceContextBar.OnFeatureStatusChangedAsync: SelectedContextIdChanged"] = "Asks IsChosen: only a page that still shows the Feature of the panel loads it again.",
    };

    [Theory]
    [InlineData("await CountAsync(); await OnCreate.InvokeAsync(name);", "CreateAsync: OnCreate")]
    [InlineData("await CountAsync(); if (opening != _opening) Say(); await OnCreate.InvokeAsync(name);", "CreateAsync: OnCreate")]
    [InlineData("if (opening != _opening) return; await CountAsync(); await OnCreate.InvokeAsync(name);", "CreateAsync: OnCreate")]
    [InlineData("await CountAsync(); if (opening != _opening) return; await OnCreate.InvokeAsync(name);", null)]
    [InlineData("await CountAsync(); if (opening == _opening) await OnCreate.InvokeAsync(name);", null)]
    [InlineData("await OnCreate.InvokeAsync(name);", null)]
    // It closed itself with what it will answer in hand. What it reads after that is of the next opening.
    [InlineData("var name = _name; await OnCancel.InvokeAsync(); await OnCreate.InvokeAsync(name);", null)]
    [InlineData("await OnCancel.InvokeAsync(); await OnCreate.InvokeAsync(_name);", "CreateAsync: OnCreate")]
    [InlineData("await OnCancel.InvokeAsync(); await OnCreate.InvokeAsync(new(name, Repository));", "CreateAsync: OnCreate")]
    [InlineData("await CountAsync(); if (opening != _opening) return; await OnCancel.InvokeAsync(); await OnCreate.InvokeAsync(name);", null)]
    [InlineData("if (isOther) { await CountAsync(); return; } await OnCreate.InvokeAsync(name);", null)]
    [InlineData("var storing = OnRowsChanged.InvokeAsync(name); await OnCreate.InvokeAsync(name); await storing;", null)]
    // It only says that something is different now.
    [InlineData("await CountAsync(); await OnRowsChanged.InvokeAsync();", null)]
    [InlineData("await CountAsync(); await OnRowsChanged.InvokeAsync(name);", "CreateAsync: OnRowsChanged")]
    [InlineData("if (isEscape) { await OnCancel.InvokeAsync(); } else if (isEnter) await OnCreate.InvokeAsync(name);", null)]
    public void The_rule_sees_a_dialog_that_answers_late(string body, string? late)
    {
        var source = $$"""
            @code {
                [Parameter] public EventCallback<string> OnCreate { get; set; }
                [Parameter] public EventCallback OnCancel { get; set; }
                [Parameter] public EventCallback<string> OnRowsChanged { get; set; }
                [Parameter] public string? Repository { get; set; }
                private string _name = "";

                private async Task CreateAsync()
                {
                    {{body}}
                }
            }
            """;

        Assert.Equal(late is null ? [] : [late], LateAnswers(source));
    }

    private static List<string> LateAnswers(string source)
    {
        var callbacks = Regex.Matches(source, @"\bEventCallback(?:<.*>)?\s+(\w+)\s*\{").Select(m => m.Groups[1].Value).ToList();
        var members = Regex.Matches(source, @"^ {4}(?:\[[^\n]*?\]\s*)*(?:private|public|protected|internal)[^\n;={(]*?\b(\w+)\s*(?:=|;|\{)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToHashSet();
        return Methods(source).SelectMany(m => callbacks.Where(callback => IsLateAnswer(m.Body, callback)).Select(callback => $"{m.Name}: {callback}")).ToList();

        bool IsLateAnswer(string body, string callback) => Regex.Matches(body, $@"(?:await |return )?(?<![\w.]){callback}\.InvokeAsync\(").Any(answer =>
        {
            var (from, to, depth) = (answer.Index + answer.Length, answer.Index + answer.Length, 1);
            for (; to < body.Length && depth > 0; to++)
                depth += body[to] switch { '(' => 1, ')' => -1, _ => 0 };
            var given = body[from..(to - 1)];
            if (given.Length == 0 && Regex.IsMatch(callback, @"^On\w*Changed$"))
                return false;

            // Its own closing is no wait for an answer that is complete by then.
            var isComplete = !Regex.Matches(given, @"(?<![\w.""])\w+").Any(name => members.Contains(name.Value));
            // The other branch of an if is not before this one, nor is one that returns.
            var wait = Regex.Matches(body[..answer.Index], @"\bawait\b[^;]*;(?!\s*(?:return;\s*)?\}?\s*else\b|\s*return;)")
                .LastOrDefault(w => !isComplete || !Regex.IsMatch(w.Value, @"^await (?:OnCancel|OnClose)\.InvokeAsync\(\);$"));
            return wait is not null && !Regex.IsMatch(body[wait.Index..answer.Index],
                @"\bif \((?:opening != _opening|!Shows\(\w+\))\)\s*(?:return;|\{[^{}]*\breturn;\s*\})|\bif \(cancellation\.IsCancellationRequested\)\s*return\b|\bif \(opening == _opening\)\s*$");
        });
    }

    /// <summary>
    /// What a job brings back to the page belongs to the context it ran in. A value of the page is changed by it only after the
    /// question whether the page still shows that context; what is kept for each context (the errors) needs no question.
    /// </summary>
    [Fact]
    public void No_result_is_put_on_the_page_without_asking_whether_it_still_shows_the_context()
    {
        var found = new[] { "WorkspaceRepositories", "WorkspaceGitChanges" }.SelectMany(page => UnaskedWrites(SourcesOf(page)).Select(write => $"{page}.{write}"))
            // These load without a job: what follows an await is as late there.
            .Concat(new[] { "WorkspaceVersions", "WorkspacePackages", "WorkspaceDependencies", "WorkspaceDocuments", "WorkspaceActions" }
                .SelectMany(page => UnaskedWrites(SourcesOf(page), afterAnAwait: true).Select(write => $"{page}.{write}"))).Distinct().ToList();

        var unexpected = found.Except(WritesOnPurpose.Keys).ToList();
        Assert.True(unexpected.Count == 0, "Ask first whether the page still shows the context of the job:" + Environment.NewLine + string.Join(Environment.NewLine, unexpected));
        Assert.Empty(WritesOnPurpose.Keys.Except(found));
    }

    /// <summary>
    /// The reads of a load use the DbContext of the circuit, which the page shown next uses too. A page that was left, or shows
    /// another context by now, begins no further one.
    /// </summary>
    [Theory]
    [InlineData("WorkspaceVersions", "LoadAsync")]
    [InlineData("WorkspacePackages", "LoadAsync")]
    [InlineData("WorkspaceDependencies", "LoadAsync")]
    [InlineData("WorkspaceDocuments", "LoadAsync")]
    [InlineData("WorkspaceActions", "LoadWorkspaceAsync")]
    public void A_load_asks_between_two_reads_whether_it_goes_on(string page, string load)
    {
        var body = Assert.Single(SourcesOf(page).SelectMany(Methods), m => m.Name == load).Body;
        // The other side of a ?: is the same read, and a DbContext of its own is none yet.
        var reads = Regex.Matches(body, @"(?<!: )\bawait\b(?! using| DbContextFactory\.CreateDbContextAsync)").ToList();
        Assert.True(reads.Count > 1, "The scan found too few reads; it is broken.");

        Assert.All(reads.Zip(reads.Skip(1)), pair =>
            Assert.True(IsGuarded(body, pair.First.Index, pair.Second.Index), "Nothing asks before: " + body[pair.Second.Index..body.IndexOf(';', pair.Second.Index)]));
    }

    private static IEnumerable<string> SourcesOf(string page) =>
        PageFiles(page + ".*").Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".razor", StringComparison.Ordinal)).Select(File.ReadAllText);

    private const string EndOfTheRun = "One run at a time: the text is said when it ends, and cleared when the next one begins.";
    private const string OfTheWorkspace = "About the Workspace, not about a context.";
    private const string EndsWhatItBegan = "Ends or counts what this method began; there is one at a time on the page.";
    private const string Preference = "What the person prefers, the same in every context.";
    private const string OfTheBrowser = "The script of the page in the browser.";
    private const string WhatIsDrawn = "Which drawing the browser has: the next render compares it with what is shown.";
    private const string NewestRead = "Asks for its own read version, which every newer read and every new session raises.";
    private const string DialogOfTheMerge = "IsMergeDialogOf and IsDrillInOf ask whether it is the dialog of this pull request.";
    private const string EndedSearch = "ClearSearch ends the token of the search when the tree gets the files of another context.";

    private static readonly Dictionary<string, string> WritesOnPurpose = new()
    {
        ["WorkspaceRepositories.RunBulkReturnToDefaultAsync: _bulkReturnReconciliationError"] = EndOfTheRun,
        ["WorkspaceRepositories.RunBulkReturnToDefaultAsync: _bulkReturnWarnings"] = EndOfTheRun,
        ["WorkspaceRepositories.RunBulkReturnToDefaultAsync: _bulkReturnSkipped"] = EndOfTheRun,
        ["WorkspaceRepositories.ExecuteMergeAsync: _mergePrModal"] = DialogOfTheMerge,
        ["WorkspaceRepositories.ExecuteMergeAsync: _bulkMergeModal"] = DialogOfTheMerge,
        ["WorkspaceGitChanges.RunDebouncedSearchAsync: _searchInFlight"] = EndedSearch,
        ["WorkspaceGitChanges.RunDebouncedSearchAsync: _search"] = EndedSearch,
        ["WorkspaceGitChanges.RunDebouncedSearchAsync: _searchCollapsedKeys"] = EndedSearch,
        ["WorkspaceGitChanges.RunDebouncedSearchAsync: _arrivals"] = EndedSearch,
        ["WorkspaceGitChanges.BackFromEscapeAsync: _page"] = "The key of the person, and no result of a job.",
        ["WorkspaceGitChanges.HearAsync: _revision"] = "Only a count: the open file is looked at again. Asks first whether the page shows the context that was stored.",
        ["WorkspaceRepositories.WrapPageJob: _pendingRefreshAfterJob"] = "The refresh after it is about what the page shows then.",
        ["WorkspaceVersions.ReloadDefinitionFromDiskAsync: _definitionState"] = OfTheWorkspace,
        ["WorkspaceVersions.UpdateVersionsAsync: _updateCts"] = EndsWhatItBegan,
        ["WorkspaceVersions.UpdateVersionsAsync: isUpdating"] = EndsWhatItBegan,
        ["WorkspaceVersions.UpdateVersionsAsync: updateMessage"] = EndsWhatItBegan,
        ["WorkspaceVersions.RemoveFileAsync: errorMessage"] = "RunDefinitionActionAsync runs what it is given at once, so this is the click.",
        ["WorkspaceVersions.RemoveFileAsync: files"] = "The file is gone, whichever context lists it.",
        ["WorkspaceVersions.RemoveFileAsync: fileVersionConfigs"] = OfTheWorkspace,
        ["WorkspaceDocuments.OnAfterRenderAsync: _signalledRepositories"] = "Asks whether the signal is about the context that is shown.",
        ["WorkspaceVersions.RefreshDefinitionStateAsync: _definitionState"] = OfTheWorkspace,
        ["WorkspaceVersions.DefinitionAllowsChangesAsync: _definitionState"] = OfTheWorkspace,
        ["WorkspaceVersions.WriteVersionFilesToDefinitionAsync: _definitionState"] = OfTheWorkspace,
        ["WorkspaceVersions.SaveVersionPatternAsync: fileVersionConfigs"] = OfTheWorkspace,
        ["WorkspaceVersions.RunDefinitionActionAsync: _definitionBusy"] = EndsWhatItBegan,
        ["WorkspacePackages.OnInitializedAsync: _pageAccess"] = OfTheWorkspace,
        ["WorkspacePackages.SyncRegistriesAsync: isSyncingRegistries"] = EndsWhatItBegan,
        ["WorkspaceDependencies.OnInitializedAsync: _pageAccess"] = OfTheWorkspace,
        ["WorkspaceDependencies.LoadStoredViewAsync: _view"] = Preference,
        ["WorkspaceDependencies.OnAfterRenderAsync: _drawnGraph"] = WhatIsDrawn,
        ["WorkspaceDependencies.OnAfterRenderAsync: _drawnState"] = WhatIsDrawn,
        ["WorkspaceDependencies.DisposeAsync: _layoutDotNetRef"] = EndsWhatItBegan,
        ["WorkspaceDocuments.RestoreViewAsync: _restoringDocument"] = EndsWhatItBegan,
        ["WorkspaceDocuments.OnAfterRenderAsync: _module"] = OfTheBrowser,
        ["WorkspaceDocuments.OnAfterRenderAsync: _selfReference"] = OfTheBrowser,
        ["WorkspaceDocuments.ShowAsync: _isDocumentLoading"] = NewestRead,
        ["WorkspaceDocuments.SetModeAsync: _isDocumentLoading"] = NewestRead,
        ["WorkspaceDocuments.ReloadInPlaceAsync: _failedReloads"] = "Asks Superseded; the wait after that is on a branch that returns.",
        ["WorkspaceDocuments.ReloadInPlaceAsync: _loaded"] = "Asks Superseded; the wait after that is on a branch that returns.",
        ["WorkspaceDocuments.LoadPreferencesAsync: _showOutline"] = Preference,
        ["WorkspaceDocuments.LoadPreferencesAsync: _treeFollowsList"] = Preference,
        ["WorkspaceDocuments.LoadPreferencesAsync: _mode"] = Preference,
        ["WorkspaceActions.OnInitializedAsync: _pageAccess"] = OfTheWorkspace,
        ["WorkspaceActions.ToggleExcludeAiWorkflowsAsync: workspace"] = OfTheWorkspace,
        ["WorkspaceActions.ToggleExcludeAiWorkflowsAsync: _isTogglingAiFilter"] = EndsWhatItBegan,
        ["WorkspaceActions.RunFullRefreshAsync: _cts"] = "The await before it only renders, in the same turn.",
        ["WorkspaceActions.RunFullRefreshAsync: isRefreshing"] = "Asks for its own refresh generation, which ends with the context.",
        ["WorkspaceActions.AutoPollLoopAsync: _autoPollWakeCts"] = EndsWhatItBegan,
        ["WorkspaceActions.AutoPollLoopAsync: _autoPollOf"] = EndsWhatItBegan,
        ["WorkspaceActions.RunBulkAsync: _bulkWaitCts"] = EndsWhatItBegan,
        ["WorkspaceActions.RunBulkAsync: _bulkWaiting"] = EndsWhatItBegan,
        ["WorkspaceActions.RunBulkAsync: isRerunningAll"] = EndsWhatItBegan,
        ["WorkspaceActions.WaitForStartedRunsAsync: _rerunCompleted"] = EndsWhatItBegan,
        ["WorkspaceActions.OnContextSyncedAsync: _syncDebounceCts"] = EndsWhatItBegan,
        ["WorkspaceActions.OnRepositorySyncedAsync: _repositorySyncDebounceCts"] = EndsWhatItBegan,
    };

    [Theory]
    [InlineData("SafeInvoke(() => { _total = 1; });", "LoadAsync: _total")]
    [InlineData("await InvokeAsync(async () => { await ReadAsync(); _rows[id] = 1; });", "LoadAsync: _rows")]
    [InlineData("SafeInvoke(() => { if (_disposed) return; _total = 1; });", "LoadAsync: _total")]
    [InlineData("SafeInvoke(() => total = 1);", "LoadAsync: total")]
    [InlineData("SafeInvoke(() => { if (!IsShown(clicked)) return; _total = 1; });", null)]
    [InlineData("SafeInvoke(() => { if (jobContextGeneration != _contextGeneration) return; _total = 1; });", null)]
    [InlineData("SafeInvoke(() => { if (IsShown(clicked)) _total = 1; });", null)]
    [InlineData("SafeInvoke(() => { row.Total = 1; var local = 2; local = 3; });", null)]
    public void The_rule_sees_a_result_without_a_question(string body, string? found)
    {
        var source = $$"""
            public sealed partial class WorkspaceThings
            {
                private int _total;
                private int total;
                private readonly Dictionary<int, int> _rows = [];

                private async Task LoadAsync()
                {
                    {{body}}
                }
            }
            """;

        Assert.Equal(found is null ? [] : [found], UnaskedWrites([source]));
    }

    [Theory]
    [InlineData("var loaded = await ReadAsync(); _total = loaded;", "LoadAsync: _total")]
    [InlineData("_total = await ReadAsync();", "LoadAsync: _total")]
    [InlineData("var loaded = await ReadAsync(); if (!_contextBinding.IsCurrent(generation)) return; _total = loaded;", "LoadAsync: _total")]
    [InlineData("var loaded = await ReadAsync(); if (!_contextBinding.IsCurrent(generation, _disposed)) return; _total = loaded;", null)]
    [InlineData("_total = 0; await ReadAsync();", null)]
    // A collection is changed without an assignment.
    [InlineData("await ReadAsync(); _rows.Clear();", "LoadAsync: _rows")]
    [InlineData("var loaded = await ReadAsync(); _rows.Add(loaded, 1);", "LoadAsync: _rows")]
    [InlineData("await ReadAsync(); _rows.Remove(1);", "LoadAsync: _rows")]
    [InlineData("await ReadAsync(); if (!_contextBinding.IsCurrent(generation, _disposed)) return; _rows.Clear();", null)]
    [InlineData("await ReadAsync(); var rows = _rows.Count; row.Lines.Clear();", null)]
    // Not every "no" ends here.
    [InlineData("await ReadAsync(); if (!_contextBinding.IsCurrent(generation, _disposed) && isEmpty) return; _total = 1;", "LoadAsync: _total")]
    [InlineData("await ReadAsync(); if (!_contextBinding.IsCurrent(generation, _disposed) || isEmpty) return; _total = 1;", null)]
    public void The_rule_sees_a_result_of_a_load_without_a_question(string body, string? found)
    {
        var source = $$"""
            @code {
                private int _total;
                private readonly Dictionary<int, int> _rows = [];

                private async Task LoadAsync()
                {
                    {{body}}
                }
            }
            """;

        Assert.Equal(found is null ? [] : [found], UnaskedWrites([source], afterAnAwait: true));
        // The same written as one expression, which has semicolons of its own inside.
        var asExpression = source.Replace("LoadAsync()\r\n", "LoadAsync()\n", StringComparison.Ordinal);
        asExpression = asExpression[..asExpression.IndexOf("LoadAsync()\n", StringComparison.Ordinal)] + "LoadAsync() => Run(() =>\n    {\n" + body + "\n    });\n}\n";
        Assert.Equal(found is null ? [] : [found], UnaskedWrites([asExpression], afterAnAwait: true));
    }

    private const string Write = @"(?<![\w.])(\w+)(?:\.\w+|\[[^\]]*\])*\s*(?:\+\+|(?:\?\?|[-+|&])?=(?![=>]))|(?<![\w.])(\w+)\.(?:Clear|Add|AddRange|Insert|Remove|RemoveAll|UnionWith)\(";

    private static string FieldOf(Match write) => write.Groups[write.Groups[1].Success ? 1 : 2].Value;

    private static List<string> UnaskedWrites(IEnumerable<string> sources, bool afterAnAwait = false)
    {
        var all = sources.ToList();
        var fields = all.SelectMany(source => Regex.Matches(source, @"^ {4}(?:private|internal)(?! const)[^\n;={(]*?(?:\([^\n;={]*?\)\??[^\n;={(]*?)?\b(\w+)\s*(?:=(?!>)|;)", RegexOptions.Multiline)).Select(m => m.Groups[1].Value).ToHashSet();
        var writes = new List<string>();
        foreach (var (name, _, body) in all.SelectMany(Methods))
        {
            foreach (Match start in Regex.Matches(body, @"\b(?:SafeInvoke|InvokeAsync)\((?:async )?\(\) =>"))
            {
                var (from, to, depth) = (start.Index + start.Length, start.Index + start.Length, 0);
                for (; to < body.Length && depth >= 0; to++)
                    depth += body[to] switch { '(' or '{' or '[' => 1, ')' or '}' or ']' => -1, _ => 0 };
                writes.AddRange(Regex.Matches(body[..to], Write)
                    .Where(write => write.Index >= from && fields.Contains(FieldOf(write)) && !IsGuarded(body, from, write.Index))
                    .Select(write => $"{name}: {FieldOf(write)}").Distinct());
            }

            if (afterAnAwait)
                writes.AddRange(Regex.Matches(body, Write)
                    // What stands before "= await" is written when the wait is over.
                    .Where(write => fields.Contains(FieldOf(write)) && (IsLate(body, write.Index) || Regex.IsMatch(body[(write.Index + write.Length)..], @"^\s*\(?await\b")))
                    .Select(write => $"{name}: {FieldOf(write)}"));
        }

        return writes.Distinct().ToList();
    }

    /// <summary>
    /// What changes a checkout takes the Workspace and the context from the click. It never looks at the page for them, not
    /// even before an await: it may itself have been called after one.
    /// </summary>
    [Fact]
    public void A_mutation_of_the_Changes_page_never_asks_the_page_for_its_context()
    {
        var methods = PageFiles("WorkspaceGitChanges*.cs").SelectMany(f => Methods(File.ReadAllText(f))).ToList();
        var ofAMutation = methods.Where(m => IsOfAMutation(m.Parameters)).ToList();

        Assert.Contains("ResolveCheckoutAsync", ofAMutation.Select(m => m.Name));
        Assert.Contains("PersistMutationResultAsync", ofAMutation.Select(m => m.Name));
        Assert.All(ofAMutation, m => Assert.False(ReadsThePage(m.Body), m.Name + " reads the context of the page."));

        // And every method that changes one is such a method, or the click itself.
        var changing = methods.Where(m => Regex.IsMatch(m.Body, @"\b\w+\.(Stage|Unstage|Discard|Commit|Push)Async\(")).ToList();
        Assert.NotEmpty(changing);
        Assert.All(changing, m => Assert.True(
            ofAMutation.Contains(m) || Regex.IsMatch(m.Body, @"^\{\s*if \(StartMutation\((workspaceRepositoryId|RepositoriesOf\(files\))?\) is not \{ \} mutation( \|\| !IsWorkingRow\(workspaceRepositoryId, rowKey\))?\)"), m.Name + " does not know the context of the click."));
    }

    /// <summary>It gets the context of the page also through a method that looks for it by itself.</summary>
    [Fact]
    public void A_mutation_of_the_Changes_page_calls_nothing_that_asks_the_page_for_its_context() =>
        Assert.Empty(ContextOfThePageInMutations(PageFiles("WorkspaceGitChanges*.cs").Select(File.ReadAllText)));

    [Theory]
    // A property gives the context as well as a method does.
    [InlineData("PathResolver.GetWorkerArgsAsync(ShownContext)", "ApplyAsync calls ShownContext")]
    [InlineData("PathResolver.GetWorkerArgsAsync(Shown.Id)", "ApplyAsync calls Shown")]
    [InlineData("PathResolver.GetWorkerArgsAsync(mutation.ShownContext)", null)]
    [InlineData("ResolveRepositoryAsync(link)", "ApplyAsync calls ResolveRepositoryAsync")]
    [InlineData("FindAsync(link)", "ApplyAsync calls FindAsync")]
    [InlineData("ResolveRepositoryAsync(mutation.ContextId, link)", null)]
    [InlineData("PathResolver.ResolveRepositoryAsync(link)", null)]
    public void The_rule_sees_a_context_that_is_read_by_a_method_in_between(string call, string? offender)
    {
        var parameters = call.Contains("ContextId") ? "WorkspaceFeatureContextId contextId, int link" : "int link";
        var context = call.Contains("ContextId") ? "contextId" : "RequireSelectedContextId()";
        var source = $$"""
            public sealed partial class WorkspaceGitChanges
            {
                private async Task ApplyAsync(PageMutation mutation, int link)
                {
                    var repository = await {{call}};
                }

                private WorkspaceFeatureContextId ShownContext => RequireSelectedContextId();

                private (WorkspaceFeatureContextId Id, bool IsFeature) Shown
                {
                    get { return (ShownContext, true); }
                }

                private async Task<string?> FindAsync(int link) => await ResolveRepositoryAsync(link);

                private async Task<string?> ResolveRepositoryAsync({{parameters}})
                {
                    return await PathResolver.GetWorkerArgsAsync({{context}});
                }
            }
            """;

        Assert.Equal(offender is null ? [] : [offender], ContextOfThePageInMutations([source]));
    }

    /// <summary>These show the page again after a mutation, so what the page shows now is what they are about.</summary>
    private static readonly string[] ShowsThePage = ["LoadAsync"];

    /// <summary>Properties about the page that a mutation may ask for, with the reason.</summary>
    private static readonly Dictionary<string, string> AboutThePage = new()
    {
        ["IsJobRunning"] = "Whether the page may start something now; what it starts names the context of the click.",
        ["CommitMessageWriter"] = "The AI tool the person chose for this Workspace, read at the click.",
    };

    private static List<string> ContextOfThePageInMutations(IEnumerable<string> sources)
    {
        var all = sources.ToList();
        var methods = all.SelectMany(Methods).Where(m => !ShowsThePage.Contains(m.Name))
            .Concat(all.SelectMany(Properties).Where(p => !AboutThePage.ContainsKey(p.Name)).Select(p => (p.Name, Parameters: "", p.Body))).ToList();
        var others = methods.Where(m => !IsOfAMutation(m.Parameters)).ToList();
        var asking = others.Where(m => ReadsThePage(m.Body)).Select(m => m.Name).ToHashSet();
        while (others.Where(m => !asking.Contains(m.Name) && Called(m.Body).Any()).Select(m => m.Name).ToList() is { Count: > 0 } more)
            asking.UnionWith(more);
        return methods.Where(m => IsOfAMutation(m.Parameters)).SelectMany(m => Called(m.Body).Select(name => $"{m.Name} calls {name}")).ToList();

        IEnumerable<string> Called(string body) => asking.Where(name => Regex.IsMatch(body, $@"(?<![\w.""]){name}\b(?!\s*(=(?!=)|:))"));
    }

    private static bool IsOfAMutation(string parameters) => Regex.IsMatch(parameters, @"\b(PageMutation|MutationCheckout)\b");

    private static bool ReadsThePage(string body) => ContextUse.IsMatch(body) || Regex.IsMatch(body, @"(?<![\w.{])WorkspaceId\b(?!\s*=(?!=))");

    /// <summary>A use of the context. A comparison, a check for null and an assignment are none.</summary>
    private static readonly Regex ContextUse = new(
        @"\bRequireSelectedContextId\(\)|(?<!(==|!=) )\b_selectedContextId\b(?!(\?\.Value)? (==|!=|=) | is (not )?null| is WorkspaceFeatureContextId selected && selected\.Value != | is \{ \} current && current\.Value == )|\b_isFeatureContext\b(?! = | \|\| _selectedContextId\?\.Value != )",
        RegexOptions.Compiled);

    /// <summary>The methods of a class, comments left out.</summary>
    private static List<(string Name, string Parameters, string Body)> Methods(string source)
    {
        // The two slashes of an address are no comment.
        source = Regex.Replace(source, @"(?<!:)//.*", "");
        return Regex.Matches(source, @"^ {4}(?:\[[^\]]*\]\s*)?(?:private|public|protected|internal)[^\n;={]*?\b(\w+)\s*\(([^{;]*?)\)\s*(?=\{|=>\s)", RegexOptions.Multiline)
            .Select(m =>
            {
                var from = m.Index + m.Length;
                var isExpression = source[from] != '{';
                var (depth, to) = (0, from);
                // An expression ends at the semicolon that is in no lambda of it, a block at its brace.
                for (; to < source.Length; to++)
                {
                    if (isExpression && depth == 0 && source[to] == ';')
                        break;
                    depth += source[to] switch { '{' => 1, '}' => -1, '(' or '[' when isExpression => 1, ')' or ']' when isExpression => -1, _ => 0 };
                    if (!isExpression && depth == 0)
                    {
                        to++;
                        break;
                    }
                }

                return (m.Groups[1].Value, m.Groups[2].Value, source[from..to]);
            }).ToList();
    }

    [Fact]
    public void Sync_status_is_written_on_the_dispatcher()
    {
        var sync = ReadPage("WorkspaceRepositories.Sync.cs");
        Assert.Contains("setRepoSyncStatus: (repoId, status) => SafeInvoke(", sync);
    }

    [Fact]
    public void Reload_loads_off_the_dispatcher_and_applies_on_it()
    {
        var loading = ReadPage("WorkspaceRepositories.Loading.cs");
        var load = MethodBody(loading, "LoadWorkspaceReloadSnapshotAsync()");
        foreach (var write in new[] { "workspace =", "_headerState =", "prByRepositoryId =", "repoSyncStatus =", "BuildSlots(", "_linkByRepoId.", "totalCount =", "SetPageError(", "_loadError =" })
            Assert.DoesNotContain(write, load);

        var refresh = MethodBody(loading, "private async Task RefreshFromSync(Action? onFailed = null)");
        Assert.Contains("await InvokeAsync(() => ApplyWorkspaceReloadSnapshotAsync(snapshot));", refresh);
        foreach (var write in new[] { "workspace =", "BuildSlots(", "repoSyncStatus =" })
            Assert.DoesNotContain(write, refresh);

        var apply = MethodBody(loading, "ApplyWorkspaceReloadSnapshotAsync(WorkspaceReloadSnapshot snapshot)");
        Assert.StartsWith("if (!PageStateApplyGuard.ShouldApply(_disposed, snapshot.ContextGeneration, _contextGeneration))", apply.TrimStart('{', '\r', '\n', ' '));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    // First load and context switch never ask to keep the rows.
    [InlineData(false, true, false, false)]
    // Nothing on screen yet, or a clearing reload already blanked the grid.
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void Search_reload_keeps_the_rows_only_on_a_loaded_grid(
        bool requested, bool hasLoadedOnce, bool isLoading, bool expected)
    {
        Assert.Equal(expected, WorkspaceRepositories.ShouldKeepRowsWhileLoading(requested, hasLoadedOnce, isLoading));
    }

    [Theory]
    [InlineData(false, 5, 5, 2, 2, false, true)]
    // Superseded by a newer search, page gone, context switched, or a clearing reload began meanwhile.
    [InlineData(false, 5, 6, 2, 2, false, false)]
    [InlineData(true, 5, 5, 2, 2, false, false)]
    [InlineData(false, 5, 5, 2, 3, false, false)]
    [InlineData(false, 5, 5, 2, 2, true, false)]
    public void Search_result_replaces_the_rows_only_when_it_is_still_current(
        bool disposed, int queryGeneration, int currentQueryGeneration,
        int contextGeneration, int currentContextGeneration, bool isLoading, bool expected)
    {
        Assert.Equal(expected, WorkspaceRepositories.ShouldApplyKeptReload(
            disposed, queryGeneration, currentQueryGeneration, contextGeneration, currentContextGeneration, isLoading));
    }

    /// <summary>
    /// A search edit used to clear the grid and raise the loading flag before its queries ran, so any render in
    /// between dropped the whole table and the "N repositories" count, then drew them again (flicker).
    /// </summary>
    [Fact]
    public void Search_reload_does_not_blank_the_grid_while_its_queries_run()
    {
        var search = ReadPage("WorkspaceRepositories.Search.cs");
        Assert.Contains("ResetAndLoadFromTopAsync(restoreScroll: false, keepRowsWhileLoading: true)", search);

        var reset = MethodBody(ReadPage("WorkspaceRepositories.Loading.cs"), "private async Task ResetAndLoadFromTopAsync(");
        var keptStart = reset.IndexOf("var newHeaderState =", StringComparison.Ordinal);
        var guard = reset.IndexOf("if (!ShouldApplyKeptReload(", StringComparison.Ordinal);
        Assert.True(keptStart >= 0 && guard > keptStart, "The kept-rows branch or its apply guard was not found.");

        // Between the first query and the guard nothing the markup reads may change.
        var whileLoading = reset[keptStart..guard];
        foreach (var write in new[] { "ClearGridState(", "isInitialLoading =", "totalCount =", "_headerState =", "BuildSlots(", "_appliedSearch =", "ApplyItemsFromDtos(" })
            Assert.DoesNotContain(write, whileLoading);

        // The count text and the empty-state rows follow the search that was applied, not the one being typed.
        var state = ReadPage("WorkspaceRepositories.State.cs");
        Assert.Contains("private bool HasSearchFilter => !string.IsNullOrWhiteSpace(_appliedSearch);", state);
    }

    /// <summary>The text from the method's opening brace to its matching closing brace.</summary>
    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method '{signature}' was not found.");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
                return source[open..(i + 1)];
        }
        throw new InvalidOperationException($"Method '{signature}' has no closing brace.");
    }

    /// <summary>
    /// Coordinator contract step 8.6: every Git Changes page job names its intent, and the helper locks the context
    /// captured when the job is queued (structural only for an intent that writes shared rows), not the whole Workspace.
    /// </summary>
    [Fact]
    public void Git_Changes_page_jobs_lock_the_queued_context_with_a_named_intent()
    {
        var helper = ReadPage("WorkspaceGitChanges.JobHelper.cs");
        Assert.Contains("StartPageJobFor(mutation, PageJobKey, label, descriptor, async (job, ct) =>", helper);
        Assert.Contains("JobService.StartWorkspaceJob(jobKey, label, descriptor, scope,", helper);
        // Commit and Push locks the whole Workspace; the context of the click says which Feature it is for.
        Assert.Contains("workingContextId: mutation.ContextId);", helper);
        Assert.Contains("OperationScope.Context(mutation.WorkspaceId, mutation.ContextId)", helper);
        Assert.DoesNotContain("JobService.StartJob(PageJobKey,", helper);

        var calls = PageFiles("WorkspaceGitChanges*.cs")
            .SelectMany(f => File.ReadAllLines(f).Select(l => (File: Path.GetFileName(f), Line: l.Trim())))
            .Where(x => x.Line.StartsWith("StartPageJob(", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, c => Assert.True(
            c.Line.Contains("OperationDescriptors.Changes", StringComparison.Ordinal)
            || c.Line == "StartPageJob(",
            c.File + ": " + c.Line));

        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesStage.Structural);
        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesUnstage.Structural);
        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesCommit.Structural);
        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesDiscard.Structural);
        Assert.True(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesCommitAndPush.Structural);
    }

    /// <summary>
    /// A job that locks the whole Workspace does not say by itself which Feature it is for, so a removal of that Feature did not
    /// refuse it and did not wait for it. Its start names the context of the click.
    /// </summary>
    [Fact]
    public void Every_structural_start_of_a_page_names_its_working_context()
    {
        var starts = PageFiles("*.cs").Concat(PageFiles("*.razor"))
            .SelectMany(file => Regex.Matches(Regex.Replace(File.ReadAllText(file), @"//.*", ""), @"(?<!private \w+ )\b(StartPageJob|StartStructuralJob|JobService\.StartJob)\((?<arguments>.*?)(async )?(\(\w+, \w+\) =>|work\b)", RegexOptions.Singleline)
                .Select(m => (File: Path.GetFileName(file), Method: m.Groups[1].Value, Arguments: Regex.Replace(m.Groups["arguments"].Value, @"\s+", " ").Trim())))
            // Those of the Changes page take the click itself; Git_Changes_page_jobs_lock_the_queued_context_with_a_named_intent holds them.
            .Where(start => !start.File.StartsWith("WorkspaceGitChanges", StringComparison.Ordinal))
            .ToList();

        Assert.True(starts.Count > 25, "The scan found too few starts; it is broken.");
        Assert.All(starts.Where(s => s.Method != "JobService.StartJob"), s =>
            Assert.True(Regex.IsMatch(s.Arguments, @", (jobContextId|contextId|command\.ContextId|approval\.ContextId),( WrapPageJob\()?$"), $"{s.File}: {s.Arguments}"));
        // The one place that calls the service, and it passes the context on.
        Assert.Equal(("WorkspaceRepositories.JobHelper.cs", "JobService.StartJob", "PageJobKey, label,"), Assert.Single(starts, s => s.Method == "JobService.StartJob"));
        Assert.Contains("workingContextId: contextId)", ReadPage("WorkspaceRepositories.JobHelper.cs"));
    }

    /// <summary>The operations refuse a change in a Feature that is being removed, and a removal waits for them. The Worker client does neither.</summary>
    [Fact]
    public void No_component_changes_a_checkout_through_the_Worker_client()
    {
        var components = Path.Combine(PagesDirectory(), "..");
        var offenders = Directory.EnumerateFiles(components, "*.*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cs" or ".razor")
            .Where(f => File.ReadAllText(f) is var text && Regex.Matches(text, @"IGitChangesWorkerClient (\w+)")
                .Any(client => Regex.IsMatch(text + string.Concat(PartsOf(f)), $@"\b{client.Groups[1].Value}\s*\.\s*(Discard|Stage|Unstage|Commit)Async\(")))
            .Select(Path.GetFileName);

        Assert.Empty(offenders);

        // A page is one class in several files: the client is injected in one and used in another.
        static IEnumerable<string> PartsOf(string file) =>
            Directory.EnumerateFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file).Split('.')[0] + ".*").Select(File.ReadAllText);
    }

    /// <summary>
    /// Issue 3: the Repositories Fetch jobs took the structural lock (their key was the bare path), so work in any other
    /// context, an AI operation included, refused them. Each now locks only the context captured when it is queued.
    /// </summary>
    [Theory]
    [InlineData("WorkspaceRepositories.Branches.cs", "private Task FetchSwitchBranchModalAsync()", "OperationDescriptors.RepositoriesFetchBranches")]
    [InlineData("WorkspaceRepositories.Branches.cs", "private async Task FetchCommonBranchesAcrossWorkspaceAsync()", "OperationDescriptors.RepositoriesFetchBranches")]
    [InlineData("WorkspaceRepositories.Sync.cs", "private Task FetchForIdsAsync(", "OperationDescriptors.RepositoriesFetch")]
    [InlineData("WorkspaceRepositories.Sync.cs", "private Task QuickFetchAsync()", "OperationDescriptors.RepositoriesFetch")]
    public void Repositories_fetch_jobs_lock_only_the_context_they_were_queued_for(string file, string signature, string descriptor)
    {
        var body = MethodBody(ReadPage(file), signature);

        Assert.Contains(descriptor + ", jobContextId,", body);
        Assert.DoesNotContain("StartPageJob(", body);
        Assert.DoesNotContain("JobService.StartJob(", body);
        // The context is captured before the first await, so a switch while links load cannot retarget the fetch.
        var capture = body.IndexOf("var jobContextId = RequireSelectedContextId();", StringComparison.Ordinal);
        var firstAwait = body.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(capture >= 0 && (firstAwait < 0 || capture < firstAwait), "The context must be captured before the first await.");

        var helper = ReadPage("WorkspaceRepositories.JobHelper.cs");
        Assert.Contains("JobService.StartWorkspaceJob(key, label, descriptor, OperationScope.Context(WorkspaceId, contextId), work);", helper);
    }

    /// <summary>
    /// Issue 16a: the Repositories context selector was disabled by a person's job in any context, and the actions by
    /// the Workspace-wide flag. The selector follows this page's own overlay job; the actions ask for the selected context.
    /// </summary>
    [Fact]
    public void Repositories_selector_follows_its_own_job_and_the_actions_ask_for_the_selected_context()
    {
        var state = ReadPage("WorkspaceRepositories.State.cs");
        Assert.Contains("private bool IsJobRunning => RepositoriesPageJobs.IsBusy(JobService, WorkspaceId, _selectedContextId, _isFeatureContext);", state);
        Assert.Contains("RepositoriesPageJobs.IsContextSelectorLocked(JobService, new Uri(NavigationManager.Uri))", state);

        var page = ReadPage("WorkspaceRepositories.razor");
        Assert.Contains("IsContextSelectorLocked=\"@IsOwnPageJobRunning\"", page);

        var header = File.ReadAllText(Path.Combine(PagesDirectory(), "..", "Shared", "WorkspaceRepositoriesHeader.razor"));
        Assert.Contains("Disabled=\"@IsContextSelectorLocked\">", header);
        Assert.DoesNotContain("Disabled=\"@(IsSyncing || IsUpdating || IsPushing)\">", header);
    }

    /// <summary>
    /// Issue 16b: Commit with "Generate commit message" wrote the message as the first step of the commit job, so the
    /// context lock was held for the whole AI CLI run. The message is now written first, with no lock.
    /// </summary>
    [Fact]
    public void Commit_writes_the_AI_message_before_it_starts_the_locked_job()
    {
        var multiRepo = ReadPage("WorkspaceGitChanges.MultiRepo.cs");
        var core = MethodBody(multiRepo, "private void CommitWorkspaceCoreAsync(");
        Assert.Contains("WorkspaceCommitMessageFirst.TryStart(", core);
        Assert.DoesNotContain("StartPageJob(", core);
        // The write still shows the loading overlay and its terminal.
        Assert.Contains("WorkspaceCommitMessageFirst.WithOverlayAsync(", core);

        var job = MethodBody(multiRepo, "private void StartCommitJob(");
        Assert.DoesNotContain("GenerateCommitMessage", job);
        Assert.Contains("messageWrittenForClick: messageWriter is not null", job);

        Assert.DoesNotContain("GenerateCommitMessageInJobAsync", ReadPage("WorkspaceGitChanges.Ai.cs"));
    }

    private static string ReadPage(string fileName) => File.ReadAllText(Path.Combine(PagesDirectory(), fileName));

    private static IEnumerable<string> PageFiles(string pattern) => Directory.EnumerateFiles(PagesDirectory(), pattern);

    private static string PagesDirectory([CallerFilePath] string thisFile = "")
    {
        // The build output can live outside the repository (--artifacts-path), so fall back to this source file's location.
        foreach (var origin in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(thisFile)! })
        {
            var dir = new DirectoryInfo(origin);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "GrayMoon.slnx")))
                dir = dir.Parent;
            if (dir != null)
                return Path.Combine(dir.FullName, "src", "GrayMoon.App", "Components", "Pages");
        }
        throw new InvalidOperationException("GrayMoon.slnx was not found above the test output or the test source.");
    }
}
