using System.Data.Common;
using System.Text.RegularExpressions;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>"Show the newest commit" below "Nothing to commit": there exactly when the branch has a commit to show, and one stop back.</summary>
public sealed class ChangesPageCommitsButtonTests
{
    [Fact]
    public async Task A_press_goes_one_stop_back()
    {
        await using var page = await OpenListAsync(commits: 3);

        var html = await page.WhenAsync(HasButton);
        Assert.Matches("(?s)>Nothing to commit</h3>.*<button[^>]* disabled[^>]*>Show the newest commit</button>", html); // the map has to be there for it
        await page.OpenMapAsync();
        await page.Renderer.ClickAsync("Show the newest commit");

        Assert.Equal(1, page.Browser.Count("previous"));
        await page.ReportAsync(At());
        Assert.False(HasButton(await page.Renderer.HtmlAsync()));
    }

    /// <summary>A branch that is where its base is has a history, but nothing of its own.</summary>
    [Fact]
    public async Task Without_commits_there_is_none()
    {
        await using var page = await OpenListAsync(commits: 0);
        await page.WhenKnownAsync(_ => true, "the state");

        Assert.False(HasButton(await page.WhenAsync(h => h.Contains(">Nothing to commit<"))));
    }

    [Fact]
    public async Task With_changed_files_there_is_none()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.StoreCommitsAsync(3);
        await page.OpenListAsync();
        await page.OpenMapAsync();

        Assert.False(HasButton(await page.Renderer.HtmlAsync()));
    }

    [Fact]
    public async Task It_comes_with_the_first_commit_and_goes_with_the_last()
    {
        await using var page = await OpenListAsync(commits: 0);
        await page.WhenKnownAsync(_ => true, "the state");

        await page.StoreCommitsAsync(1);
        await page.WhenAsync(HasButton);

        await page.StoreCommitsAsync(0);
        await page.WhenAsync(h => ShowsFiles(h) && !HasButton(h));
    }

    [Fact]
    public async Task While_it_is_not_known_there_is_none()
    {
        var histories = new HeldHistories();
        await using var page = await CreateAsync(options => options.AddInterceptors(histories));
        await page.ScanAsync();
        await page.StoreCommitsAsync(3);
        var held = histories.Next = page.Hold();
        await page.OpenAsync();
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
        await page.OpenAsync();
        await page.WhenKnownAsync(s => s.ContextId == page.Workspace.Value && s.WasRead, "the Workspace");
        Assert.Equal(ofTheWorkspace > 0, HasButton(await page.WhenAsync(ShowsFiles)));

        foreach (var (context, commits) in new[] { (feature, ofTheFeature), (page.Workspace, ofTheWorkspace) })
        {
            var asked = histories.Asked;
            var held = histories.Next = page.Hold();
            await page.ChooseAsync(context);
            await page.UntilAsync(() => histories.Asked > asked, "the histories of the other one are read");
            Assert.False(HasButton(await page.Renderer.HtmlAsync()));

            held.SetResult();
            await page.WhenKnownAsync(s => s.ContextId == context.Value && s.WasRead, "the other one");
            Assert.Equal(commits > 0, HasButton(await page.WhenAsync(ShowsFiles)));
        }
    }

    /// <summary>The bridge opened halfway. It is closed, so it tells nothing that nobody would correct, and there is no map to go back on.</summary>
    [Fact]
    public async Task A_history_that_could_not_be_opened_has_none()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Histories.Answers["add_UnstoredReadsChanged"] = _ => throw new InvalidOperationException("no");
        await page.OpenAsync();
        await page.WhenAsync(h => h.Contains("could not be opened"));

        await page.StoreCommitsAsync(3);

        Assert.False(HasButton(await page.Renderer.HtmlAsync()));
    }

    private static bool HasButton(string html) => html.Contains(">Show the newest commit<");

    /// <summary>The page without a changed file.</summary>
    private static async Task<ChangesPageFixture> OpenListAsync(int commits)
    {
        var page = await CreateAsync();
        await page.ScanAsync();
        await page.StoreCommitsAsync(commits);
        await page.OpenListAsync();
        return page;
    }

    /// <summary>The next read of the stored histories waits until the test lets it go.</summary>
    internal sealed class HeldHistories : DbCommandInterceptor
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
