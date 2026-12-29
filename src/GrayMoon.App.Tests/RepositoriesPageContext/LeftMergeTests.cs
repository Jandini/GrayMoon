using System.Reflection;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>Merges, closings and titles the person confirmed before going somewhere else: what failed is said there too.</summary>
public sealed class LeftMergeTests
{
    [Theory]
    [InlineData("ExecuteMergeAsync", "MergeAsync", "Pull request #7 was not merged", true)]
    [InlineData("ExecuteMergeAsync", "MergeAsync", "Pull request #7 was not merged", false)]
    [InlineData("ExecuteClosePullRequestAsync", "CloseAsync", "Pull request #7 was not closed", true)]
    [InlineData("ExecuteClosePullRequestAsync", "CloseAsync", "Pull request #7 was not closed", false)]
    [InlineData("HandleMergeDialogTitleChangedAsync", "UpdateTitleAsync", "The title of pull request #7 was not changed", true)]
    [InlineData("HandleMergeDialogTitleChangedAsync", "UpdateTitleAsync", "The title of pull request #7 was not changed", false)]
    public async Task What_failed_after_the_page_or_the_context_was_left_stays_in_the_corner(string click, string operation, string title, bool isPageLeft)
    {
        await using var page = await OpenAsync();
        page.PullRequests.Answers[operation] = _ => Task.FromResult(new MergeResult(false, "The branch is protected."));
        var held = page.HoldNext(page.PullRequests, operation);
        var clicked = page.CallAsync(click, click switch { "ExecuteMergeAsync" => [MergeMethod.Squash, false], "ExecuteClosePullRequestAsync" => [], _ => ["Better"] });
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        await GoAsync(page, isPageLeft);
        held.Release();
        await clicked;
        await page.UntilIdleAsync();

        await page.UntilAsync(() => page.Get<MessageCornerService>().Results.Count > 0, "the failure is said");
        var said = Assert.Single(page.Get<MessageCornerService>().Results);
        Assert.Equal((title, "graymoon-api: The branch is protected."), (said.Title, said.Lines.Single().ToString()));
        Assert.EndsWith("Workspace " + page.Field<Workspace?>("workspace")!.Name, said.Text);
        Assert.Empty(page.Toasts.Toasts);
    }

    /// <summary>
    /// Without its context the merge of a Feature was judged as one of the main checkouts, so a Feature with a repository
    /// that needs repair could merge a single pull request.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_merge_is_asked_for_in_the_context_it_was_confirmed_in(bool isInFeature)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var context = isInFeature ? page.Feature : await page.Ctx.GetSpecialContextIdAsync();
        if (isInFeature)
            await page.SelectAsync(page.Feature);
        await page.CallAsync("OpenMergeDialogAsync", page.Field<Dictionary<int, WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId]);
        page.PullRequests.Answers["MergeAsync"] = _ => Task.FromResult(new MergeResult(true, null));

        await page.CallAsync("ExecuteMergeAsync", MergeMethod.Squash, false);
        await page.UntilIdleAsync();

        Assert.Equal([context], Assert.Single(page.PullRequests.Named("MergeAsync")).OfType<WorkspaceFeatureContextId>());
    }

    [Theory]
    [InlineData("ExecuteMergeAsync", "MergeAsync")]
    [InlineData("ExecuteClosePullRequestAsync", "CloseAsync")]
    public async Task What_worked_after_the_page_was_left_says_nothing(string click, string operation)
    {
        await using var page = await OpenAsync();
        page.PullRequests.Answers[operation] = _ => Task.FromResult(new MergeResult(true, null));
        var held = page.HoldNext(page.PullRequests, operation);
        var clicked = page.CallAsync(click, click == "ExecuteMergeAsync" ? [MergeMethod.Squash, false] : []);
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        await page.LeaveAsync();
        held.Release();
        await clicked;
        await page.UntilIdleAsync();

        Assert.Empty(page.CornerTexts);
        Assert.Empty(page.Toasts.Toasts);
    }

    /// <summary>"Merge and then sync to the default branch" was confirmed as one; leaving the page dropped the second half.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_return_to_the_default_branch_follows_the_merge_also_when_the_page_or_the_context_was_left(bool isPageLeft)
    {
        await using var page = await OpenAsync();
        page.PullRequests.Answers["MergeAsync"] = _ => Task.FromResult(new MergeResult(true, null));
        page.Syncs.Answers["ReturnToDefaultAsync"] = _ => Task.FromResult(new UnattendedReturnToDefaultResult(false, "It has uncommitted changes."));
        var held = page.HoldNext(page.PullRequests, "MergeAsync");
        await page.CallAsync("ExecuteMergeAsync", MergeMethod.Squash, true);
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        await GoAsync(page, isPageLeft);
        held.Release();
        await page.UntilIdleAsync();

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");
        Assert.Single(page.Syncs.Named("ReturnToDefaultAsync"));
        Assert.Equal("Repository was not returned to the default branch graymoon-api: It has uncommitted changes.", Assert.Single(page.CornerTexts));
    }

    /// <summary>The rows of the list were not written any more, so nothing knew that a merge had failed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_failures_of_a_list_stay_in_the_corner_when_the_page_was_left(bool isRefused)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
        await page.UntilAsync(() => Rows().Any(row => row.Status == BulkMergeRowStatus.Ready), "the list is ready");
        var held = new RepositoriesPageFixture.HeldAnswer();
        page.PullRequests.Answers["MergeManyAsync"] = _ => MergeAsync();
        await page.CallAsync("ExecuteBulkMerge");
        await page.CallAsync("OnConfirmModalYesAsync");
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        await page.LeaveAsync();
        held.Release();
        await page.UntilIdleAsync();

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");
        var said = Assert.Single(page.Get<MessageCornerService>().Results);
        Assert.Equal(("Bulk merge finished with failures", "Workspace " + page.Field<Workspace?>("workspace")!.Name), (said.Title, said.Text));
        Assert.Contains("graymoon-api: not merged (The branch is protected).", said.Lines.Single().ToString());

        async Task<IReadOnlyList<MergePullRequestResult>> MergeAsync()
        {
            held.Take();
            await held.Released;
            return isRefused
                ? [new MergePullRequestResult { RepositoryId = page.Ctx.RepositoryId, PrNumber = 7, Success = false, ErrorMessage = "The branch is protected." }]
                : throw new HttpRequestException("The branch is protected.");
        }

        List<BulkMergePrRow> Rows() => (List<BulkMergePrRow>)page.Field<object>("_bulkMergeModal").GetType().GetProperty("Rows")!.GetValue(page.Field<object>("_bulkMergeModal"))!;
    }

    /// <summary>One repository was not returned, and of another one a branch is still there. The second was dropped.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_warnings_of_a_list_are_said_with_its_failures(bool isOneRefused)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
        await page.UntilAsync(() => Rows().Any(row => row.Status == BulkMergeRowStatus.Ready), "the list is ready");
        var row = Rows().Single(r => r.Status == BulkMergeRowStatus.Ready);
        row.Status = BulkMergeRowStatus.ReturnFailed;
        var held = new RepositoriesPageFixture.HeldAnswer();
        page.Syncs.Answers["ReturnToDefaultBatchAsync"] = _ => ReturnAsync();
        await page.CallAsync("RetryBulkMergeRow", row);
        await page.UntilAsync(() => held.IsAsked, "the return runs");

        await page.SelectAsync(page.Feature);
        held.Release();
        await page.UntilIdleAsync();

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "it is said");
        var said = Assert.Single(page.Get<MessageCornerService>().Results);
        Assert.Equal(isOneRefused ? MessageSeverity.Error : MessageSeverity.Warning, said.Severity);
        Assert.Contains("graymoon-web: the branch is still there.", said.Lines.Select(l => l.ToString()));
        Assert.Equal(isOneRefused, said.Lines.Any(l => l.ToString().Contains("not returned to default")));

        async Task<UnattendedReturnToDefaultBatchResult> ReturnAsync()
        {
            held.Take();
            await held.Released;
            return new UnattendedReturnToDefaultBatchResult(
            [
                new(page.Ctx.RepositoryId, !isOneRefused, isOneRefused ? "It has uncommitted changes." : null, isOneRefused ? UnattendedReturnFailureStage.Execution : UnattendedReturnFailureStage.None, true, !isOneRefused),
                new(999, true, null, UnattendedReturnFailureStage.None, true, true) { Warning = "graymoon-web: the branch is still there." },
            ], true, true, null);
        }

        List<BulkMergePrRow> Rows() => (List<BulkMergePrRow>)page.Field<object>("_bulkMergeModal").GetType().GetProperty("Rows")!.GetValue(page.Field<object>("_bulkMergeModal"))!;
    }

    /// <summary>A repository has the same id in every context, so the list of another one took the closing as its own.</summary>
    [Fact]
    public async Task A_closed_pull_request_changes_no_list_of_another_context()
    {
        await using var page = await OpenAsync();
        page.PullRequests.Answers["CloseAsync"] = _ => Task.FromResult(new MergeResult(true, null));
        var held = page.HoldNext(page.PullRequests, "CloseAsync");
        var clicked = page.CallAsync("ExecuteClosePullRequestAsync");
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");
        await page.SelectAsync(page.Feature);
        await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
        var list = page.Field<object>("_bulkMergeModal");
        var openRow = list.GetType().GetProperty("DrillInRepositoryId")!;
        openRow.SetValue(list, page.Ctx.RepositoryId);

        held.Release();
        await clicked;

        Assert.Equal(page.Ctx.RepositoryId, openRow.GetValue(list));
        Assert.DoesNotContain((List<BulkMergePrRow>)list.GetType().GetProperty("Rows")!.GetValue(list)!, row => row.Status == BulkMergeRowStatus.Skipped);
    }

    private static async Task<RepositoriesPageFixture> OpenAsync()
    {
        var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        await page.CallAsync("OpenMergeDialogAsync", page.Field<Dictionary<int, WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId]);
        return page;
    }

    private static Task GoAsync(RepositoriesPageFixture page, bool isPageLeft) => isPageLeft ? page.LeaveAsync() : page.SelectAsync(page.Feature);
}
