using System.Data.Common;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static GrayMoon.App.Tests.ChangesPage.ChangesPageFixture;

namespace GrayMoon.App.Tests.ChangesPage;

/// <summary>"Commits" below "No changes": there exactly when the map has a commit to show, and the same way to it as the Activity button.</summary>
public sealed class ChangesPageCommitsButtonTests
{
    [Fact]
    public async Task It_is_there_when_the_context_has_commits()
    {
        await using var page = await OpenListAsync(commits: 3);

        var html = await page.WhenAsync(HasButton);

        Assert.Matches("(?s)>No changes</div>.*<button[^>]*class=\"btn btn-outline-secondary text-nowrap git-changes-empty__button\"[^>]*>\\s*Commits\\s*</button>", html);
        // The two of the header stay where they are.
        Assert.Contains("aria-label=\"Refresh\"", html);
        Assert.Contains("aria-label=\"Branch Activity\"", html);
    }

    /// <summary>A branch that is where its base is has a history, but nothing of its own.</summary>
    [Fact]
    public async Task Without_commits_there_is_none()
    {
        await using var page = await OpenListAsync(commits: 0);
        await page.WhenKnownAsync(_ => true, "the state");

        Assert.False(HasButton(await page.Renderer.HtmlAsync()));
        Assert.Empty(Reads(page)); // what is stored is enough
    }

    /// <summary>All was committed in a Feature whose map nobody opened yet.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public async Task Histories_that_were_never_read_are_read_once(int commits)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Histories.Answers["RequestRefreshAsync"] = _ => page.StoreCommitsAsync(commits);

        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.Repositories.Single().State == "Ready", "the history");
        await SomethingHappensAsync(page);

        Assert.Equal(commits > 0, HasButton(await page.Renderer.HtmlAsync()));
        var read = Assert.Single(Reads(page));
        Assert.Equal(page.Workspace, read[0]);
        Assert.Equal([page.Ctx.RepositoryId], (IReadOnlyCollection<int>)read[1]!);
        // Nothing that belongs to the map.
        Assert.Empty(page.Histories.Named("EnsureWatchedAsync"));
        Assert.Equal(0, page.Maps);
    }

    [Fact]
    public async Task With_changed_files_nothing_is_read()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.UncommittedFiles == 1, "the state");
        await SomethingHappensAsync(page, Changed("src/a.cs"));

        Assert.Empty(Reads(page));
    }

    /// <summary>Activity says it when it is opened. Here only the button is not there.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_history_that_cannot_be_read_gives_no_button_and_no_message(bool isRead)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        // The question itself fails, or git did.
        page.Histories.Answers["RequestRefreshAsync"] = _ => isRead ? page.StoreCommitsAsync(0, state: BranchHistoryState.Failed) : throw new InvalidOperationException("no database");
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => isRead ? s.Repositories.Single().State == "Failed" : s.HasCheckFailed, "the failure");
        await SomethingHappensAsync(page);

        var html = await page.Renderer.HtmlAsync();
        Assert.False(HasButton(html));
        Assert.DoesNotContain("role=\"alert\"", html);
        Assert.Empty(page.Toasts.Toasts);
        Assert.Single(Reads(page));
    }

    /// <summary>What was asked for the context before is cancelled, and what it still finds is not taken for the shown one.</summary>
    [Fact]
    public async Task A_change_of_the_context_leaves_the_read_behind()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.StoreCommitsAsync(0);
        CancellationToken read = default;
        page.Histories.Answers["RequestRefreshAsync"] = args => Task.Delay(Timeout.Infinite, read = (CancellationToken)args[2]!);
        await page.OpenListAsync();
        await page.ChooseAsync(feature);
        await page.UntilAsync(() => Reads(page).Count == 1, "the read");
        Assert.False(read.IsCancellationRequested);

        await page.ChooseAsync(page.Workspace);
        Assert.True(read.IsCancellationRequested);
        await page.StoreCommitsAsync(3, feature);
        await page.WhenKnownAsync(s => s.ContextId == page.Workspace.Value, "the Workspace");
        await SomethingHappensAsync(page);

        Assert.False(HasButton(await page.Renderer.HtmlAsync()));
        Assert.Equal(feature, Assert.Single(Reads(page))[0]);
        // Opened again it is another opening.
        await page.ChooseAsync(feature);
        await page.WhenAsync(HasButton);
    }

    [Fact]
    public async Task The_read_ends_with_the_page()
    {
        CancellationToken read = default;
        await using (var page = await CreateAsync())
        {
            await page.ScanAsync();
            page.Histories.Answers["RequestRefreshAsync"] = args => Task.Delay(Timeout.Infinite, read = (CancellationToken)args[2]!);
            await page.OpenListAsync();
            await page.UntilAsync(() => Reads(page).Count == 1, "the read");
            Assert.False(read.IsCancellationRequested);
        }

        Assert.True(read.IsCancellationRequested);
    }

    /// <summary>Without the Worker nobody can read. When it is back the page does it.</summary>
    [Fact]
    public async Task Without_the_worker_nothing_is_read_until_it_is_back()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Ctx.WorkerBridge.IsWorkerConnected = false;
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.Monitoring == BranchActivityMonitoring.WorkerAway, "the Worker is away");
        await page.Renderer.HtmlAsync();
        Assert.Empty(Reads(page));

        page.Ctx.WorkerBridge.IsWorkerConnected = true;
        await page.ScanAsync();
        await page.UntilAsync(() => Reads(page).Count == 1, "the read");
    }

    /// <summary>The folders are created or removed: they are not read.</summary>
    [Fact]
    public async Task While_the_folders_are_created_or_removed_nothing_is_read()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.StoreCommitsAsync(0);
        await page.OpenListAsync();
        var pause = page.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(page.Ctx.WorkspaceId, feature.Value);
        await page.ChooseAsync(feature);
        await page.WhenKnownAsync(s => s.Monitoring == BranchActivityMonitoring.Paused, "the pause");
        await page.Renderer.HtmlAsync();
        Assert.Empty(Reads(page));

        pause.Dispose();
        await page.UntilAsync(() => Reads(page).Count == 1, "the read");
    }

    [Fact]
    public async Task It_comes_with_the_first_commit_and_goes_with_the_last()
    {
        await using var page = await OpenListAsync(commits: 0);
        await page.WhenKnownAsync(_ => true, "the state");

        await page.StoreCommitsAsync(1);
        await page.WhenAsync(HasButton);

        await page.StoreCommitsAsync(0);
        await page.WhenAsync(h => ShowsWorking(h) && !HasButton(h));
    }

    [Fact]
    public async Task Commits_that_were_all_seen_count_too()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        await page.StoreCommitsAsync(3);
        page.Browser.Answer("grayMoonActivity.host.remembered", _ => new { intent = "ExplicitWorking", lastSeen = new[] { new { repositoryId = page.Ctx.RepositoryId, sha = Rig.Sha("tip"), time = 100L } } });
        await page.OpenAsync();
        await page.WhenAsync(HasButton);

        Assert.Equal(Rig.Sha("tip"), page.LastSeen);
        Assert.Equal(0, page.Header.UnseenCommits);
    }

    [Fact]
    public async Task While_it_is_not_known_there_is_none()
    {
        var histories = new HeldHistories();
        await using var page = await CreateAsync(options => options.AddInterceptors(histories));
        await page.ScanAsync();
        await page.StoreCommitsAsync(3);
        var held = histories.Next = page.Hold();
        await page.OpenListAsync();
        await page.UntilAsync(() => histories.Asked > 0, "the histories are read");

        Assert.False(HasButton(await page.Renderer.HtmlAsync()));

        held.SetResult();
        await page.WhenAsync(HasButton);
    }

    /// <summary>Each context has its own answer, and that of the one before is not shown until the new one is there.</summary>
    [Theory]
    [InlineData(3, 0)]
    [InlineData(0, 3)]
    public async Task It_belongs_to_the_shown_context(int ofTheFeature, int ofTheWorkspace)
    {
        var histories = new HeldHistories();
        await using var page = await CreateAsync(options => options.AddInterceptors(histories));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.StoreCommitsAsync(ofTheWorkspace);
        await page.StoreCommitsAsync(ofTheFeature, feature);
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.ContextId == page.Workspace.Value, "the Workspace");
        Assert.Equal(ofTheWorkspace > 0, HasButton(await page.Renderer.HtmlAsync()));

        foreach (var (context, commits) in new[] { (feature, ofTheFeature), (page.Workspace, ofTheWorkspace) })
        {
            var asked = histories.Asked;
            var held = histories.Next = page.Hold();
            await page.ChooseAsync(context);
            await page.WhenAsync(ShowsWorking);
            await page.UntilAsync(() => histories.Asked > asked, "the histories of the other one are read");
            Assert.False(HasButton(await page.Renderer.HtmlAsync()));

            held.SetResult();
            await page.WhenKnownAsync(s => s.ContextId == context.Value, "the other one");
            Assert.Equal(commits > 0, HasButton(await page.Renderer.HtmlAsync()));
        }
    }

    [Fact]
    public async Task While_the_scan_runs_abort_has_its_place()
    {
        await using var page = await OpenListAsync(commits: 3);
        await page.WhenAsync(HasButton);
        await page.UntilAsync(() => !page.IsScanRunning, "no scan runs");
        var scan = page.Hold<GitChangesScanOutcome>();
        page.Scanner.Answers["ScanWorkspaceAsync"] = _ => scan.Task;

        await page.Renderer.ClickLabelledAsync("Refresh");
        var html = await page.WhenAsync(h => Regex.IsMatch(h, ">\\s*Abort\\s*<"));
        Assert.False(HasButton(html));

        scan.SetResult(GitChangesScanOutcome.Scanned);
        await page.WhenAsync(HasButton);
    }

    /// <summary>The bridge opened halfway and still tells what is stored, but the map cannot be shown.</summary>
    [Fact]
    public async Task A_history_that_could_not_be_opened_has_none()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Histories.Answers["add_UnstoredReadsChanged"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();
        await page.WhenAsync(h => h.Contains("could not be opened"));

        await page.StoreCommitsAsync(3);
        await page.WhenKnownAsync(s => s.HasCommits, "the commits");

        Assert.False(HasButton(await page.Renderer.HtmlAsync()));
    }

    /// <summary>The Activity button works then too. Only "No changes" is not said, because nobody knows it.</summary>
    [Fact]
    public async Task It_stays_while_the_folders_are_created_or_removed()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.StoreCommitsAsync(3, feature);
        await page.OpenListAsync();
        await page.ChooseAsync(feature);
        await page.WhenAsync(HasButton);
        using var pause = page.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(page.Ctx.WorkspaceId, feature.Value);

        var html = await page.WhenAsync(h => h.Contains(PausedContextNote.NoteText) && !h.Contains(">No changes<"));
        Assert.True(HasButton(html));
        await page.Renderer.ClickAsync("Commits");
        await page.WhenAsync(ShowsActivity);
    }

    [Fact]
    public async Task A_press_shows_the_map_is_remembered_and_keeps_the_focus()
    {
        await using var page = await OpenListAsync(commits: 3);
        await page.WhenAsync(HasButton);
        page.Browser.Forget();

        await page.Renderer.ClickAsync("Commits");

        var html = await page.WhenAsync(ShowsActivity);
        Assert.False(HasButton(html));
        await page.UntilAsync(() => page.Browser.Count("focusElement") == 1, "the focus");
        lock (page.Browser.Calls)
        {
            Assert.Contains("intent = Auto", Assert.Single(page.Browser.Calls, c => c.Name == "grayMoonActivity.host.remember").Args[2]!.ToString());
            var focused = (string)Assert.Single(page.Browser.Calls, c => c.Name == "focusElement").Args[0]!;
            Assert.Matches($"<button[^>]* id=\"{focused}\"[^>]*aria-label=\"Branch Activity\"", html);
        }

        // As after the Activity button of the header, which leads back.
        await page.ToggleAsync();
        await page.WhenAsync(HasButton);
    }

    /// <summary>The second click can arrive before the browser has taken the button away.</summary>
    [Fact]
    public async Task A_double_click_does_not_lead_back()
    {
        await using var page = await OpenListAsync(commits: 3);
        await page.WhenAsync(HasButton);
        page.Browser.Forget();

        await page.OnPageAsync(async () =>
        {
            var press = typeof(GrayMoon.App.Components.Pages.WorkspaceGitChanges).GetMethod("ShowCommitsAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            await Task.WhenAll((Task)press.Invoke(page.Page, null)!, (Task)press.Invoke(page.Page, null)!);
        });

        await page.CallAsync("StateHasChanged");
        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Equal(1, page.Browser.Count("grayMoonActivity.host.remember"));
    }

    /// <summary>What the page asked for the histories, apart from Activity.</summary>
    private static List<object?[]> Reads(ChangesPageFixture page) => page.Histories.Named("RequestRefreshAsync");

    /// <summary>A scan finds another commit: the page gets a new state and renders, and nothing about the histories is another one.</summary>
    private static async Task SomethingHappensAsync(ChangesPageFixture page, params GrayMoon.Common.Git.GitChangeEntry[] files)
    {
        var before = await page.Renderer.Dispatcher.InvokeAsync(() => page.Field<BranchActivityStatus?>("_activityStatus"));
        page.Head = "another";
        await page.ScanAsync(files: [.. files, .. new[] { Changed("one more") }]);
        await page.WhenKnownAsync(s => s != before && s.UncommittedFiles == files.Length + 1, "the first scan");
        await page.ScanAsync(files: files);
        await page.WhenKnownAsync(s => s.UncommittedFiles == files.Length, "the second scan");
        await page.CallAsync("StateHasChanged");
    }

    private static bool HasButton(string html) => Regex.IsMatch(html, "<button[^>]*>\\s*Commits\\s*</button>");

    /// <summary>The page with Working Changes and no changed file. Null: no history was ever read.</summary>
    private static async Task<ChangesPageFixture> OpenListAsync(int? commits)
    {
        var page = await CreateAsync();
        await page.ScanAsync();
        if (commits is { } count)
            await page.StoreCommitsAsync(count);
        await page.OpenListAsync();
        return page;
    }

    /// <summary>The next read of the stored histories waits until the test lets it go.</summary>
    private sealed class HeldHistories : DbCommandInterceptor
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);
        public TaskCompletionSource? Next { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && command.CommandText.Contains("\"WorkspaceGitContextBranchHistories\""))
            {
                Interlocked.Increment(ref _asked);
                await next.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }
}
