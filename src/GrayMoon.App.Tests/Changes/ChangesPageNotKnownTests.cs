using System.Text.RegularExpressions;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>Working Changes says "No changes" only when that is proven, and its header does not read as clean before.</summary>
public sealed class ChangesPageNotKnownTests
{
    private const string NoChanges = ">No changes<", NotKnown = "It is not known what is uncommitted", Zeros = "0 staged";

    /// <summary>The summary of the header as a person reads it.</summary>
    private static string Summary(string html) => Regex.Replace(Regex.Replace(
        Regex.Match(html, "git-changes-header__summary\">([\\s\\S]*?)<span class=\"workspace-repos-title-spacer").Groups[1].Value, "<[^>]*>", " "), "\\s+", " ").Trim();

    private static string Chip(string html) => Regex.Match(html, "<span class=\"[^\"]*git-changes-header__not-known[^\"]*\"[^>]*>").Value;

    private static async Task<ChangesPageFixture> OpenScannedAsync(params GitChangeEntry[] files)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: files);
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.UncommittedFiles == files.Length, "the state");
        return page;
    }

    private static void AssertNotClean(string html)
    {
        Assert.DoesNotContain(NoChanges, html);
        Assert.DoesNotContain(Zeros, html);
        Assert.DoesNotContain("0 changed", html);
        Assert.DoesNotMatch("\\b0 of \\d", html);
    }

    [Fact]
    public async Task A_clean_context_says_no_changes_and_its_header_counts_them()
    {
        await using var page = await OpenScannedAsync();

        var html = await page.WhenAsync(h => h.Contains(NoChanges));

        Assert.Contains("0 of 1 repository", Summary(html));
        Assert.Contains("0 staged 0 changed", Summary(html));
        Assert.DoesNotContain("not known", html);
    }

    [Fact]
    public async Task A_read_that_failed_is_said_with_the_repository_and_the_error()
    {
        await using var page = await OpenScannedAsync();
        await page.WhenAsync(h => h.Contains(NoChanges));

        await page.FailAsync("The HEAD is damaged.");

        var html = await page.WhenAsync(h => h.Contains(NotKnown));
        AssertNotClean(html);
        Assert.Contains("Could not be read: graymoon-api. The HEAD is damaged.", html);
        Assert.Contains("1 not known", Summary(html));
        Assert.DoesNotContain("repositor", Summary(html));
        Assert.Contains("Could not be read: graymoon-api. The HEAD is damaged.", Chip(html));

        await page.ScanAsync();
        html = await page.WhenAsync(h => h.Contains(NoChanges));
        Assert.Contains(Zeros, html);
        Assert.Equal("", Chip(html));
    }

    [Fact]
    public async Task A_repository_that_was_never_read_is_not_clean()
    {
        await using var page = await CreateAsync();
        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains(NotKnown));

        AssertNotClean(html);
        Assert.DoesNotContain("No changed repositories", html);
        Assert.Contains("No read since the last interruption: graymoon-api.", html);
    }

    [Fact]
    public async Task Without_the_worker_nothing_is_called_clean()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Ctx.WorkerBridge.IsWorkerConnected = false;
        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains(NotKnown));

        AssertNotClean(html);
        Assert.Contains("The Worker is not connected.", html);
        Assert.Contains("1 not known", Summary(html));
    }

    /// <summary>The page hears of the pause before the bridge does, and is never clean in between.</summary>
    [Fact]
    public async Task While_the_folders_are_created_or_removed_nothing_is_called_clean()
    {
        var bridge = new ChangesPageCommitsButtonTests.HeldHistories();
        await using var page = await CreateAsync(o => o.AddInterceptors(bridge));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.OpenListAsync();
        await page.ChooseAsync(feature);
        await page.WhenAsync(h => h.Contains(NoChanges));
        var held = bridge.Next = page.Hold(); // the bridge cannot read

        using var pause = page.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(page.Ctx.WorkspaceId, feature.Value);

        var html = await page.WhenAsync(h => h.Contains("Monitoring is paused"));
        Assert.Contains(NotKnown, html);
        AssertNotClean(html);
        held.SetResult();
    }

    [Fact]
    public async Task A_history_that_cannot_be_opened_is_the_reason_and_can_be_tried_again()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains(NotKnown));
        AssertNotClean(html);
        Assert.Contains("Branch Activity could not be opened.", html);
        Assert.Contains("Not known", Summary(html));

        page.Browser.Forget();
        await page.Renderer.ClickAsync("Try again");
        html = await page.WhenAsync(h => h.Contains(NotKnown));
        var focused = (string)Assert.Single(page.Browser.Calls, c => c.Name == "focusElement").Args[0]!;
        Assert.Matches($"<button[^>]* id=\"{focused}\"[^>]*>\\s*Try again", html);

        page.HistoryNews.Answers.Remove("add_Changed");
        await page.Renderer.ClickAsync("Try again");
        html = await page.WhenAsync(h => h.Contains(NoChanges));
        Assert.DoesNotContain("Try again", html);
    }

    [Fact]
    public async Task Without_a_checkout_it_says_that()
    {
        await using var page = await CreateAsync();
        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == page.Workspace.Value).ExecuteDeleteAsync();
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = page.Workspace.Value, WorkspaceRepositoryId = page.Ctx.WorkspaceRepositoryId, SyncStatus = RepoSyncStatus.NotCloned,
            });
            await db.SaveChangesAsync();
        }

        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains("No repository has a checkout here"));
        AssertNotClean(html);
        Assert.DoesNotContain(NotKnown, html);
        Assert.DoesNotContain("Try again", html);
        Assert.Equal("", Chip(html));
    }

    /// <summary>The page has its own files before the bridge knows whether they are all.</summary>
    [Fact]
    public async Task Until_the_state_is_read_it_says_that_it_reads()
    {
        var bridge = new ChangesPageCommitsButtonTests.HeldHistories();
        await using var page = await CreateAsync(o => o.AddInterceptors(bridge));
        await page.ScanAsync();
        var held = bridge.Next = page.Hold();
        await page.OpenListAsync();

        var html = await page.Renderer.HtmlAsync();
        AssertNotClean(html);
        Assert.Contains("Reading the uncommitted files", html);
        Assert.DoesNotContain(NotKnown, html);
        Assert.DoesNotContain("repositor", Summary(html));
        bridge.Next = null;
        held.SetResult();
        await page.WhenAsync(h => h.Contains(NoChanges));
    }

    [Fact]
    public async Task Files_that_may_be_old_have_one_line_that_names_the_repository()
    {
        await using var page = await OpenScannedAsync(Changed("src/a.cs"));
        Assert.DoesNotContain("git-changes-not-known", await page.WhenAsync(h => h.Contains("a.cs")));

        await page.FailAsync("The HEAD is damaged.");

        var html = await page.WhenAsync(h => h.Contains("git-changes-not-known"));
        Assert.Contains("a.cs", html);
        Assert.Contains("git-changes-commit-message", html);
        Assert.Single(Regex.Matches(html, "class=\"git-changes-not-known\""));
        Assert.Matches("class=\"git-changes-not-known\"[^>]*>[\\s\\S]*?Could not be read: graymoon-api\\. The HEAD is damaged\\.", html);
        Assert.Contains("1 of 1 repository 1 not known 1 changed", Summary(html)); // what is there is counted, and no zero is claimed
        Assert.DoesNotContain("Try again", html);

        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.WhenAsync(h => h.Contains("a.cs") && !h.Contains("git-changes-not-known"));
    }

    [Fact]
    public async Task Files_beside_a_history_that_cannot_be_opened_have_the_message_and_the_button()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains("could not be opened") && h.Contains("a.cs"));
        Assert.Matches("role=\"alert\"[\\s\\S]*>Branch Activity could not be opened\\.", html);
        Assert.Single(Regex.Matches(html, "Try again"));

        page.HistoryNews.Answers.Remove("add_Changed");
        await page.Renderer.ClickAsync("Try again");
        await page.WhenAsync(h => h.Contains("a.cs") && !h.Contains("could not be opened"));
    }

    /// <summary>Everything is committed: the page knows it first. Nothing is claimed, no zero either, for as long as the bridge has not answered.</summary>
    [Fact]
    public async Task While_only_the_page_knows_of_a_commit_nothing_new_is_said()
    {
        var bridge = new ChangesPageCommitsButtonTests.HeldHistories();
        await using var page = await CreateAsync(o => o.AddInterceptors(bridge));
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.UncommittedFiles == 1, "the state");
        var held = bridge.Next = page.Hold();

        await page.ScanAsync();
        await page.CallAsync("LoadAsync");

        var html = await page.WhenAsync(h => !h.Contains("git-changes-commit-message"));
        Assert.DoesNotContain("Reading", html);
        Assert.DoesNotContain("not shown yet", html);
        AssertNotClean(html);
        // It never answers: another render changes nothing.
        await page.CallAsync("LoadAsync");
        AssertNotClean(await page.Renderer.HtmlAsync());
        bridge.Next = null;
        held.SetResult();
        await page.WhenAsync(h => h.Contains(NoChanges));
    }

    /// <summary>The bridge was faster than the page: that is not "No changes" any more, and not "Reading".</summary>
    [Fact]
    public async Task Files_that_only_the_bridge_knows_are_counted()
    {
        await using var page = await OpenScannedAsync();
        await page.WhenAsync(h => h.Contains(NoChanges));
        var held = page.Hold();
        page.Reads.Answers["GetContextStampsAsync"] = args => AnswerAsync(args);
        async Task<IReadOnlyList<GitChangesRepositoryStamp>> AnswerAsync(object?[] args)
        {
            await held.Task;
            return await page.Get<WorkspaceGitChangesReadService>().GetContextStampsAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
        }

        await page.ScanAsync(files: [Changed("src/a.cs"), Changed("src/b.cs")]);

        var html = await page.WhenAsync(h => h.Contains("2 uncommitted files are not shown yet"));
        AssertNotClean(html);
        Assert.DoesNotContain("Reading", html);
        held.SetResult();
        await page.WhenAsync(h => h.Contains("a.cs") && !h.Contains("not shown yet"));
    }

    [Fact]
    public async Task The_first_line_of_a_long_error_is_said_and_all_of_it_is_in_the_title()
    {
        await using var page = await OpenScannedAsync();
        var line = new string('x', 300);

        await page.FailAsync(line + "\nsecond line");

        var html = await page.WhenAsync(h => h.Contains(NotKnown));
        var said = Regex.Match(html, ">([^<]*Could not be read: graymoon-api[^<]*)<").Groups[1].Value;
        Assert.InRange(said.Length, 100, 220);
        Assert.EndsWith("...", said);
        Assert.DoesNotContain("second line", said);
        Assert.Matches("title=\"[^\"]*second line", html);
    }

    /// <summary>The pause begins while the page reads its files, and neither the page nor the bridge has an answer.</summary>
    [Fact]
    public async Task A_pause_that_begins_while_the_page_reads_is_never_called_clean()
    {
        var bridge = new ChangesPageCommitsButtonTests.HeldHistories();
        await using var page = await CreateAsync(o => o.AddInterceptors(bridge));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.OpenListAsync();
        await page.ChooseAsync(feature);
        await page.WhenAsync(h => h.Contains(NoChanges));
        var (heldPage, heldBridge) = (page.Hold(), bridge.Next = page.Hold());
        page.Reads.Answers["GetContextSummariesAsync"] = args => AnswerAsync(args);
        async Task<WorkspaceGitChangesSummariesView> AnswerAsync(object?[] args)
        {
            await heldPage.Task;
            return await page.Get<WorkspaceGitChangesReadService>().GetContextSummariesAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
        }
        var load = page.CallAsync("LoadAsync");

        using var pause = page.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(page.Ctx.WorkspaceId, feature.Value);

        AssertNotClean(await page.WhenAsync(h => h.Contains("Monitoring is paused")));
        heldPage.SetResult();
        await load;
        AssertNotClean(await page.Renderer.HtmlAsync());
        bridge.Next = null;
        heldBridge!.SetResult();
        await page.WhenKnownAsync(s => s.Monitoring == BranchActivityMonitoring.Paused, "the pause");
        AssertNotClean(await page.Renderer.HtmlAsync());
    }

    /// <summary>The bridge opened halfway, and told its state before it failed. That state is old when the person tries again.</summary>
    [Fact]
    public async Task After_try_again_the_state_from_before_the_failure_says_nothing()
    {
        var bridge = new ChangesPageCommitsButtonTests.HeldHistories();
        await using var page = await CreateAsync(o => o.AddInterceptors(bridge));
        await page.ScanAsync();
        page.Histories.Answers["add_UnstoredReadsChanged"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();
        await page.WhenAsync(h => h.Contains(NotKnown));
        await page.StoreCommitsAsync(3);
        await page.WhenKnownAsync(s => s.IsClean, "the state");
        page.Histories.Answers.Remove("add_UnstoredReadsChanged");
        var held = bridge.Next = page.Hold();

        await page.Renderer.ClickAsync("Try again");

        var html = await page.WhenAsync(h => !h.Contains("Try again"));
        AssertNotClean(html);
        Assert.Contains("Reading the uncommitted files", html);
        bridge.Next = null;
        held.SetResult();
        await page.WhenAsync(h => h.Contains(NoChanges));
    }

    /// <summary>Its files stay stored when its folder is gone and it is not cloned any more.</summary>
    [Fact]
    public async Task Files_of_a_repository_without_a_checkout_have_a_line_that_names_it()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.AddRepositoryAsync("second", page.Workspace);
        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceRepositoryId == page.Ctx.WorkspaceRepositoryId).ExecuteDeleteAsync();
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = page.Workspace.Value, WorkspaceRepositoryId = page.Ctx.WorkspaceRepositoryId, SyncStatus = RepoSyncStatus.NotCloned,
            });
            await db.SaveChangesAsync();
        }

        await page.FailAsync("The repository is not on this computer.", GitChangesScanErrorCodes.RepositoryNotFound);
        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains("git-changes-not-known"));
        Assert.Contains("a.cs", html);
        Assert.Contains("No checkout any more, so its files are old: graymoon-api.", html);
        Assert.Contains("1 not known", Summary(html));
    }

    /// <summary>Changes does not list a repository that needs repair, and the bridge counts its files. They will not come, so "not shown yet" is wrong.</summary>
    [Fact]
    public async Task Files_of_a_repository_that_needs_repair_are_not_promised()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, files: [Changed("src/a.cs"), Changed("src/b.cs")]);
        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.NeedsRepair));
        await page.OpenListAsync();

        await page.ChooseAsync(feature);
        await page.WhenKnownAsync(s => s.ContextId == feature.Value && s.UncommittedFiles == 2, "the files");

        var html = await page.WhenAsync(h => h.Contains("needs repair"));
        AssertNotClean(html);
        Assert.DoesNotContain("not shown yet", html);
        Assert.Contains("graymoon-api", html);
    }

    /// <summary>A failed load with no file on the page: what the page has is old.</summary>
    [Fact]
    public async Task Changes_that_could_not_be_loaded_are_not_called_clean()
    {
        await using var page = await OpenScannedAsync();
        await page.WhenAsync(h => h.Contains(NoChanges));
        page.Reads.Answers["GetContextSummariesAsync"] = _ => throw new InvalidOperationException("locked");

        await page.CallAsync("LoadAsync");

        AssertNotClean(await page.Renderer.HtmlAsync());
    }

    /// <summary>The files are still being read, and the history has failed already.</summary>
    [Fact]
    public async Task A_history_that_cannot_be_opened_is_named_while_the_files_are_read()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        var held = page.Hold<WorkspaceGitChangesSummariesView>();
        page.Reads.Answers["GetContextSummariesAsync"] = _ => held.Task;
        page.Remember(_ => "ExplicitWorking");
        var opening = page.OpenAsync();

        var html = await page.WhenAsync(h => h.Contains("Try again"));

        Assert.Contains(">Branch Activity could not be opened.<", html);
        page.Reads.Answers.Remove("GetContextSummariesAsync");
        held.SetException(new InvalidOperationException("locked"));
        await opening;
    }

    /// <summary>A button is not a part of what is spoken.</summary>
    [Fact]
    public async Task The_button_is_outside_the_spoken_text()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();

        var html = await page.WhenAsync(h => h.Contains(NotKnown));

        Assert.Matches("<div role=\"status\"[^>]*>(?:(?!</?button)[\\s\\S])*?" + NotKnown + "(?:(?!<button)[\\s\\S])*?</div>\\s*</div>\\s*<button", html);
    }

    // ---- the record of the map

    /// <summary>The read for the context before is still on its way.</summary>
    [Fact]
    public async Task A_context_change_during_the_read_of_the_record_does_not_keep_the_next_map_away()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync();
        await page.ScanAsync(feature);
        await page.OpenListAsync();
        await page.WhenKnownAsync(s => s.ContextId == page.Workspace.Value, "the Workspace");
        var held = page.Hold();
        page.Browser.Wait = name => name == "grayMoonActivity.host.remembered" ? held.Task : Task.CompletedTask;
        var reads = page.Browser.Count("grayMoonActivity.host.remembered");
        await page.ToggleAsync();
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.remembered") > reads, "the read of the record");
        page.Browser.Wait = _ => Task.CompletedTask;

        await page.ChooseAsync(feature);
        await page.WhenKnownAsync(s => s.ContextId == feature.Value, "the Feature");
        if (ShowsWorking(await page.Renderer.HtmlAsync()))
            await page.ToggleAsync();

        await page.WhenAsync(ShowsActivity);
        held.SetResult();
        await page.WhenAsync(ShowsActivity);
    }
}
