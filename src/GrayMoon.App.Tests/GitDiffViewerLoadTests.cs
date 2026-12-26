using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchActivity;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Common.Git;
using Jint;
using Jint.Native;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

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

    [Fact]
    public async Task The_changes_page_reads_a_file_while_Monaco_loads()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        await page.ScanAsync(files: ChangesPageFixture.Changed("src/a.cs"));
        var held = new TaskCompletionSource();
        page.Browser.Wait = name => name == "init" ? held.Task : Task.CompletedTask;
        await page.OpenAsync();
        await page.WhenAsync(ChangesPageFixture.ShowsWorking);
        var row = page.Tree.Rows.Single(r => r.FilePath == "src/a.cs");

        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(row, false, false)));
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 1, "the read");
        Assert.Contains(Loading, await page.Renderer.HtmlAsync());
        held.SetResult();

        await page.UntilAsync(() => page.Browser.Count("setDiff") == 1, "the diff");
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
            var created = 0, window = {}, element = { isConnected: true };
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

    private static Engine Script()
    {
        var script = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "GitDiffViewer.razor.js"));
        var engine = new Engine();
        engine.Execute("""
            var created = 0, models = 0, window = {}, element = { isConnected: true };
            var document = { getElementById: () => element };
            class ResizeObserver { observe() {} disconnect() {} }
            var monaco = { editor: {
                setTheme() {},
                createModel() { models++; return { dispose() {} }; },
                createDiffEditor() { created++; return { getLineChanges: () => [], onDidUpdateDiff: () => null, setModel() {}, dispose() {} }; },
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
