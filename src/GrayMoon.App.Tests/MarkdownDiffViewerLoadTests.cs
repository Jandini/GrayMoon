using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchActivity;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// The document viewer has the same three states as the diff viewer (<see cref="GitDiffViewerLoadTests"/>): its script can take
/// any time to load, the last document wins, and what cannot be shown is said in its place.
/// </summary>
public sealed class MarkdownDiffViewerLoadTests
{
    private const string Failure = "The document viewer could not be loaded.";
    private const string Missing = "The document could not be shown.";
    private const string Loading = "Loading the document viewer";

    [Theory]
    [InlineData("import")]
    [InlineData("init")]
    public async Task A_document_asked_for_while_the_script_loads_is_shown_when_it_is_there(string held)
    {
        await using var rig = new Rig(held);

        // Nobody waits, and nobody gives up after a time.
        await rig.DoAsync(v => v.SetHtmlAsync("<p>old</p>", "old-heading"));
        await rig.DoAsync(v => v.SetHtmlAsync("<p>new</p>", "heading", "docs/a.md", restorePosition: true));
        Assert.Contains(Loading, await rig.Renderer.HtmlAsync());
        Assert.Empty(rig.Asked);
        await rig.ArriveAsync();

        Assert.Equal(["setHtml"], rig.Asked);
        Assert.Equal(["<p>new</p>", "heading", "docs/a.md", true], rig.Js.Calls.Single(c => c.Name == "setHtml").Args[1..]);
        var html = await rig.Renderer.HtmlAsync();
        Assert.DoesNotContain(Loading, html);
        Assert.DoesNotContain(Failure, html);
    }

    [Theory]
    [InlineData("import")]
    [InlineData("init")]
    public async Task A_script_that_cannot_be_loaded_is_said_in_the_place_of_the_document(string failing)
    {
        await using var rig = new Rig(failing);
        rig.Js.Failures[failing] = new JSException("Failed to fetch dynamically imported module");

        await rig.DoAsync(v => v.SetHtmlAsync("<p>a</p>"));
        await rig.ArriveAsync();
        await rig.DoAsync(v => v.SetHtmlAsync("<p>b</p>"));

        var html = await rig.Renderer.HtmlAsync();
        Assert.Contains(Failure, html);
        Assert.DoesNotContain(Loading, html);
        Assert.Empty(rig.Asked);
        Assert.False(await rig.AskAsync(v => v.UpdateHtmlAsync("<p>c</p>", "docs/a.md")));
        Assert.False(await rig.AskAsync(v => v.GoToNextChangeAsync()));
    }

    [Fact]
    public async Task An_element_that_is_not_in_the_page_is_a_failure_too()
    {
        await using var rig = new Rig("init", isCreated: false);
        await rig.ArriveAsync();
        Assert.Contains(Failure, await rig.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_waiting_document_that_fails_is_said_and_the_next_one_is_shown()
    {
        await using var rig = new Rig("init");
        rig.Js.Failures["setHtml"] = new JSException("no");
        await rig.DoAsync(v => v.SetHtmlAsync("<p>a</p>"));
        await rig.ArriveAsync();
        Assert.Contains(Missing, await rig.Renderer.HtmlAsync());

        rig.Js.Failures.Clear();
        await rig.DoAsync(v => v.SetHtmlAsync("<p>b</p>"));

        Assert.DoesNotContain(Missing, await rig.Renderer.HtmlAsync());
    }

    /// <summary>The page keeps the version on screen, so it has to hear when it can offer the new one again.</summary>
    [Fact]
    public async Task A_new_version_that_comes_while_the_script_loads_is_wanted_afterwards()
    {
        var wanted = 0;
        await using var rig = new Rig("init", onUpdateWanted: () => wanted++);
        await rig.DoAsync(v => v.SetHtmlAsync("<p>1</p>", positionKey: "docs/a.md"));

        Assert.False(await rig.AskAsync(v => v.UpdateHtmlAsync("<p>2</p>", "docs/a.md")));
        Assert.Equal(0, wanted);
        await rig.ArriveAsync();

        await rig.Renderer.Dispatcher.InvokeAsync(() => Assert.Equal(1, wanted));
        Assert.Equal(["setHtml"], rig.Asked);
    }

    [Fact]
    public async Task Every_zoom_step_and_the_last_heading_follow_the_document()
    {
        await using var rig = new Rig("init");
        await rig.DoAsync(v => v.SetHtmlAsync("<p>a</p>"));
        await rig.DoAsync(v => v.ScrollToHeadingAsync("of-the-old-document"));
        await rig.DoAsync(v => v.ZoomAsync("in"));
        await rig.DoAsync(v => v.ZoomAsync("in"));
        await rig.DoAsync(v => v.SetHtmlAsync("<p>b</p>"));
        await rig.DoAsync(v => v.ScrollToHeadingAsync("one"));
        await rig.DoAsync(v => v.ScrollToHeadingAsync("two"));
        Assert.True(await rig.AskAsync(v => v.GoToNextChangeAsync()));
        await rig.ArriveAsync();

        Assert.Equal(["zoomPreview", "zoomPreview", "setHtml", "scrollToHeading"], rig.Asked);
        Assert.Equal("two", rig.Js.Calls.Single(c => c.Name == "scrollToHeading").Args[1]);
    }

    [Theory]
    [InlineData("import")]
    [InlineData("init")]
    public async Task A_viewer_that_ended_while_the_script_loaded_shows_and_says_nothing(string held)
    {
        await using var rig = new Rig(held);
        await rig.DoAsync(v => v.SetHtmlAsync("<p>a</p>"));

        await rig.EndAsync();
        await rig.ArriveAsync();
        await rig.DoAsync(v => v.SetHtmlAsync("<p>b</p>"));

        Assert.Empty(rig.Asked);
        Assert.Equal(held == "import" ? 0 : 1, rig.Js.Count("init"));
        Assert.DoesNotContain(Failure, await rig.Renderer.HtmlAsync());
    }

    /// <summary>A document is there when its code is coloured and all its diagrams are drawn; that takes as long as it takes (BA-32).</summary>
    [Fact]
    public async Task No_call_that_draws_has_a_time_limit()
    {
        await using var rig = new Rig("init");
        await rig.ArriveAsync();

        await rig.DoAsync(v => v.SetHtmlAsync("<p>a</p>", positionKey: "docs/a.md"));
        await rig.AskAsync(v => v.UpdateHtmlAsync("<p>b</p>", "docs/a.md"));
        await rig.DoAsync(v => v.ScrollToHeadingAsync("one"));
        await rig.DoAsync(v => v.ZoomAsync("in"));
        await rig.AskAsync(v => v.GoToNextChangeAsync());

        Assert.Empty(rig.Js.Limited);
    }

    [Theory]
    [InlineData(typeof(JSException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(JSDisconnectedException))]
    public async Task A_script_that_cannot_end_its_viewer_does_not_break_the_page(Type failure)
    {
        await using var rig = new Rig("init");
        await rig.ArriveAsync();
        rig.Js.Failures["dispose"] = failure == typeof(TaskCanceledException) ? new TaskCanceledException() : (Exception)Activator.CreateInstance(failure, "gone")!;

        await rig.EndAsync();

        Assert.Equal(1, rig.Js.Ended);
    }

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
        public Rig(string held, bool isCreated = true, Action? onUpdateWanted = null)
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
            _rendering = Renderer.RenderAsync<MarkdownDiffViewer>(new() { ["OnUpdateWanted"] = new EventCallback(null, onUpdateWanted ?? (() => { })) });
        }

        /// <summary>What was asked of the script, without its start and end.</summary>
        public List<string> Asked => Js.Calls.Select(c => c.Name).Where(n => n is not ("import" or "init" or "dispose")).ToList();

        public Task DoAsync(Func<MarkdownDiffViewer, Task> act) => Renderer.Dispatcher.InvokeAsync(() => act(_activator.Viewer));

        public Task<bool> AskAsync(Func<MarkdownDiffViewer, Task<bool>> ask) => Renderer.Dispatcher.InvokeAsync(() => ask(_activator.Viewer));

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
            public MarkdownDiffViewer Viewer { get; private set; } = null!;

            public IComponent CreateInstance(Type componentType)
            {
                var component = (IComponent)System.Activator.CreateInstance(componentType)!;
                if (component is MarkdownDiffViewer viewer)
                    Viewer = viewer;
                return component;
            }
        }
    }
}
