using System.Text.RegularExpressions;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Layout;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.Changes;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Ui;

/// <summary>
/// The log strip: a job that says its page shows it in place is in <see cref="JobLogStrip"/> there, and not in the overlay.
/// </summary>
public sealed class JobLogStripTests
{
    private const string Changes = "/workspaces/4/changes?context=11";
    private const string OtherContext = "/workspaces/4/changes?context=12";
    private const string Repositories = "/workspaces/4";
    private const string Label = "Committing in 2 repositories...";
    private static readonly WorkspaceFeatureContextId Context = new(11);

    // --- Who shows the job ---

    [Fact]
    public async Task The_overlay_leaves_a_job_shown_in_place_out_and_the_strip_shows_it()
    {
        await using var overlay = new Tab();
        await overlay.RenderAsync<BackgroundJobOverlay>();
        var work = overlay.StartCommit();

        Assert.DoesNotContain("loading-overlay", await overlay.HtmlAsync(), StringComparison.Ordinal);

        await using var strip = new Tab(overlay);
        await strip.RenderStripAsync();
        strip.Clock.Advance(JobLogStrip.ShowAfter);
        Assert.Contains(Label, await strip.HtmlAsync(), StringComparison.Ordinal);
        await work.EndAsync();
    }

    [Fact]
    public async Task A_job_that_does_not_say_it_is_covered_by_the_overlay_as_before_and_is_not_in_the_strip()
    {
        await using var overlay = new Tab();
        await overlay.RenderAsync<BackgroundJobOverlay>();
        var work = overlay.StartCommit(isShownInPlace: false);
        Assert.Matches("class=\"loading-overlay show [^\"]*\"", await overlay.HtmlAsync());

        await using var strip = new Tab(overlay);
        await strip.RenderStripAsync();
        strip.Clock.Advance(JobLogStrip.ShowAfter);
        Assert.DoesNotContain("job-log-strip", await strip.HtmlAsync(), StringComparison.Ordinal);
        await work.EndAsync();
    }

    /// <summary>The lookup of the other pages did not change: each shows its own jobs, whatever Changes shows itself.</summary>
    [Fact]
    public async Task On_another_page_the_overlay_shows_the_job_of_that_page_as_before()
    {
        await using var tab = new Tab();
        var commit = tab.StartCommit();
        await tab.RenderAsync<BackgroundJobOverlay>();
        var fetch = new Work();
        tab.Jobs.StartWorkspaceJob(Repositories + "?context=12", "Fetching...", OperationDescriptors.RepositoriesFetch,
            OperationScope.Context(4, new WorkspaceFeatureContextId(12)), fetch.RunAsync);

        tab.GoTo(Repositories + "?context=12");

        Assert.Contains("Fetching...", await tab.HtmlAsync(), StringComparison.Ordinal);
        await commit.EndAsync();
        await fetch.EndAsync();
    }

    [Fact]
    public async Task A_second_tab_on_the_page_shows_the_job_in_its_strip_too()
    {
        await using var first = new Tab();
        var work = first.StartCommit();
        await using var second = new Tab(first, sameTab: false);

        Assert.True(second.Jobs.GetJob(Changes)!.IsShownInPlace);
        Assert.NotNull(second.Jobs.FindJobShownInPlace(new Uri("http://127.0.0.1" + Changes)));
        await work.EndAsync();
    }

    /// <summary>
    /// The start and its work both ask for the handle, on two threads. With two handles of one run the strip takes the second for a new job, and
    /// what the person closes is not what the page finds.
    /// </summary>
    [Fact]
    public async Task One_run_has_one_handle_in_a_tab_however_many_threads_ask_at_once()
    {
        await using var first = new Tab();
        var work = first.StartCommit();
        for (var round = 0; round < 200; round++)
        {
            using var tab = new BackgroundJobService(first.Coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
            using var together = new Barrier(4);
            var handles = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
            {
                together.SignalAndWait();
                return tab.GetJob(Changes);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
            Assert.Single(handles.Distinct());
        }

        await work.EndAsync();
    }

    [Fact]
    public async Task A_person_who_comes_back_to_the_page_sees_the_work_that_still_runs()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();

        tab.GoTo(OtherContext);
        Assert.DoesNotContain("job-log-strip", await tab.HtmlAsync(), StringComparison.Ordinal);

        tab.GoTo(Changes);
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.ShowAfter);
        Assert.Contains(Label, await tab.HtmlAsync(), StringComparison.Ordinal);
        await work.EndAsync();
    }

    // --- When it shows ---

    [Fact]
    public async Task Very_short_work_shows_nothing()
    {
        await using var tab = new Tab();
        var drawn = new List<string>();
        await tab.RenderStripAsync();
        tab.Renderer.OnDrawn = drawn.Add;

        var work = tab.StartCommit();
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.ShowAfter - TimeSpan.FromMilliseconds(1));
        await work.EndAsync();
        await tab.HtmlAsync();
        tab.Clock.Advance(TimeSpan.FromSeconds(5));
        await tab.HtmlAsync();

        Assert.NotEmpty(drawn);
        Assert.DoesNotContain(drawn, html => html.Contains("job-log-strip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Finished_work_fades_and_is_gone()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();
        Assert.DoesNotContain("job-log-strip--leaving", await tab.HtmlAsync(), StringComparison.Ordinal);

        await work.EndAsync();

        var fading = await tab.HtmlAsync();
        Assert.Contains("job-log-strip--leaving", fading, StringComparison.Ordinal);
        Assert.Contains(Label, fading, StringComparison.Ordinal);
        Assert.DoesNotContain("<button", fading, StringComparison.Ordinal);
        tab.Clock.Advance(JobLogStrip.FadeTime);
        Assert.DoesNotContain("job-log-strip", await tab.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>The AI writes the message, then the commit starts under the same key: one piece of work for the person.</summary>
    [Fact]
    public async Task The_next_job_takes_over_a_strip_that_is_still_there_at_once()
    {
        await using var tab = new Tab();
        await tab.RenderStripAsync();
        var writing = new Work();
        var written = tab.WriteMessageAsync(writing, error: null);
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.ShowAfter);
        Assert.Contains("Writing the commit message", await tab.HtmlAsync(), StringComparison.Ordinal);
        await writing.EndAsync();
        await written;
        Assert.Contains("job-log-strip--leaving", await tab.HtmlAsync(), StringComparison.Ordinal);

        var commit = tab.StartCommit();

        var html = await tab.HtmlAsync();
        Assert.Contains(Label, html, StringComparison.Ordinal);
        Assert.DoesNotContain("job-log-strip--leaving", html, StringComparison.Ordinal);
        await commit.EndAsync();
    }

    // --- Failures ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failure_stays_until_the_person_closes_it(bool isShort)
    {
        await using var tab = new Tab();
        await tab.RenderStripAsync();
        var work = tab.StartCommit();
        tab.Jobs.GetJob(Changes)!.Terminal.Append("commit", WorkerCommandStreamKind.Stderr, "the hook refused it");
        await tab.HtmlAsync();
        if (!isShort)
            tab.Clock.Advance(JobLogStrip.ShowAfter);
        await work.FailAsync(new InvalidOperationException("internal detail"));
        await tab.HtmlAsync();
        tab.Clock.Advance(TimeSpan.FromHours(1));

        var html = await tab.HtmlAsync();
        Assert.Contains("Failed: Committing in 2 repositories<", html, StringComparison.Ordinal);
        Assert.Contains("the hook refused it", html, StringComparison.Ordinal);
        Assert.DoesNotContain("internal detail", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Abort<", html, StringComparison.Ordinal);
        // The lines can be read with the wheel and a screen reader now.
        Assert.Contains("class=\"loading-overlay-terminal loading-overlay-terminal--readable\" aria-hidden=\"false\"", html, StringComparison.Ordinal);

        await tab.Renderer.ClickAsync("Close");
        var fading = await tab.HtmlAsync();
        Assert.Contains("job-log-strip--leaving", fading, StringComparison.Ordinal);
        Assert.DoesNotContain("<button", fading, StringComparison.Ordinal);
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.FadeTime);
        Assert.DoesNotContain("job-log-strip", await tab.HtmlAsync(), StringComparison.Ordinal);

        // Closed is closed: a strip that is rendered again does not bring it back.
        await using var again = new Tab(tab);
        await again.RenderStripAsync();
        Assert.DoesNotContain("job-log-strip", await again.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>A hook refuses the commit in one repository of two: the job itself ends normally.</summary>
    [Fact]
    public async Task A_part_that_failed_stays_with_its_words()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();
        var job = tab.Jobs.GetJob(Changes)!;
        job.ReportFailure("example-a: the undo failed.");
        job.ReportFailure("example-b: locked.");
        await work.EndAsync();
        await tab.HtmlAsync();
        tab.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(BackgroundJobState.Completed, job.State);
        Assert.Contains("example-a: the undo failed. example-b: locked.", await tab.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_message_the_AI_could_not_write_stays_with_its_reason()
    {
        await using var tab = new Tab();
        await tab.RenderStripAsync();
        var writing = new Work();
        var written = tab.WriteMessageAsync(writing, error: "The command line tool is not signed in.");
        await writing.EndAsync();
        Assert.Equal("The command line tool is not signed in.", (await written).Error);
        await tab.HtmlAsync();
        tab.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Contains("The command line tool is not signed in.", await tab.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Work_without_a_lock_that_throws_is_a_failed_job()
    {
        await using var tab = new Tab();

        await Assert.ThrowsAsync<InvalidOperationException>(() => tab.Jobs.RunWithoutLockAsync(
            Changes, "Writing...", (_, _) => throw new InvalidOperationException("no"), CancellationToken.None, isShownInPlace: true));

        Assert.Equal(BackgroundJobState.Faulted, tab.Jobs.GetJob(Changes)!.State);
    }

    /// <summary>The failure is of the page it was started on; only running work that locks the whole Workspace shows on every context.</summary>
    [Fact]
    public async Task A_failure_of_the_Workspace_is_not_shown_on_a_Feature()
    {
        await using var tab = new Tab(url: OtherContext);
        await tab.RenderStripAsync();
        var work = new Work();
        tab.Jobs.StartWorkspaceJob("/workspaces/4/changes", Label, OperationDescriptors.ChangesCommitAndPush, OperationScope.Structural(4), work.RunAsync, isShownInPlace: true);
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.ShowAfter);
        Assert.Contains(Label, await tab.HtmlAsync(), StringComparison.Ordinal);

        await work.FailAsync(new InvalidOperationException("no"));
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.FadeTime);
        Assert.DoesNotContain("job-log-strip", await tab.HtmlAsync(), StringComparison.Ordinal);

        tab.GoTo("/workspaces/4/changes");
        Assert.Contains("Failed: ", await tab.HtmlAsync(), StringComparison.Ordinal);
    }

    // --- Abort and the line of progress ---

    [Fact]
    public async Task Abort_asks_the_work_to_stop_once_and_the_strip_stays_until_it_has()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();

        await tab.Renderer.ClickAsync("Abort");

        Assert.True(work.Token.IsCancellationRequested);
        var html = await tab.HtmlAsync();
        Assert.Contains(BackgroundJobOverlay.CancellingMessage, html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Abort<", html, StringComparison.Ordinal);
        Assert.DoesNotContain("job-log-strip--leaving", html, StringComparison.Ordinal);

        await work.FailAsync(new OperationCanceledException(work.Token));
        await tab.HtmlAsync();
        tab.Clock.Advance(JobLogStrip.FadeTime);
        Assert.DoesNotContain("job-log-strip", await tab.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_line_of_progress_counts_the_time_of_a_wait_down()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();
        tab.Jobs.GetJob(Changes)!.ReportProgress(new OperationProgress("Waiting...")
        {
            Stage = new OperationStage(OperationStageKind.Level, 2, 3),
            Wait = new OperationWait(OperationWaitReason.Packages, tab.Clock.GetUtcNow(), Needed: 3, Deadline: tab.Clock.GetUtcNow() + TimeSpan.FromSeconds(90)),
        });
        Assert.Contains("Waiting for 3 packages... - 01:30 - Level 2", await tab.HtmlAsync(), StringComparison.Ordinal);

        tab.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("01:29", await tab.HtmlAsync(), StringComparison.Ordinal);
        tab.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("01:28", await tab.HtmlAsync(), StringComparison.Ordinal);
        await work.EndAsync();
    }

    // --- The log ---

    [Fact]
    public async Task The_strip_and_the_overlay_draw_the_same_log()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();
        tab.Jobs.GetJob(Changes)!.Terminal.Append("example", WorkerCommandStreamKind.CommandLine, "$ git commit");
        var inStrip = Log(await tab.HtmlAsync());
        await work.EndAsync();

        await using var covered = new Tab();
        await covered.RenderAsync<BackgroundJobOverlay>();
        var other = covered.StartCommit(isShownInPlace: false);
        covered.Jobs.GetJob(Changes)!.Terminal.Append("example", WorkerCommandStreamKind.CommandLine, "$ git commit");
        var inOverlay = Log(await covered.HtmlAsync());
        await other.EndAsync();

        Assert.Contains("loading-overlay-terminal__line--cmd", inStrip, StringComparison.Ordinal);
        Assert.Contains("[example]", inStrip, StringComparison.Ordinal);
        Assert.Equal(inOverlay, inStrip);

        static string Log(string html) => Regex.Match(html, "<div class=\"loading-overlay-terminal\".*?</div>\\s*</div>", RegexOptions.Singleline).Value;
    }

    /// <summary>The scroll is a convenience: a browser script that fails must not end the circuit, and the lines stay.</summary>
    [Fact]
    public async Task A_log_that_cannot_scroll_still_shows_its_lines()
    {
        await using var tab = new Tab(browser: new FailingScript());
        var work = tab.StartCommit(isShownInPlace: false);
        tab.Jobs.GetJob(Changes)!.Terminal.Append("example", WorkerCommandStreamKind.CommandLine, "$ git commit");

        await tab.RenderAsync<BackgroundJobOverlay>();

        Assert.Contains("$ git commit", await tab.HtmlAsync(), StringComparison.Ordinal);
        await work.EndAsync();
    }

    /// <summary>It covers nothing that is used meanwhile, so there is nothing to switch. The choice of the full overlay is about the overlay. Abort is a word and no framed button.</summary>
    [Fact]
    public async Task The_log_is_always_there_and_abort_is_only_a_word()
    {
        await using var tab = new Tab();
        tab.Services.GetRequiredService<CommandTerminalOverlayPreferenceService>().IsVisible = false;
        var work = await tab.ShowCommitAsync();

        var html = await tab.HtmlAsync();
        Assert.Contains("loading-overlay-terminal\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("live command log", html, StringComparison.Ordinal);
        var button = Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "<button[^>]*>([^<]*)</button>"));
        Assert.Equal("Abort", button.Groups[1].Value);
        Assert.DoesNotContain("btn", button.Value, StringComparison.Ordinal);
        await work.EndAsync();
    }

    // --- The two looks ---

    [Fact]
    public async Task The_strip_has_no_spinner_and_no_rain_and_does_not_say_that_the_page_is_covered()
    {
        await using var tab = new Tab();
        tab.Services.GetRequiredService<MatrixOverlayPreferenceService>().Toggle();
        var work = await tab.ShowCommitAsync();

        var html = await tab.HtmlAsync();
        Assert.DoesNotContain("spinner", html, StringComparison.Ordinal);
        Assert.DoesNotContain("matrix", html, StringComparison.Ordinal);
        // The scripts of the map, the splitter and the dialogs give no key away while one of these is there.
        Assert.DoesNotContain("loading-overlay show", html, StringComparison.Ordinal);
        await work.EndAsync();
    }

    [Theory]
    [InlineData(JobLogStripLook.Map, "job-log-strip--map")]
    [InlineData(JobLogStripLook.Viewer, "job-log-strip--viewer")]
    public async Task The_look_follows_the_page(JobLogStripLook look, string expected)
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync(look);

        Assert.Contains($"class=\"job-log-strip {expected} ", await tab.HtmlAsync(), StringComparison.Ordinal);
        await work.EndAsync();
    }

    /// <summary>The person goes from the map to a file while the work runs: the strip changes its look and is not shown anew.</summary>
    [Fact]
    public async Task The_strip_stays_when_the_page_changes_the_look()
    {
        await using var tab = new Tab();
        var work = await tab.ShowCommitAsync();

        await tab.Renderer.SetParametersAsync(new() { [nameof(JobLogStrip.Look)] = JobLogStripLook.Viewer });

        var html = await tab.HtmlAsync();
        Assert.Contains("job-log-strip--viewer", html, StringComparison.Ordinal);
        Assert.Contains(Label, html, StringComparison.Ordinal);
        await work.EndAsync();
    }

    [Fact]
    public void The_styles_hold_the_rules_of_the_two_looks()
    {
        var css = Regex.Replace(File.ReadAllText(Path.Combine(Conventions.ConventionSource.AppDirectory, "Components", "Shared", "JobLogStrip.razor.css")), "/\\*.*?\\*/", "", RegexOptions.Singleline);
        var reduced = css.IndexOf("@media (prefers-reduced-motion: reduce)", StringComparison.Ordinal);
        var root = FileTreeLookTests.Rule(css[..reduced], ".job-log-strip");
        var map = FileTreeLookTests.Rule(css, ".job-log-strip--map");
        var viewer = FileTreeLookTests.Rule(css, ".job-log-strip--viewer");

        // At the bottom of the map or the viewer, never over the left panel or the page, and as high over both.
        Assert.Contains("position: absolute;", root, StringComparison.Ordinal);
        Assert.Contains("bottom: 0;", root, StringComparison.Ordinal);
        Assert.DoesNotMatch("(^|\\s)top:", root + map + viewer);
        Assert.Contains(" height: 40%;", root, StringComparison.Ordinal);
        Assert.DoesNotContain("height", map + viewer, StringComparison.Ordinal);
        Assert.Contains("pointer-events: none;", map, StringComparison.Ordinal);
        Assert.Contains("pointer-events: auto;", FileTreeLookTests.Rule(css, ".job-log-strip__action"), StringComparison.Ordinal);
        Assert.InRange(double.Parse(Regex.Match(map, "background: rgba\\(0, 0, 0, ([0-9.]+)\\)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 0.05, 0.3);

        // The fade lasts as long as the code waits, and there is none with reduced motion.
        Assert.Contains($"transition: opacity {JobLogStrip.FadeTime.TotalMilliseconds}ms", root, StringComparison.Ordinal);
        Assert.Matches("^[^{]*\\{\\s*\\.job-log-strip \\{\\s*transition: none;", css[reduced..]);

        // Nothing of the file is seen through it.
        Assert.Contains("background: var(--bg-primary);", viewer, StringComparison.Ordinal);

        // The message corner stands above it, and the three buttons of the page are never below it.
        Assert.Contains("anchor-name: --job-log-strip;", root, StringComparison.Ordinal);
        Assert.Matches("@supports \\(bottom: anchor\\(--job-log-strip top\\)\\) \\{\\s*\\.gm-corner \\{[^}]*bottom: max\\([^;]*anchor\\(--job-log-strip top, 0px\\)", FileTreeLookTests.Css("messages.css"));
        var (strip, buttons) = (Regex.Match(root, "z-index: (\\d+)"), Regex.Match(FileTreeLookTests.Rule(FileTreeLookTests.Css("git-changes.css"), ".changes-view-buttons"), "z-index: (\\d+)"));
        Assert.True(int.Parse(buttons.Groups[1].Value) > int.Parse(strip.Groups[1].Value));
    }

    /// <summary>Work of a job that ends when the test says so.</summary>
    private sealed class Work
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private BackgroundJobHandle? _job;

        /// <summary>The work runs on the thread pool: <see cref="Token"/> is known from here on.</summary>
        public Task Started => _started.Task;

        public CancellationToken Token { get; private set; }

        public async Task RunAsync(BackgroundJobHandle job, CancellationToken ct)
        {
            (_job, Token) = (job, ct);
            _started.SetResult();
            await _end.Task;
        }

        public Task EndAsync() => SettleAsync(_end.SetResult);

        public Task FailAsync(Exception ex) => SettleAsync(() => _end.SetException(ex));

        private async Task SettleAsync(Action end)
        {
            await _started.Task;
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _job!.Changed += () =>
            {
                if (_job.State != BackgroundJobState.Running)
                    settled.TrySetResult();
            };
            end();
            await settled.Task;
        }
    }

    /// <summary>One browser tab; <c>sameTab</c> renders a second component in the circuit of another.</summary>
    private sealed class Tab : IAsyncDisposable
    {
        private readonly Navigation _navigation;
        private readonly BackgroundJobService? _ownJobs;

        public Tab(Tab? other = null, bool sameTab = true, string url = Changes, IJSRuntime? browser = null)
        {
            Clock = other?.Clock ?? new ManualClock();
            Coordinator = other?.Coordinator ?? new OperationCoordinator(
                new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance, Clock), Clock, NullLogger<OperationCoordinator>.Instance);
            Jobs = other is not null && sameTab
                ? other.Jobs
                : _ownJobs = new BackgroundJobService(Coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
            _navigation = new Navigation(url);
            Services = new ServiceCollection()
                .AddSingleton<TimeProvider>(Clock)
                .AddSingleton<IBackgroundJobService>(Jobs)
                .AddSingleton<NavigationManager>(_navigation)
                .AddSingleton(browser ?? new Script())
                .AddSingleton<MatrixOverlayPreferenceService>()
                .AddSingleton(new CommandTerminalOverlayPreferenceService { IsVisible = true })
                .AddSingleton<LoadingOverlayUiSettingsService>()
                .AddSingleton<WorkerQueueStateService>()
                .AddSingleton<OverlayCommandTerminalService>()
                .AddLogging()
                .BuildServiceProvider();
            Renderer = new ComponentTestRenderer(Services);
        }

        public OperationCoordinator Coordinator { get; }
        public ManualClock Clock { get; }
        public BackgroundJobService Jobs { get; }
        public ServiceProvider Services { get; }
        public ComponentTestRenderer Renderer { get; }

        public Task RenderAsync<T>() where T : IComponent => Renderer.RenderAsync<T>();

        public Task RenderStripAsync(JobLogStripLook look = JobLogStripLook.Map) =>
            Renderer.RenderAsync<JobLogStrip>(new() { [nameof(JobLogStrip.Look)] = look });

        public Task<string> HtmlAsync() => Renderer.HtmlAsync();

        public void GoTo(string url) => _navigation.NavigateTo(url);

        public Work StartCommit(bool isShownInPlace = true)
        {
            var work = new Work();
            Assert.True(Jobs.StartWorkspaceJob(Changes, Label, OperationDescriptors.ChangesCommit, OperationScope.Context(4, Context), work.RunAsync,
                isShownInPlace: isShownInPlace).WasStarted);
            return work;
        }

        public async Task<Work> ShowCommitAsync(JobLogStripLook look = JobLogStripLook.Map)
        {
            await RenderStripAsync(look);
            var work = StartCommit();
            await work.Started;
            await HtmlAsync();
            Clock.Advance(JobLogStrip.ShowAfter);
            Assert.Contains(Label, await HtmlAsync(), StringComparison.Ordinal);
            return work;
        }

        public Task<WorkspaceGitChangesCommitGeneration.Outcome> WriteMessageAsync(Work work, string? error) =>
            WorkspaceCommitMessageFirst.WithOverlayAsync(Jobs, Changes, "Writing the commit message...", "ai", async (_, ct) =>
            {
                await work.RunAsync(Jobs.GetJob(Changes)!, ct);
                return error is null
                    ? WorkspaceGitChangesCommitGeneration.Outcome.Succeeded("Add the strip", "Example provider", textAtClick: "")
                    : WorkspaceGitChangesCommitGeneration.Outcome.Failed(error, "Example provider", textAtClick: "");
            }, CancellationToken.None, isShownInPlace: true);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            _ownJobs?.Dispose();
            await Services.DisposeAsync();
        }
    }

    private sealed class FailingScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromException<TValue>(new JSException("the script failed"));
    }

    private sealed class Navigation : NavigationManager
    {
        public Navigation(string url) => Initialize("http://127.0.0.1/", "http://127.0.0.1" + url);

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }
}
