using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Jint;
using Jint.Native;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// Monaco can take any time to load. What is asked of the viewer meanwhile is shown when it is there, and a Monaco that
/// cannot be loaded is said in the place of the diff.
/// </summary>
public sealed class GitDiffViewerLoadTests
{
    private const string Failure = "The diff viewer could not be loaded.";
    private const string Missing = "The diff could not be shown.";
    private const string Loading = "Loading the diff viewer";

    [Theory]
    [InlineData("import")]
    [InlineData("init")]
    public async Task A_diff_asked_for_while_Monaco_loads_is_shown_when_it_is_there(string held)
    {
        await using var rig = new Rig(held);

        // The question is over before Monaco comes, however long that takes.
        await rig.DoAsync(v => v.SetDiffAsync(Diff("a"), revealLast: true));
        Assert.Contains(Loading, await rig.Renderer.HtmlAsync());
        await rig.ArriveAsync();

        var html = await rig.Renderer.HtmlAsync();
        Assert.Equal(["a"], rig.Shown);
        Assert.Equal(true, rig.Js.Calls.Single(c => c.Name == "setDiff").Args[4]);
        Assert.DoesNotContain(Loading, html);
        Assert.DoesNotContain(Failure, html);
    }

    [Fact]
    public async Task Only_the_last_document_view_mode_and_options_are_taken()
    {
        await using var rig = new Rig("init");

        await rig.DoAsync(v => v.SetDiffAsync(Diff("old")));
        await rig.DoAsync(v => v.SetViewModeAsync(GitDiffViewMode.Inline));
        await rig.DoAsync(v => v.SetOptionsAsync(new GitDiffViewerOptions(WordWrap: true)));
        await rig.DoAsync(v => v.ClearAsync());
        await rig.DoAsync(v => v.SetViewModeAsync(GitDiffViewMode.SideBySide));
        await rig.DoAsync(v => v.SetOptionsAsync(new GitDiffViewerOptions(IgnoreWhitespace: true)));
        await rig.DoAsync(v => v.SetDiffAsync(Diff("new")));
        await rig.ArriveAsync();
        await rig.DoAsync(v => v.SetDiffAsync(Diff("after")));

        Assert.Equal(["setViewMode", "setOptions", "setDiff", "setDiff"], rig.Asked);
        Assert.Equal(["new", "after"], rig.Shown);
        Assert.Equal("side-by-side", rig.Js.Calls.Single(c => c.Name == "setViewMode").Args[1]);
        Assert.Contains("wordWrap = False, ignoreWhitespace = True", rig.Js.Calls.Single(c => c.Name == "setOptions").Args[1]!.ToString());
    }

    [Fact]
    public async Task A_document_that_was_taken_back_does_not_appear()
    {
        await using var rig = new Rig("init");

        await rig.DoAsync(v => v.SetDiffAsync(Diff("a")));
        await rig.DoAsync(v => v.ClearAsync());
        await rig.ArriveAsync();

        Assert.Equal(["clear"], rig.Asked);
    }

    [Theory]
    [InlineData("import")]
    [InlineData("init")]
    public async Task A_Monaco_that_cannot_be_loaded_is_said_in_the_place_of_the_diff(string failing)
    {
        await using var rig = new Rig(failing);
        rig.Js.Failures[failing] = new JSException("Loading \"vs/editor/editor.main\" failed");

        await rig.DoAsync(v => v.SetDiffAsync(Diff("a")));
        await rig.ArriveAsync();
        await rig.DoAsync(v => v.SetDiffAsync(Diff("b")));

        var html = await rig.Renderer.HtmlAsync();
        Assert.Contains(Failure, html);
        Assert.DoesNotContain(Loading, html);
        Assert.Empty(rig.Asked);
        // "Next change" goes on to the next file instead of standing still.
        Assert.False(await rig.StepAsync());
    }

    /// <summary>The editor is there. Only this document is missing, and the next one is shown.</summary>
    [Theory]
    [InlineData("setDiff", typeof(JSException))]
    [InlineData("setDiff", typeof(TaskCanceledException))]
    [InlineData("setViewMode", typeof(JSException))]
    [InlineData("setOptions", typeof(JSException))]
    public async Task A_waiting_call_that_fails_does_not_end_the_viewer(string failing, Type failure)
    {
        await using var rig = new Rig("init");
        rig.Js.Failures[failing] = (Exception)System.Activator.CreateInstance(failure, "no")!;
        await rig.DoAsync(v => v.SetViewModeAsync(GitDiffViewMode.Inline));
        await rig.DoAsync(v => v.SetOptionsAsync(new GitDiffViewerOptions(WordWrap: true)));
        await rig.DoAsync(v => v.SetDiffAsync(Diff("a")));
        await rig.ArriveAsync();

        var html = await rig.Renderer.HtmlAsync();
        Assert.DoesNotContain(Failure, html);
        Assert.Equal(failing == "setDiff", html.Contains(Missing));

        rig.Js.Failures.Clear();
        await rig.DoAsync(v => v.SetDiffAsync(Diff("b")));
        Assert.Equal("b", rig.Shown[^1]);
        Assert.DoesNotContain(Missing, await rig.Renderer.HtmlAsync());
    }

    /// <summary>As before: who asked when the editor was there gets the error, and says it.</summary>
    [Fact]
    public async Task A_call_that_fails_later_is_the_error_of_who_asked()
    {
        await using var rig = new Rig("init");
        await rig.ArriveAsync();
        rig.Js.Failures["setDiff"] = new JSException("no");

        await Assert.ThrowsAsync<JSException>(() => rig.DoAsync(v => v.SetDiffAsync(Diff("a"))));

        Assert.DoesNotContain(Failure, await rig.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task An_editor_that_was_not_created_is_a_failure_too()
    {
        await using var rig = new Rig("init", isCreated: false);

        await rig.ArriveAsync();

        Assert.Contains(Failure, await rig.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_step_while_Monaco_loads_stays_in_the_file()
    {
        await using var rig = new Rig("init");

        Assert.True(await rig.StepAsync());
        await rig.ArriveAsync();

        Assert.Empty(rig.Asked);
    }

    [Theory]
    [InlineData("import", false)]
    [InlineData("init", false)]
    [InlineData("init", true)]
    public async Task A_viewer_that_ended_while_Monaco_loaded_shows_and_says_nothing(string held, bool fails)
    {
        await using var rig = new Rig(held);
        if (fails)
            rig.Js.Failures["init"] = new JSException("gone");
        await rig.DoAsync(v => v.SetDiffAsync(Diff("a")));

        await rig.EndAsync();
        await rig.ArriveAsync();
        await rig.DoAsync(v => v.SetDiffAsync(Diff("b")));

        Assert.Empty(rig.Shown);
        Assert.DoesNotContain(Failure, await rig.Renderer.HtmlAsync());
        if (held == "import")
            Assert.Equal(0, rig.Js.Count("init"));
    }

    /// <summary>The file is read meanwhile, so that only Monaco is waited for.</summary>
    [Fact]
    public async Task The_viewer_of_Changes_reads_a_file_while_Monaco_loads()
    {
        var history = new FakeHistory().Changed(FakeHistory.ApiRange, FakeHistory.Change("src/a.cs")).Put(FakeHistory.Parent, "src/a.cs", "before").Put(FakeHistory.Commit, "src/a.cs", "after");
        using var reader = new CommitChangesReader(history, FakeHistory.Moment(), HistoricalComparison.ThisCommit, NullLogger.Instance);
        var source = new CommitViewerSource(reader, history, new HistoricalMarkdownRenderer(history, new MarkdownProseDiffService()));
        var (held, browser, shown) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new MapBrowser().Answer("init", _ => true), new TaskCompletionSource<ViewerDocument>());
        browser.Wait = name => name == "init" ? held.Task : Task.CompletedTask;
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(browser).AddSingleton<IToastService>(new ToastService())
            .AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge { IsWorkerConnected = true })).BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);

        var rendering = renderer.RenderAsync<ChangesViewer>(new()
        {
            ["Source"] = source, ["File"] = new ViewerFile(FakeHistory.ApiId, "src/a.cs", null, false, FakeHistory.Commit),
            ["OnShown"] = EventCallback.Factory.Create<ViewerDocument>(this, shown.SetResult),
        });
        Assert.Equal("after", (await shown.Task.WaitAsync(TimeSpan.FromSeconds(20))).Diff.ModifiedContent);
        Assert.Contains(Loading, await renderer.HtmlAsync());
        Assert.Equal(0, browser.Count("setDiff"));
        held.SetResult();
        await rendering.WaitAsync(TimeSpan.FromSeconds(20));

        await renderer.HtmlWhenAsync(html => !html.Contains(Loading));
        Assert.Equal("after", Assert.Single(browser.Calls, c => c.Name == "setDiff").Args[2]);
    }

    /// <summary>The element can leave the page while Monaco loads; nobody would end an editor that is created then.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_script_creates_no_editor_for_an_element_that_left_the_page(bool isConnected)
    {
        var script = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "GitDiffViewer.razor.js"));
        var engine = new Engine();
        engine.Execute("""
            var created = 0, window = {}, element = { isConnected: true, addEventListener() {} };
            var document = { getElementById: () => element };
            class ResizeObserver { observe() {} disconnect() {} }
            """);
        engine.Execute(script.Replace("\nexport ", "\n", StringComparison.Ordinal));
        engine.SetValue("isConnected", isConnected);
        engine.Execute("""
            ensureMonacoLoaded = async () => {
                element.isConnected = isConnected;
                return { editor: { setTheme() {}, createDiffEditor() { created++; return { getLineChanges: () => [], onDidUpdateDiff: () => null }; } } };
            };
            """);

        Assert.Equal(isConnected, engine.Evaluate("init('viewer', {})").UnwrapIfPromise().AsBoolean());
        Assert.Equal(isConnected ? 1 : 0, engine.Evaluate("created").AsNumber());
    }

    /// <summary>The component ends before its element leaves the page, so the element alone does not say that nobody wants the editor.</summary>
    [Fact]
    public void The_script_creates_no_editor_for_a_viewer_that_ended_while_Monaco_loaded()
    {
        var engine = Script();
        engine.Execute("var arrive; ensureMonacoLoaded = () => new Promise(resolve => arrive = () => resolve(monaco)); var started = init('viewer', {}); dispose('viewer'); arrive();");

        Assert.False(engine.Evaluate("started").UnwrapIfPromise().AsBoolean());
        Assert.Equal(0, engine.Evaluate("created").AsNumber());
        Assert.Equal(0, engine.Evaluate("starting.size + editors.size").AsNumber());

        // Another viewer is not concerned, and a start that failed leaves nothing behind.
        Assert.True(engine.Evaluate("ensureMonacoLoaded = async () => monaco; init('viewer', {})").UnwrapIfPromise().AsBoolean());
        Assert.ThrowsAny<Exception>(() => engine.Evaluate("ensureMonacoLoaded = async () => { throw new Error('no'); }; init('other', {})").UnwrapIfPromise());
        Assert.Equal(1, engine.Evaluate("starting.size + editors.size").AsNumber());
    }

    [Fact]
    public void The_script_creates_no_document_for_an_editor_that_ended_meanwhile()
    {
        var engine = Script();
        Assert.True(engine.Evaluate("init('viewer', {})").UnwrapIfPromise().AsBoolean());
        engine.Execute("var arrive; ensureMonacoLoaded = () => new Promise(resolve => arrive = () => resolve(monaco)); var shown = setDiff('viewer', 'a', 'b'); dispose('viewer'); arrive();");
        engine.Evaluate("shown").UnwrapIfPromise();

        Assert.Equal(0, engine.Evaluate("models").AsNumber());
    }

    /// <summary>
    /// Monaco ends only a comparison that was given to it, and one that runs while its texts go is an error in the console. That is so with quick steps.
    /// </summary>
    [Fact]
    public void A_comparison_ends_after_the_next_one_is_shown_and_before_its_texts_go()
    {
        var engine = Script();
        engine.Execute("""
            var log = [];
            monaco.editor.createModel = (value) => ({ getValue: () => value, dispose() { log.push(value + ' gone'); } });
            monaco.editor.createDiffEditor = () => ({
                getLineChanges: () => [], onDidUpdateDiff: () => null, getOriginalEditor: () => gmPane, getModifiedEditor: () => gmPane, dispose() { log.push('editor gone'); },
                createViewModel: ({ original, modified }) => ({ name: original.getValue() + modified.getValue(), dispose() { log.push(this.name + ' ended'); } }),
                setModel(comparison) { log.push((comparison?.name ?? 'nothing') + ' shown'); },
            });
            """);
        engine.Evaluate("init('viewer', {})").UnwrapIfPromise();
        string Log(string act)
        {
            engine.Execute("log = [];");
            engine.Evaluate(act).UnwrapIfPromise();
            return engine.Evaluate("log.join(', ')").AsString();
        }

        Assert.Equal("ab shown", Log("setDiff('viewer', 'a', 'b')"));
        Assert.Equal("cd shown, ab ended, a gone, b gone", Log("setDiff('viewer', 'c', 'd')"));
        Assert.Equal("nothing shown, cd ended, c gone, d gone", Log("clear('viewer')"));
        Assert.Equal("ef shown", Log("setDiff('viewer', 'e', 'f')"));
        Assert.Equal("nothing shown, ef ended, e gone, f gone, editor gone", Log("dispose('viewer')"));
    }

    /// <summary>
    /// Monaco looks for other places of the word at the cursor 50 ms after it moved, and ends that with an uncaught "Canceled" when another text comes before.
    /// The moves of the script do not start it, and the click of a person still does.
    /// </summary>
    [Fact]
    public void A_move_of_the_cursor_by_the_script_does_not_make_the_editor_look_for_its_word()
    {
        var engine = Script();
        engine.Execute("""
            var updated, looked = [], highlight = 'singleFile', shown;
            monaco.editor.createModel = (value) => ({ getValue: () => value, dispose() {} });
            Object.assign(gmPane, {
                getVisibleRanges: () => [], getScrollTop: () => 0, getTopForLineNumber: () => 0, getScrollLeft: () => 0, setScrollLeft() {}, setScrollTop() {}, revealLineInCenter() {},
                getPosition: () => ({ lineNumber: 1, column: 1 }), getModel: () => shown.modified,
                updateOptions(options) { highlight = options.occurrencesHighlight ?? highlight; }, setPosition() { looked.push(highlight); },
            });
            monaco.editor.createDiffEditor = () => ({
                getLineChanges: () => [{ modifiedStartLineNumber: 1 }, { modifiedStartLineNumber: 2 }], onDidUpdateDiff(handler) { updated = handler; return null; }, dispose() {},
                createViewModel: comparison, setModel(m) { shown = m; }, getOriginalEditor: () => gmPane, getModifiedEditor: () => gmPane,
            });
            """);
        engine.Evaluate("init('viewer', {})").UnwrapIfPromise();
        engine.Evaluate("setDiff('viewer', '', 'a')").UnwrapIfPromise();
        engine.Execute("updated(); goToNextChange('viewer');");
        engine.Evaluate("setDiff('viewer', '', 'b', null, false, true)").UnwrapIfPromise();
        engine.Execute("updated();");

        Assert.Equal("off,off,off,off|singleFile", engine.Evaluate("looked + '|' + highlight").AsString());
    }

    /// <summary>An editor with the text "old", on panes that only know their texts and what is selected.</summary>
    private static Engine Editor()
    {
        var engine = Script();
        engine.Execute("""
            var shown = [];
            monaco.editor.createModel = (value) => ({ getValue: () => value, dispose() {} });
            monaco.editor.createDiffEditor = () => ({
                getLineChanges: () => [], onDidUpdateDiff: () => null, dispose() {}, getOriginalEditor: () => gmPane, getModifiedEditor: () => gmPane,
                createViewModel: comparison, setModel(m) { if (m) { shown.push(m.modified.getValue()); gmPane.getModel = () => m.modified; } },
            });
            Object.assign(gmPane, { getVisibleRanges: () => [], getScrollTop: () => 0, getTopForLineNumber: () => 0, getScrollLeft: () => 0, getPosition: () => null, setScrollLeft() {}, setScrollTop() {} });
            """);
        engine.Evaluate("init('viewer', {}, page)").UnwrapIfPromise();
        engine.Evaluate("setDiff('viewer', '', 'old', null, false, false)").UnwrapIfPromise();
        return engine;
    }

    private static bool Update(Engine engine, string text) => engine.Evaluate($"updateDiff('viewer', '', '{text}', null)").UnwrapIfPromise().AsBoolean();

    [Fact]
    public void A_newer_text_waits_while_text_is_selected_and_the_page_is_asked_for_the_newest_then()
    {
        var engine = Editor();
        engine.Execute("select('', 'word');");
        Assert.False(Update(engine, "newer"));
        Assert.False(Update(engine, "newest"));
        engine.Execute("select('other word');");
        Assert.Equal("old|", engine.Evaluate("shown + '|' + page.calls").AsString());

        engine.Execute("select('');");
        Assert.Equal("old|ResumeUpdateAsync", engine.Evaluate("shown + '|' + page.calls").AsString());
        Assert.True(Update(engine, "newest"));
        engine.Execute("select('word'); select('');");
        Assert.Equal("old,newest|ResumeUpdateAsync|0", engine.Evaluate("shown + '|' + page.calls + '|' + listening.length").AsString());
    }

    /// <summary>Nobody waits any more for the newer text of a file that is not on screen.</summary>
    [Theory]
    [InlineData("setDiff('viewer', '', 'other', null, false, false)")]
    [InlineData("setDiff('viewer', '', 'the file at another commit', null, false, true)")]
    [InlineData("clear('viewer')")]
    [InlineData("dispose('viewer')")]
    public void What_takes_the_place_of_a_selected_text_ends_the_wait(string instead)
    {
        var engine = Editor();
        engine.Execute("select('word');");
        Assert.False(Update(engine, "newer"));

        engine.Evaluate(instead).UnwrapIfPromise();
        engine.Execute("select('');");

        Assert.Equal("|0", engine.Evaluate("page.calls + '|' + listening.length").AsString());
    }

    [Fact]
    public void A_text_that_is_there_already_is_not_set_again_and_an_empty_editor_takes_no_newer_one()
    {
        var engine = Editor();
        engine.Execute("select('word');");
        Assert.True(Update(engine, "old"));
        Assert.Equal("old|0", engine.Evaluate("shown + '|' + listening.length").AsString());

        engine.Execute("clear('viewer'); select('');");
        Assert.False(Update(engine, "newer"));
        Assert.Equal("old", engine.Evaluate("shown + ''").AsString());
    }

    [Theory]
    [InlineData("a b c d", "a b c d", 3, 3)]
    [InlineData("a b c d", "x y a b c d", 3, 5)] // lines before it
    [InlineData("a b c d", "a b c d e", 3, 3)]
    [InlineData("a b c d", "a d", 4, 2)]
    [InlineData("a b c d", "a X c d", 2, 2)]
    [InlineData("a b c d", "a d", 3, 1)] // it is gone
    [InlineData("a a", "a a a", 2, 2)]
    [InlineData("a b", "", 2, 1)]
    public void A_line_is_found_again_in_the_newer_text(string before, string after, int line, int expected)
    {
        var engine = Script();
        Assert.Equal(expected, engine.Invoke("lineAfter", before.Replace(' ', '\n'), after.Replace(" ", "\r\n"), line).AsNumber());
    }

    /// <summary>A newer text of the open file: the same line stays at the same height, and no change is gone to.</summary>
    [Fact]
    public void The_script_keeps_the_place_only_when_it_is_asked_to()
    {
        var engine = Script();
        engine.Execute("""
            var updated, scrolls = [], revealed = [], position = { lineNumber: 3, column: 2 }, shown;
            const text = (value) => ({ getValue: () => value, dispose() {} });
            monaco.editor.createModel = text;
            // Lines are ten high, and the first one in view is cut by four.
            const pane = {
                getVisibleRanges: () => [{ startLineNumber: 3 }], getScrollTop: () => 24, getTopForLineNumber: (n) => (n - 1) * 10, getScrollLeft: () => 7,
                getPosition: () => position, setPosition(p) { position = p; }, updateOptions() {}, setScrollLeft() {}, setScrollTop: (y) => scrolls.push(y),
                getModel: () => shown.modified, revealLineInCenter: (n) => revealed.push(n), getLayoutInfo: () => ({ width: 1 }), onDidLayoutChange: () => null,
            };
            monaco.editor.createDiffEditor = () => ({
                getLineChanges: () => [{ modifiedStartLineNumber: 1 }, { modifiedStartLineNumber: 9 }], onDidUpdateDiff(handler) { updated = handler; return null; },
                createViewModel: comparison, setModel(m) { shown = m; }, getModifiedEditor: () => pane, getOriginalEditor: () => pane, dispose() {},
            });
            """);
        engine.Evaluate("init('viewer', {})").UnwrapIfPromise();
        engine.Evaluate("setDiff('viewer', '', 'a\\nb\\nc\\nd', null, false, true)").UnwrapIfPromise(); // nothing was there
        engine.Execute("updated();");
        Assert.Equal("[1]", engine.Evaluate("JSON.stringify(revealed)").AsString());
        engine.Execute("position = { lineNumber: 3, column: 2 };");

        engine.Evaluate("setDiff('viewer', '', 'x\\ny\\na\\nb\\nc\\nd', null, false, true)").UnwrapIfPromise();
        Assert.Equal("[44]", engine.Evaluate("JSON.stringify(scrolls)").AsString());
        engine.Execute("updated();");

        // Once more when the lines have their final places, and not after that.
        engine.Execute("updated();");
        Assert.Equal("[44,44]", engine.Evaluate("JSON.stringify(scrolls)").AsString());
        Assert.Equal("[1]", engine.Evaluate("JSON.stringify(revealed)").AsString());
        Assert.Equal("{\"lineNumber\":5,\"column\":2}", engine.Evaluate("JSON.stringify(position)").AsString());
        // Another file goes to its first change as ever.
        engine.Evaluate("setDiff('viewer', '', 'other', null, false, false)").UnwrapIfPromise();
        engine.Execute("updated();");
        Assert.Equal("[1,1]", engine.Evaluate("JSON.stringify(revealed)").AsString());
        Assert.Equal(2, engine.Evaluate("scrolls.length").AsNumber());
    }

    /// <summary>Monaco keeps the sides together when one scrolls. The gaps of the comparison can come when the read side is at its place already, and then nothing scrolls.</summary>
    [Fact]
    public void Both_sides_are_at_the_place_after_a_newer_text()
    {
        var engine = Script();
        engine.Execute("""
            var updated, shown, zones = false;
            monaco.editor.createModel = (value) => ({ getValue: () => value, dispose() {} });
            const pane = (side) => ({
                top: 0, getVisibleRanges: () => [{ startLineNumber: 3 }], getScrollTop() { return this.top; }, getTopForLineNumber: (n) => (n - 1) * 10, getScrollLeft: () => 0,
                getPosition: () => null, setScrollLeft() {}, getLayoutInfo: () => ({ width: 1 }), onDidLayoutChange: () => null, getModel: () => shown[side], revealLineInCenter() {}, setPosition() {}, updateOptions() {},
                setScrollTop(y) {
                    const top = side === 'original' && !zones ? 0 : y;
                    if (top !== this.top) { this.top = top; (side === 'original' ? modified : original).setScrollTop(top); }
                },
            });
            const original = pane('original'), modified = pane('modified');
            monaco.editor.createDiffEditor = () => ({
                getLineChanges: () => [], onDidUpdateDiff(handler) { updated = handler; return null; }, createViewModel: comparison, setModel(m) { shown = m; original.top = 0; },
                getModifiedEditor: () => modified, getOriginalEditor: () => original, dispose() {},
            });
            """);
        engine.Evaluate("init('viewer', {})").UnwrapIfPromise();
        engine.Evaluate("setDiff('viewer', '', 'a\\nb\\nc\\nd', null, false, false)").UnwrapIfPromise();
        engine.Execute("zones = true; updated(); modified.setScrollTop(24);");
        Assert.Equal("24 24", engine.Evaluate("original.top + ' ' + modified.top").AsString());

        engine.Execute("zones = false;");
        engine.Evaluate("setDiff('viewer', '', 'a\\nb\\nc\\nd\\ne', null, false, true)").UnwrapIfPromise();
        engine.Execute("zones = true; updated();");

        Assert.Equal("24 24", engine.Evaluate("original.top + ' ' + modified.top").AsString());

        // An editor that was emptied has no place to go back to.
        engine.Evaluate("setDiff('viewer', '', 'a', null, false, true)").UnwrapIfPromise();
        engine.Execute("clear('viewer'); shown = null; updated();");
    }

    /// <summary>The hover of the editor closes at any key and does not stop it, so the viewer does: one Escape, one thing.</summary>
    [Theory]
    [InlineData("Escape", true, 1)]
    [InlineData("Escape", false, 0)]
    [InlineData("a", true, 0)]
    public void An_open_hover_has_the_Escape_that_closes_it(string key, bool isOpen, int stopped)
    {
        var engine = Script();
        engine.Evaluate("init('viewer', {})").UnwrapIfPromise();
        engine.SetValue("key", key);
        engine.SetValue("isOpen", isOpen);
        engine.Execute("""
            var stopped = 0, key1 = { key: key, stopPropagation() { stopped++; } };
            hovers = [{ getClientRects: () => [] }, { getClientRects: () => isOpen ? [1] : [] }];
            heard['keydown first'](key1); hovers = []; heard.keydown(key1); heard['keydown first'](key1); heard.keydown(key1);
            """);

        Assert.Equal(stopped, engine.Evaluate("stopped").AsNumber());
    }

    /// <summary>Monaco compares two texts in the background. "No change" before that is known would take the person to the next file, past one that was never seen.</summary>
    [Theory]
    [InlineData("goToNextChange", false, "10", "10,90")]
    [InlineData("goToPreviousChange", true, "90", "90,10")]
    public void A_step_while_the_comparison_is_made_stays_in_the_file(string step, bool revealLast, string landing, string steps)
    {
        var engine = Compared();
        // The former file is at the end of its changes.
        engine.Execute($"setDiff('viewer', 'a', 'b', 'x', {(revealLast ? "true" : "false")}, false);");
        engine.Execute("compare([5]);");
        Assert.Equal("5", engine.Evaluate("lines.join()").AsString());

        engine.Execute($"lines = []; setDiff('viewer', 'c', 'd', 'x', {(revealLast ? "true" : "false")}, false);");
        Assert.True(engine.Evaluate($"{step}('viewer', false)").AsBoolean());
        engine.Execute("compare(null);"); // the comparison of the former file is gone
        Assert.True(engine.Evaluate($"{step}('viewer', false)").AsBoolean());
        Assert.Equal("", engine.Evaluate("lines.join()").AsString());

        engine.Execute("compare([10, 90]);");
        Assert.Equal(landing, engine.Evaluate("lines.join()").AsString());
        Assert.True(engine.Evaluate($"{step}('viewer', false)").AsBoolean());
        Assert.Equal(steps, engine.Evaluate("lines.join()").AsString());
        Assert.False(engine.Evaluate($"{step}('viewer', false)").AsBoolean());
    }

    /// <summary>A press in the other direction is used up: the person is at the change by which the file was entered, and the next press counts.</summary>
    [Theory]
    [InlineData("goToPreviousChange", false, "10", "goToNextChange", "10,90")]
    [InlineData("goToNextChange", true, "90", "goToPreviousChange", "90,10")]
    public void A_step_back_while_the_comparison_is_made_stays_in_the_file(string step, bool revealLast, string landing, string onward, string steps)
    {
        var engine = Compared();
        engine.Execute($"setDiff('viewer', 'a', 'b', 'x', {(revealLast ? "true" : "false")}, false);");
        Assert.True(engine.Evaluate($"{step}('viewer', false)").AsBoolean());

        engine.Execute("compare([10, 90]);");
        Assert.Equal(landing, engine.Evaluate("lines.join()").AsString());

        Assert.False(engine.Evaluate($"{step}('viewer', false)").AsBoolean());
        Assert.True(engine.Evaluate($"{onward}('viewer', false)").AsBoolean());
        Assert.Equal(steps, engine.Evaluate("lines.join()").AsString());
    }

    /// <summary>A file without a change, or no file, holds nobody.</summary>
    [Fact]
    public void Without_changes_the_step_goes_on_to_the_next_file()
    {
        var engine = Compared();
        engine.Execute("setDiff('viewer', 'a', 'a', 'x', false, false);");
        engine.Execute("compare([]);");
        Assert.False(engine.Evaluate("goToNextChange('viewer', false)").AsBoolean());

        engine.Execute("setDiff('viewer', 'c', 'd', 'x', false, false);");
        engine.Execute("clear('viewer'); compare(null);");
        Assert.False(engine.Evaluate("goToNextChange('viewer', false)").AsBoolean());
        Assert.Equal("", engine.Evaluate("lines.join()").AsString());
    }

    /// <summary>A newer text of the open file goes to no change by itself, so the step is made when the changes are known.</summary>
    [Fact]
    public void A_step_while_a_newer_text_of_the_file_is_compared_is_made_after_that()
    {
        var engine = Compared();
        engine.Execute("setDiff('viewer', 'a', 'b', 'x', false, false);");
        engine.Execute("compare([10, 90]); lines = []; readPlace = () => () => 10; setDiff('viewer', 'a', 'c', 'x', false, true);");
        Assert.True(engine.Evaluate("goToNextChange('viewer', false)").AsBoolean());
        Assert.Equal("", engine.Evaluate("lines.join()").AsString());

        engine.Execute("compare([10, 95]);");

        Assert.Equal("95", engine.Evaluate("lines.join()").AsString());
    }

    /// <summary>A viewer whose comparison comes when the test says so, with the first lines of its changes. `lines` are those that were gone to.</summary>
    private static Engine Compared()
    {
        var engine = Script();
        engine.Execute("""
            var changes = null, told, lines = [];
            function compare(found) { changes = found && found.map(line => ({ modifiedStartLineNumber: line })); told(); }
            monaco.editor.createDiffEditor = () => ({
                getLineChanges: () => changes, onDidUpdateDiff: (tell) => { told = tell; return null; }, createViewModel: comparison, setModel() {}, dispose() {},
                getModifiedEditor: () => ({ revealLineInCenter(line) { lines.push(line); }, setPosition() {}, updateOptions() {} }),
            });
            init('viewer', {});
            """);
        return engine;
    }

    private static Engine Script()
    {
        var script = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "GitDiffViewer.razor.js"));
        var engine = new Engine();
        engine.Execute("""
            var created = 0, models = 0, window = {}, heard = {}, hovers = [], element = {
                isConnected: true, addEventListener(type, handler, isCapture) { heard[type + (isCapture === true ? ' first' : '')] = handler; }, querySelectorAll: () => hovers,
            };
            var document = { getElementById: () => element };
            class ResizeObserver { observe() {} disconnect() {} }
            // The panes of the editor, with what is selected in both of them.
            var selected = [], listening = [], page = { calls: [], invokeMethodAsync(name) { this.calls.push(name); return Promise.resolve(); } };
            var gmPane = {
                getSelections: () => selected.length > 0 ? selected.map((text) => ({ isEmpty: () => text === '' })) : null, getLayoutInfo: () => ({ width: 1 }), onDidLayoutChange: () => null,
                onDidChangeCursorSelection(handler) { listening.push(handler); return { dispose() { listening = listening.filter((h) => h !== handler); } }; },
            };
            function select(...texts) { selected = texts; for (const handler of [...listening]) if (listening.includes(handler)) handler(); }
            var comparison = (texts) => ({ ...texts, dispose() {} });
            var monaco = { editor: {
                setTheme() {},
                createModel() { models++; return { dispose() {} }; },
                createDiffEditor() { created++; return { getLineChanges: () => [], onDidUpdateDiff: () => null, createViewModel: comparison, setModel() {}, dispose() {}, getOriginalEditor: () => gmPane, getModifiedEditor: () => gmPane }; },
            } };
            """);
        engine.Execute(script.Replace("\nexport ", "\n", StringComparison.Ordinal));
        engine.Execute("ensureMonacoLoaded = async () => monaco;");
        return engine;
    }

    private static GitDiffDocument Diff(string text) => new()
    {
        Path = "a.cs", Comparison = GitDiffComparison.Unstaged, State = GitDiffContentState.Normal, OriginalContent = "", ModifiedContent = text,
    };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TaskCompletionSource _arrival = new();
        private readonly ServiceProvider _services;
        private readonly Activator _activator = new();
        private readonly Task _rendering;
        private bool _isEnded;

        public MapBrowser Js { get; } = new();
        public ComponentTestRenderer Renderer { get; }

        /// <param name="held">The step of the start that waits until <see cref="ArriveAsync"/>.</param>
        public Rig(string held, bool isCreated = true)
        {
            Js.Answer("init", _ => isCreated);
            Js.Wait = name => name == held ? _arrival.Task : Task.CompletedTask;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IJSRuntime>(Js);
            services.AddSingleton<IComponentActivator>(_activator);
            services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge { IsWorkerConnected = true }));
            _services = services.BuildServiceProvider();
            Renderer = new ComponentTestRenderer(_services);
            _rendering = Renderer.RenderAsync<GitDiffViewer>();
        }

        /// <summary>What was asked of the editor, without its start and end.</summary>
        public List<string> Asked => Js.Calls.Select(c => c.Name).Where(n => n is not ("import" or "init" or "dispose")).ToList();

        public List<string?> Shown => Js.Calls.Where(c => c.Name == "setDiff").Select(c => (string?)c.Args[2]).ToList();

        public Task DoAsync(Func<GitDiffViewer, Task> act) => Renderer.Dispatcher.InvokeAsync(() => act(_activator.Viewer));

        public Task<bool> StepAsync() => Renderer.Dispatcher.InvokeAsync(() => _activator.Viewer.GoToNextChangeAsync());

        /// <summary>The held step ends, and the viewer did what follows from it.</summary>
        public async Task ArriveAsync()
        {
            _arrival.TrySetResult();
            await _rendering;
            if (!_isEnded)
                await Renderer.HtmlWhenAsync(html => !html.Contains(Loading));
        }

        public Task EndAsync()
        {
            _isEnded = true;
            return DoAsync(v => v.DisposeAsync().AsTask());
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await _services.DisposeAsync();
        }

        private sealed class Activator : IComponentActivator
        {
            public GitDiffViewer Viewer { get; private set; } = null!;

            public IComponent CreateInstance(Type componentType)
            {
                var component = (IComponent)System.Activator.CreateInstance(componentType)!;
                if (component is GitDiffViewer viewer)
                    Viewer = viewer;
                return component;
            }
        }
    }
}
