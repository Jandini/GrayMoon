using System.Text.RegularExpressions;
using GrayMoon.App.Data;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The header of Changes shows numbers of lines only when they are those of the files, and says else whether they are being counted.</summary>
public sealed class ChangesPageLinesTests
{
    private const string Counting = "counting lines", NotRead = "lines not read", LinesTitle = "Lines added and deleted";

    /// <summary>The title of the text in the header, or null when the header does not have the text.</summary>
    private static string? TitleOf(string html, string text) =>
        Regex.Match(html, $"<span class=\"git-changes-header__summary-item\" title=\"([^\"]*)\"[^>]*>{text}</span>") is { Success: true } match ? match.Groups[1].Value : null;

    private static async Task<ChangesPageFixture> OpenWithFileAsync(bool isCounting = false)
    {
        var page = await CreateAsync();
        page.LineCounts.Answers["IsCounting"] = _ => isCounting;
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.UncommittedFiles == 1, "the state");
        return page;
    }

    /// <summary>What a count stored.</summary>
    private static async Task StoreAsync(ChangesPageFixture page, int? insertions, string? reason = null)
    {
        await using var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Insertions, insertions).SetProperty(r => r.Deletions, insertions).SetProperty(r => r.LineStatsReason, reason));
    }

    /// <summary>The service tells of a count, as it does from a thread of its own.</summary>
    private static void Tell(ChangesPageFixture page, bool isCounting, GitChangesCountingChange? change = null)
    {
        page.LineCounts.Answers["IsCounting"] = _ => isCounting;
        var told = (Action<GitChangesCountingChange>)page.LineCounts.Named("add_CountingChanged").Last()[0]!;
        told(change ?? new GitChangesCountingChange(page.Ctx.WorkspaceId, page.Ctx.RepositoryId, page.Workspace.Value));
    }

    [Fact]
    public async Task A_count_is_said_while_it_runs_and_its_numbers_follow_without_anything_in_between()
    {
        await using var page = await OpenWithFileAsync(isCounting: true);
        var html = await page.WhenAsync(h => h.Contains(Counting));
        Assert.Equal("The lines are being counted: graymoon-api", TitleOf(html, Counting));
        Assert.Contains("1 changed", html);
        Assert.DoesNotContain(LinesTitle, html);

        var held = page.Hold();
        page.Reads.Answers["GetRepositoryAsync"] = args => AnswerAsync(args);
        async Task<WorkspaceGitChangesRepositoryView?> AnswerAsync(object?[] args)
        {
            await held.Task;
            return await page.Get<WorkspaceGitChangesReadService>().GetRepositoryAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, (int)args[2]!, CancellationToken.None);
        }

        await StoreAsync(page, 12);
        Tell(page, isCounting: false);
        await page.UntilAsync(() => page.Reads.Named("GetRepositoryAsync").Count > 0, "the read after the count");
        html = await page.Renderer.HtmlAsync();
        Assert.Contains(Counting, html); // the count ended, and its numbers are on the way
        Assert.DoesNotContain(NotRead, html);

        held.SetResult();
        html = await page.WhenAsync(h => h.Contains(LinesTitle));
        Assert.Contains("+12", html);
        Assert.DoesNotContain(Counting, html);
        Assert.DoesNotContain(NotRead, html);
    }

    [Fact]
    public async Task A_count_that_failed_is_said_with_its_reason_and_a_new_one_has_priority()
    {
        await using var page = await OpenWithFileAsync(isCounting: true);
        await page.WhenAsync(h => h.Contains(Counting));

        await StoreAsync(page, null, GitLineStatsReasons.NewFileNotRead);
        Tell(page, isCounting: false);
        var html = await page.WhenAsync(h => h.Contains(NotRead));
        Assert.Equal("A new file could not be read: graymoon-api", TitleOf(html, NotRead));
        Assert.DoesNotContain(Counting, html);

        Tell(page, isCounting: true);
        html = await page.WhenAsync(h => h.Contains(Counting));
        Assert.DoesNotContain(NotRead, html);
    }

    /// <summary>A count that stored nothing has ended too.</summary>
    [Fact]
    public async Task A_count_that_ended_without_a_trace_is_not_said_for_good()
    {
        await using var page = await OpenWithFileAsync(isCounting: true);
        await page.WhenAsync(h => h.Contains(Counting));

        Tell(page, isCounting: false, new GitChangesCountingChange(page.Ctx.WorkspaceId));

        var html = await page.WhenAsync(h => h.Contains(NotRead));
        Assert.Equal("Not counted yet: graymoon-api", TitleOf(html, NotRead));
    }

    [Fact]
    public async Task A_count_of_another_workspace_or_context_changes_nothing()
    {
        await using var page = await OpenWithFileAsync();
        await page.WhenAsync(h => h.Contains(NotRead));
        var reads = page.Reads.Named("GetRepositoryAsync").Count;

        Tell(page, isCounting: true, new GitChangesCountingChange(page.Ctx.WorkspaceId + 1));
        Tell(page, isCounting: true, new GitChangesCountingChange(page.Ctx.WorkspaceId, page.Ctx.RepositoryId, page.Workspace.Value + 1));
        Tell(page, isCounting: true, new GitChangesCountingChange(page.Ctx.WorkspaceId, page.Ctx.RepositoryId + 1, page.Workspace.Value));
        await page.OnPageAsync(() => Task.CompletedTask); // after all three were heard

        Assert.DoesNotContain(Counting, await page.Renderer.HtmlAsync());
        Assert.Equal(reads, page.Reads.Named("GetRepositoryAsync").Count);
    }

    /// <summary>The load read the row before the count stored its numbers, and the page heard of the end while it still showed the numbers of before: nobody tells of it again.</summary>
    [Fact]
    public async Task A_count_that_ends_while_the_page_loads_is_not_missed()
    {
        await using var page = await OpenWithFileAsync(isCounting: true);
        await StoreAsync(page, 7);
        Tell(page, isCounting: false);
        await page.WhenAsync(h => h.Contains("+7"));
        await StoreAsync(page, null); // the file changed
        page.Reads.Answers["GetContextAsync"] = args => AnswerAsync(args);
        async Task<WorkspaceGitChangesView> AnswerAsync(object?[] args)
        {
            var read = await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
            await StoreAsync(page, 12);
            Tell(page, isCounting: false);
            return read;
        }

        await page.CallAsync("LoadAsync");

        await page.WhenAsync(h => h.Contains("+12"));
    }

    /// <summary>Two reads of one repository at a time: the one that began first ends last and has the row from before the count.</summary>
    [Fact]
    public async Task An_older_read_does_not_take_the_numbers_away()
    {
        await using var page = await OpenWithFileAsync(isCounting: true);
        await page.WhenAsync(h => h.Contains(Counting));
        var held = page.Hold();
        var reads = 0;
        page.Reads.Answers["GetRepositoryAsync"] = args => AnswerAsync(args);
        async Task<WorkspaceGitChangesRepositoryView?> AnswerAsync(object?[] args)
        {
            var isFirst = reads++ == 0;
            var read = await page.Get<WorkspaceGitChangesReadService>().GetRepositoryAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, (int)args[2]!, CancellationToken.None);
            if (isFirst)
                await held.Task;
            return read;
        }

        var older = page.CallAsync("PatchRepositoryLiveAsync", page.Ctx.WorkspaceId, page.Workspace.Value, page.Ctx.RepositoryId);
        await StoreAsync(page, 12);
        Tell(page, isCounting: false);
        await page.WhenAsync(h => h.Contains("+12"));
        held.SetResult();
        await older;

        Assert.Contains("+12", await page.Renderer.HtmlAsync());
    }

    /// <summary>"1 not known" has the reason in its tooltip. The lines have the same one, so it is not said twice.</summary>
    [Fact]
    public async Task What_the_header_says_of_the_repository_is_not_said_of_its_lines_again()
    {
        await using var page = await OpenWithFileAsync();
        await page.WhenAsync(h => h.Contains(NotRead));

        await page.FailAsync("The HEAD is damaged.");
        await page.CallAsync("LoadAsync");

        var html = await page.WhenAsync(h => h.Contains("1 not known"));
        Assert.DoesNotContain(NotRead, html);
        Assert.DoesNotContain(LinesTitle, html);
    }

    /// <summary>A Refresh counts the lines too, and it is no count of the service.</summary>
    [Fact]
    public async Task A_refresh_of_the_page_is_a_count()
    {
        await using var page = await OpenWithFileAsync();
        await page.WhenAsync(h => h.Contains(NotRead));
        var held = page.Hold<GitChangesScanOutcome>();
        page.Scanner.Answers["ScanWorkspaceAsync"] = _ => held.Task;

        await page.CallAsync("ManualRefreshAsync");
        var html = await page.WhenAsync(h => h.Contains(Counting));
        Assert.DoesNotContain(NotRead, html);

        await StoreAsync(page, 12);
        held.SetResult(GitChangesScanOutcome.Scanned);
        Assert.DoesNotContain(Counting, await page.WhenAsync(h => h.Contains("+12")));
    }

    [Fact]
    public async Task A_visit_asks_for_the_count_once()
    {
        await using var page = await OpenWithFileAsync();

        Assert.Equal([page.Ctx.WorkspaceId], page.LineCounts.Named("RequestWorkspace").Select(a => (int)a[0]!));
    }

    /// <summary>A scan of an earlier visit still ran when the page opened. Its end asked for nothing, and repositories stayed without numbers.</summary>
    [Fact]
    public async Task A_visit_during_local_work_asks_for_the_count_when_the_work_ends()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        var held = page.Hold();
        page.Get<IBackgroundJobService>().StartJob(WorkspaceJobKeys.GitChangesScanKey(page.Ctx.WorkspaceId), "Scan", (_, _) => held.Task);
        await page.OpenListAsync();
        Assert.Empty(page.LineCounts.Named("RequestWorkspace"));

        held.SetResult();

        await page.UntilAsync(() => page.LineCounts.Named("RequestWorkspace").Count > 0, "the request after the scan");
        Assert.Single(page.LineCounts.Named("RequestWorkspace"));
    }

    /// <summary>The service lives as long as the App: a subscription that stays keeps the page and its circuit in memory.</summary>
    [Fact]
    public async Task The_subscription_ends_with_the_page()
    {
        await using var page = await OpenWithFileAsync();
        var told = Assert.Single(page.LineCounts.Named("add_CountingChanged"))[0];
        var before = page.LineCounts.Named("remove_CountingChanged").Count;

        await page.Page.DisposeAsync();

        Assert.Equal(told, Assert.Single(page.LineCounts.Named("remove_CountingChanged").Skip(before))[0]);
    }
}
