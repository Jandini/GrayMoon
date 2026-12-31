using GrayMoon.App.Components.Modals;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>
/// An action belongs to the context it was clicked in, a load to the context it was started for. Each test changes the
/// context while the page waits for something, which a person does with the selector, with Back, or by removing the Feature.
/// </summary>
public sealed class RepositoriesPageContextTests
{
    private const string Links = "GetAllSnapshotsAsync", Level = "GetRepositoryIdsAtLevelAsync", Plan = "GetUpdatePlanAsync";

    /// <summary>What a person confirmed and what needs no further question: it runs, for the context of the click.</summary>
    private static readonly string[] Confirmed =
        ["CreateBranchesAsync", "CheckoutCommonBranchAcrossWorkspaceAsync", "HandlePrepareWorkspaceAsync", "RestorePackagesAsync", "OnUpdateFilesClickAsync"];

    public static IEnumerable<object[]> ConfirmedActions => Confirmed.Select(a => new object[] { a, Links });

    /// <summary>What goes on with a dialog, or with what the grid shows.</summary>
    public static TheoryData<string, string> OtherActions => new()
    {
        { "OnUpdateClickAsync", Links }, { "OnUpdateClickAsync", Plan },
        { "OnUpdateAndPushClickAsync", Links }, { "OnUpdateAndPushClickAsync", Plan },
        { "OnLevelOnlyUpdateAndPushClickAsync", Links }, { "OnLevelOnlyUpdateAndPushClickAsync", Plan },
        { "ReturnAllToDefaultAsync", Links },
        { "ShowConfirmReturnToDefaultLevel", Links },
        { "ReturnToDefaultForLevelAsync", Level },
        { "OnPullClickAsync", Links },
        { "FetchLevelAsync", Level },
        { "SyncCommitsForLevelAsync", Level },
        { "SyncLevelForLevelAsync", Level },
        { "RestorePackagesLevelAsync", Level },
        { "OnUndoPushClickAsync", Links },
        { "PushBadgeClickCoreAsync", Links },
        { "ShowConfirmUpdateDependenciesAsync", Plan },
        { "ShowBranchModalAsync", Links },
        { "OpenPullRequestDialogForAllRepositoriesAsync", Links },
        { "OpenPullRequestDialogForLevelAsync", Level },
        { "OpenPullRequestDialogForIdsAsync", Links },
        { "OpenMergePullRequestsDialogForLevelCoreAsync", Level },
        { "OpenMergePullRequestsDialogForAllAsync", Links },
        { "OpenMergePullRequestsDialogForIdsAsync", Links },
    };

    /// <summary>One start of each kind: a pull, a push, an update, a sync, and what was confirmed in a dialog.</summary>
    public static IEnumerable<object[]> Starts =>
        ((string[])["CommitSyncAsync", "CommitSyncLevelAsync", "OnPushClickAsync", "StartPushJob", "RunUpdateCoreAsync", "StartUpdateAndPushJob", "SyncAsync", .. Confirmed]).Select(a => new object[] { a });

    /// <summary>Return_to_Default_is_refused_in_a_Feature holds the two that are left out.</summary>
    public static IEnumerable<object[]> ActionsInAFeature => AllActions.Where(a => a[0] is not ("ReturnAllToDefaultAsync" or "ShowConfirmReturnToDefaultLevel"));

    public static IEnumerable<object[]> AllActions => ConfirmedActions.Concat(OtherActions.Select(row => new object[] { row.Data.Item1, row.Data.Item2 }));

    private static object?[] ArgumentsOf(string action, RepositoriesPageFixture page) => action switch
    {
        "CommitSyncAsync" => [page.Ctx.RepositoryId],
        "CommitSyncLevelAsync" => [new List<int> { page.Ctx.RepositoryId }],
        "StartPushJob" => [new HashSet<int> { page.Ctx.RepositoryId }, false, new HashSet<string>()],
        "StartUpdateAndPushJob" => ["Updating...", null, null, true, false],
        "CreateBranchesAsync" => [("next", "main", false, page.Selected)],
        "CheckoutCommonBranchAcrossWorkspaceAsync" => [("main", false, page.Selected)],
        "HandlePrepareWorkspaceAsync" => [new PrepareWorkspaceRequest("next", "main", false, true, true, false, page.Selected)],
        "ShowConfirmReturnToDefaultLevel" => [new List<int> { page.Ctx.RepositoryId }],
        "PushBadgeClickCoreAsync" => [page.Ctx.RepositoryId, "feature/x"],
        "ShowConfirmUpdateDependenciesAsync" => [page.Ctx.RepositoryId, 1],
        "OpenPullRequestDialogForIdsAsync" => [new List<int> { page.Ctx.RepositoryId }],
        "OpenMergePullRequestsDialogForIdsAsync" => [new List<int> { page.Ctx.RepositoryId }, "Repositories"],
        "ReturnToDefaultForLevelAsync" or "FetchLevelAsync" or "SyncCommitsForLevelAsync" or "SyncLevelForLevelAsync" or "RestorePackagesLevelAsync"
            or "OpenPullRequestDialogForLevelAsync" or "OpenMergePullRequestsDialogForLevelCoreAsync" => [null],
        _ => [],
    };

    private static RepositoriesPageFixture.HeldAnswer Hold(RepositoriesPageFixture page, string read) =>
        read == Plan ? page.HoldNext(page.Updates, read) : page.HoldNext(page.Reads, read);

    /// <summary>Clicks, changes the context while the page reads, and lets the page go on.</summary>
    private static async Task ClickAndLeaveAsync(RepositoriesPageFixture page, string action, string read, Func<Task> leave)
    {
        var held = Hold(page, read);
        var clicked = page.CallAsync(action, ArgumentsOf(action, page));
        await page.UntilAsync(() => held.IsAsked, action + " reads");
        await leave();
        held.Release();
        await clicked;
        await page.UntilIdleAsync();
    }

    [Theory]
    [MemberData(nameof(ConfirmedActions))]
    public async Task A_confirmed_action_runs_in_the_context_it_was_clicked_in(string action, string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();

        await ClickAndLeaveAsync(page, action, read, () => page.SelectAsync(page.Feature));

        Assert.NotEmpty(page.Mutations);
        Assert.All(page.Mutations, m => Assert.Equal(page.Workspace, m.Context));
    }

    [Theory]
    [MemberData(nameof(OtherActions))]
    public async Task An_action_whose_context_is_left_changes_nothing_and_says_so(string action, string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();

        await ClickAndLeaveAsync(page, action, read, () => page.SelectAsync(page.Feature));

        Assert.Empty(page.Mutations);
        Assert.Empty(page.Dialogs);
        Assert.Contains("Nothing was started", Assert.Single(page.Toasts.Toasts).Message);
    }

    /// <summary>The same actions with nobody in between: they do what they did.</summary>
    [Theory]
    [MemberData(nameof(AllActions))]
    public async Task An_action_whose_context_stays_goes_on(string action, string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        if (action.StartsWith("OpenPullRequest", StringComparison.Ordinal))
            await page.WithoutWorkspacePullRequestAsync();
        await page.OpenAsync();

        await ClickAndLeaveAsync(page, action, read, () => Task.CompletedTask);
        await page.UntilAsync(() => page.Mutations.Count > 0 || page.Dialogs.Count > 0, action + " goes on");

        Assert.All(page.Mutations, m => Assert.Equal(page.Workspace, m.Context));
        Assert.DoesNotContain(page.Toasts.Toasts, t => t.Message.Contains("Nothing was started"));
    }

    /// <summary>A staging click still runs in the Feature, so its removal waits. A pull that locks the whole Workspace ran then, and the removal deleted what it pulled.</summary>
    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Nothing_starts_in_a_Feature_whose_removal_waits(string action)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        var jobs = page.Get<OperationCoordinator>();
        Assert.True(jobs.TryEnterContextUse(page.Feature, "Staging", out var staging));
        Assert.True(jobs.TryBeginClosing(page.Feature, page.Ctx.WorkspaceId, out var removal));

        await page.CallAsync(action, ArgumentsOf(action, page));
        await page.UntilIdleAsync();

        Assert.Empty(page.Mutations);
        Assert.Equal("This Feature is being removed.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Empty(page.CornerTexts);
        staging.Dispose();
        removal.Dispose();
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Nothing_starts_in_a_Feature_that_was_removed_while_the_page_showed_it(string action)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        await page.RemoveFeatureAsync();

        await page.CallAsync(action, ArgumentsOf(action, page));
        await page.UntilIdleAsync();
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the reason");

        Assert.Empty(page.Mutations);
        Assert.Equal("This Feature was removed, so nothing was changed.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Empty(page.CornerTexts);
    }

    /// <summary>The dialogs show that they merge before the job starts, and only the job ended that.</summary>
    [Theory]
    [InlineData("_mergePrModal", "IsMerging", "refused")]
    [InlineData("_mergePrModal", "IsMerging", "gone")]
    [InlineData("_bulkMergeModal", "IsRunning", "refused")]
    [InlineData("_bulkMergeModal", "IsRunning", "gone")]
    public async Task A_merge_that_was_not_started_leaves_its_dialog_usable(string dialog, string busy, string why)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        if (dialog == "_mergePrModal")
            await page.CallAsync("OpenMergeDialogAsync", page.Field<Dictionary<int, GrayMoon.App.Models.WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId]);
        else
        {
            await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
            await page.UntilAsync(() => page.Dialogs.Contains("_bulkMergeModal"), "the dialog opens");
        }

        if (why == "gone")
            await page.RemoveFeatureAsync();
        else
            Assert.True(page.Get<OperationCoordinator>().TryBeginClosing(page.Feature, page.Ctx.WorkspaceId, out _));
        if (dialog == "_mergePrModal")
            await page.CallAsync("ExecuteMergeAsync", GrayMoon.App.Models.MergeMethod.Squash, false);
        else
        {
            await page.CallAsync("ExecuteBulkMerge");
            await page.CallAsync("OnConfirmModalYesAsync");
        }

        await page.UntilIdleAsync();
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the reason");
        await page.UntilAsync(() => Value(busy) is false && Value("IsVisible") is true, "the dialog is free again");
        Assert.Single(page.Toasts.Toasts);
        Assert.DoesNotContain(page.Mutations, m => m.What.StartsWith("Merge", StringComparison.Ordinal));
        if (dialog == "_bulkMergeModal")
            Assert.DoesNotContain((IEnumerable<BulkMergePrRow>)Value("Rows")!, r => r.Status == BulkMergeRowStatus.Merging);

        object? Value(string name) => page.Field<object>(dialog).GetType().GetProperty(name)!.GetValue(page.Field<object>(dialog));
    }

    /// <summary>The key of a job is the address of the page. An action that waited has none when the page was left.</summary>
    [Theory]
    [MemberData(nameof(AllActions))]
    public async Task An_action_whose_page_is_left_changes_nothing_and_says_so(string action, string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();

        await ClickAndLeaveAsync(page, action, read, page.LeaveAsync);

        Assert.Empty(page.Mutations);
        Assert.Contains("Nothing was started", Assert.Single(page.Toasts.Toasts).Message);
    }

    /// <summary>The analysis of Return to Default runs as a job, and its dialog comes minutes later.</summary>
    /// <summary>The bar stores a choice before the page takes it. The page stored it again, with an empty grid until that was through.</summary>
    [Fact]
    public async Task A_choice_in_the_bar_is_stored_once_and_not_by_the_page()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var chosen = page.Given<EventCallback<WorkspaceFeatureContextId>>(typeof(GrayMoon.App.Components.Shared.WorkspaceRepositoriesHeader), "OnSelectedContextChanged");
        await using (var db = await page.Ctx.Resolve<Microsoft.EntityFrameworkCore.IDbContextFactory<GrayMoon.App.Data.AppDbContext>>().CreateDbContextAsync())
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database,
                "CREATE TRIGGER no_update BEFORE UPDATE ON WorkspaceSelectedFeatureContexts BEGIN SELECT RAISE(ABORT, 'disk is full'); END");

        await page.OnPageAsync(() => chosen.InvokeAsync(page.Feature));

        Assert.Equal(page.Feature, page.Selected);
        Assert.False(page.Field<bool>("isInitialLoading"));
    }

    /// <summary>The grid was emptied before the choice was stored, and the exception ended the tab.</summary>
    [Fact]
    public async Task Back_that_cannot_be_stored_is_said_and_the_page_stays_as_it_is()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        await page.SelectAsync(page.Feature);
        await using (var db = await page.Ctx.Resolve<Microsoft.EntityFrameworkCore.IDbContextFactory<GrayMoon.App.Data.AppDbContext>>().CreateDbContextAsync())
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database,
                "CREATE TRIGGER no_update BEFORE UPDATE ON WorkspaceSelectedFeatureContexts BEGIN SELECT RAISE(ABORT, 'disk is full'); END");
        await page.FollowAsync(page.Feature);
        var address = page.Get<NavigationManager>();
        address.NavigateTo("/workspaces/1");

        await page.FollowAsync(null);
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the failure is said");
        await page.FollowAsync(page.Feature);

        Assert.Equal("Could not switch to the Workspace.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.EndsWith("/workspaces/1?context=" + page.Feature.Value, address.Uri);
        Assert.Equal((page.Feature, "other", false), (page.Selected!.Value, page.Branch, page.Field<bool>("isInitialLoading")));
        Assert.Equal(page.Feature, await page.Get<IWorkspaceSelectedFeatureContextService>().GetSelectedAsync(page.Ctx.WorkspaceId));
    }

    /// <summary>The bar stored a Feature that the page cannot read. It shows the Workspace then, which the bar did not choose.</summary>
    [Fact]
    public async Task The_Workspace_that_is_shown_for_a_Feature_that_cannot_be_read_is_stored()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        var chosen = page.Given<EventCallback<WorkspaceFeatureContextId>>(typeof(GrayMoon.App.Components.Shared.WorkspaceRepositoriesHeader), "OnSelectedContextChanged");
        var stored = page.Get<IWorkspaceSelectedFeatureContextService>();
        await stored.SetSelectedAsync(page.Ctx.WorkspaceId, page.Feature);
        page.Contexts.Answers["GetRequiredAsync"] = _ =>
        {
            page.Contexts.Answers.Remove("GetRequiredAsync");
            return Task.FromException<WorkspaceFeatureContextInfo>(new InvalidOperationException("It cannot be read."));
        };

        await page.OnPageAsync(() => chosen.InvokeAsync(page.Feature));

        Assert.Equal(page.Workspace, page.Selected);
        Assert.Equal(page.Workspace, await stored.GetSelectedAsync(page.Ctx.WorkspaceId));
    }

    [Theory]
    [InlineData("ReturnAllToDefaultAsync")]
    [InlineData("ShowConfirmReturnToDefaultLevel")]
    [InlineData("ReturnToDefaultFromModalAsync")]
    public async Task A_dialog_that_a_job_opens_does_not_come_up_over_another_context(string action)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Syncs, "AnalyzeReturnToDefaultAsync");
        await page.CallAsync(action, action == "ReturnToDefaultFromModalAsync"
            ? [(page.Ctx.RepositoryId, (string?)"graymoon-api", "feature/x", "main", (WorkspaceFeatureContextId?)page.Workspace)]
            : ArgumentsOf(action, page));
        await page.UntilAsync(() => held.IsAsked, "the analysis runs");

        await page.SelectAsync(page.Feature);
        held.Release();
        await page.UntilIdleAsync();

        Assert.DoesNotContain("_returnToDefaultOptionsModal", page.Dialogs);
        Assert.Contains("Nothing was changed", Assert.Single(page.Toasts.Toasts).Message);
    }

    public static TheoryData<string> DialogsOfAContext => new(
        "_confirmModal", "_defaultBranchWarningModal", "_returnToDefaultOptionsModal", "_switchBranchModal", "_updateBranchModal", "_branchModal",
        "_updateModal", "_updateAndPushModal", "_levelOnlyUpdateAndPushModal", "_updateSingleRepoModal", "_customDependenciesModal",
        "_versionFilesCommitModal", "_pushWithDependenciesModal", "_undoPushModal", "_prepareWorkspaceModal", "_newPrModal", "_mergePrModal", "_bulkMergeModal");

    [Theory]
    [MemberData(nameof(DialogsOfAContext))]
    public async Task A_dialog_about_a_context_closes_when_the_page_leaves_it(string dialog)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        await page.ShowDialogAsync(dialog);
        Assert.Equal([dialog], page.Dialogs);

        // The same context again is no change: what is open stays.
        await page.SelectAsync(page.Workspace);
        Assert.Equal([dialog], page.Dialogs);

        await page.SelectAsync(page.Feature);
        Assert.Empty(page.Dialogs);
    }

    /// <summary>Every dialog of the page is either in the list above or about the whole Workspace.</summary>
    [Fact]
    public void No_dialog_of_the_page_is_forgotten() =>
        Assert.Equal(
            DialogsOfAContext.Select(row => row.Data).Concat(["_operationErrorModal", "_repositoriesModal"]).Order(),
            typeof(GrayMoon.App.Components.Pages.WorkspaceRepositories).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Where(f => f.Name.EndsWith("Modal", StringComparison.Ordinal) && f.FieldType.GetProperty("IsVisible") is not null).Select(f => f.Name).Order());

    // ---- merging

    [Fact]
    public async Task A_bulk_merge_that_failed_after_its_context_was_left_says_so_and_opens_nothing()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        page.PullRequests.Answers["MergeManyAsync"] = args => Task.FromResult<IReadOnlyList<MergePullRequestResult>>(
            [new() { RepositoryId = page.Ctx.RepositoryId, PrNumber = RepositoriesPageFixture.WorkspacePullRequest, Success = false, ErrorMessage = "The branch is protected." }]);
        await page.OpenAsync();
        await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
        await page.UntilAsync(() => page.Dialogs.Contains("_bulkMergeModal"), "the dialog opens");
        var held = page.HoldNext(page.PullRequests, "MergeManyAsync");
        await page.CallAsync("ExecuteBulkMerge");
        await page.CallAsync("OnConfirmModalYesAsync");
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        await page.SelectAsync(page.Feature);
        await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
        await page.UntilAsync(() => page.Dialogs.Contains("_bulkMergeModal"), "the dialog of the Feature opens");
        held.Release();
        await page.UntilIdleAsync();
        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");

        Assert.Contains("graymoon-api: not merged (The branch is protected).", Assert.Single(page.CornerTexts));
        // The dialog of the Feature is about its own pull request and has not run.
        Assert.Contains("_bulkMergeModal", page.Dialogs);
        var dialog = page.Field<object>("_bulkMergeModal");
        Assert.False((bool)dialog.GetType().GetProperty("HasRun")!.GetValue(dialog)!);
        var row = Assert.Single((IEnumerable<GrayMoon.App.Components.Modals.BulkMergePrRow>)dialog.GetType().GetProperty("Rows")!.GetValue(dialog)!);
        Assert.Equal((RepositoriesPageFixture.FeaturePullRequest, (string?)null), (row.PrNumber, row.ErrorMessage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_merge_that_failed_is_said_in_its_dialog_or_when_that_is_gone_as_a_message(bool isLeft)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        page.PullRequests.Answers["MergeAsync"] = _ => Task.FromResult(new GrayMoon.App.Models.MergeResult(false, "The branch is protected."));
        await page.OpenAsync();
        var held = page.HoldNext(page.PullRequests, "MergeAsync");
        await page.CallAsync("OpenMergeDialogAsync", page.Field<Dictionary<int, GrayMoon.App.Models.WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId]);
        await page.CallAsync("ExecuteMergeAsync", GrayMoon.App.Models.MergeMethod.Squash, false);
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        if (isLeft)
            await page.SelectAsync(page.Feature);
        held.Release();
        await page.UntilIdleAsync();

        if (isLeft)
        {
            await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");
            Assert.Equal("Pull request #7 was not merged graymoon-api: The branch is protected.", Assert.Single(page.CornerTexts));
        }

        var dialog = page.Field<object>("_mergePrModal");
        await page.UntilAsync(() => Equals(page.Field<object>("_mergePrModal").GetType().GetProperty("IsMerging")!.GetValue(page.Field<object>("_mergePrModal")), false), "the dialog is free again");
        dialog = page.Field<object>("_mergePrModal");
        Assert.Equal(isLeft ? null : "The branch is protected.", dialog.GetType().GetProperty("ErrorMessage")!.GetValue(dialog));
        Assert.Equal(isLeft ? [] : ["_mergePrModal"], page.Dialogs);
    }

    /// <summary>
    /// The page locks the Workspace for a moment when it opens, and starts nothing meanwhile. A test that acted in that
    /// moment waited for something that never came.
    /// </summary>
    [Fact]
    public async Task The_page_of_a_test_is_open_when_its_reconcile_has_ended()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        var held = page.HoldReconcile();

        var opened = page.OpenAsync();
        await page.UntilAsync(() => held.IsAsked && page.Field<bool>("hasLoadedOnce") && !page.Field<bool>("isInitialLoading"), "the grid is there, and the reconcile runs");
        await page.OnPageAsync(() => Task.CompletedTask);
        Assert.False(opened.IsCompleted);

        held.Release();
        await opened;
        Assert.False(page.Reconcile.IsLocked(page.Ctx.WorkspaceId));
    }

    /// <summary>The list of another context can show the same repository, with a pull request of its own.</summary>
    [Fact]
    public async Task A_merge_marks_no_row_in_the_list_of_another_context()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        page.PullRequests.Answers["MergeAsync"] = _ => Task.FromResult(new GrayMoon.App.Models.MergeResult(true, null));
        await page.OpenAsync();
        var held = page.HoldNext(page.PullRequests, "MergeAsync");
        await page.CallAsync("OpenMergeDialogAsync", page.Field<Dictionary<int, GrayMoon.App.Models.WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId]);
        await page.CallAsync("ExecuteMergeAsync", GrayMoon.App.Models.MergeMethod.Squash, false);
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked");

        await page.SelectAsync(page.Feature);
        var row = new GrayMoon.App.Components.Modals.BulkMergePrRow { RepositoryId = page.Ctx.RepositoryId, RepositoryName = "graymoon-api", PrNumber = RepositoriesPageFixture.FeaturePullRequest, Status = GrayMoon.App.Components.Modals.BulkMergeRowStatus.Ready };
        await page.OnPageAsync(() =>
        {
            var field = typeof(GrayMoon.App.Components.Pages.WorkspaceRepositories).GetField("_bulkMergeModal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var list = Activator.CreateInstance(field.FieldType)!;
            foreach (var (name, value) in new (string, object)[] { ("IsVisible", true), ("ContextId", page.Feature), ("DrillInRepositoryId", page.Ctx.RepositoryId), ("Rows", new List<GrayMoon.App.Components.Modals.BulkMergePrRow> { row }) })
                field.FieldType.GetProperty(name)!.SetValue(list, value);
            field.SetValue(page.Page, list);
            return Task.CompletedTask;
        });
        held.Release();
        await page.UntilIdleAsync();
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the merge is said");

        Assert.Equal(GrayMoon.App.Components.Modals.BulkMergeRowStatus.Ready, row.Status);
    }

    // ---- loads

    [Theory]
    [InlineData("GetHeaderStateAsync")]
    [InlineData("CountAsync")]
    [InlineData("GetByIdsAsync")]
    public async Task Rows_that_were_read_again_for_the_context_that_was_left_are_dropped(string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Reads, read);
        var refresh = page.CallAsync("RefreshVisibleRowsAsync");
        await page.UntilAsync(() => held.IsAsked, "the rows are read again");

        await page.SelectAsync(page.Feature);
        var header = page.Field<WorkspaceRepositoryHeaderStateDto>("_headerState");
        held.Release();
        await refresh;

        Assert.Equal("other", page.Branch);
        Assert.Same(header, page.Field<WorkspaceRepositoryHeaderStateDto>("_headerState"));
    }

    [Fact]
    public async Task Rows_that_are_read_again_are_shown_when_the_context_stays()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        Assert.Equal("feature/x", page.Branch);
        await page.CheckOutInWorkspaceAsync("elsewhere");

        await page.CallAsync("RefreshVisibleRowsAsync");

        Assert.Equal("elsewhere", page.Branch);
    }

    [Theory]
    [InlineData("ReadRowAgainAsync")]
    [InlineData("TryGetLinkAsync")]
    public async Task A_row_that_was_read_for_the_context_that_was_left_is_not_put_in_the_grid(string method)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        if (method == "TryGetLinkAsync")
            await page.OnPageAsync(() =>
            {
                page.Field<Dictionary<int, GrayMoon.App.Models.WorkspaceRepositoryLink>>("_linkByRepoId").Clear();
                return Task.CompletedTask;
            });
        var held = page.HoldNext(page.Reads, "GetSnapshotAsync");
        var reading = page.CallAsync(method, page.Ctx.RepositoryId);
        await page.UntilAsync(() => held.IsAsked, "the row is read");

        await page.SelectAsync(page.Feature);
        held.Release();
        await reading;

        Assert.Equal("other", page.Branch);
    }

    /// <summary>The first load of the page waits, the person chooses a Feature: the old load neither shows its rows nor ends "loading".</summary>
    [Theory]
    [InlineData("GetHeaderStateAsync")]
    [InlineData("GetIndexAsync")]
    [InlineData("GetByIdsAsync")]
    public async Task A_load_of_the_context_that_was_left_shows_nothing_and_does_not_end_the_loading(string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var old = page.HoldNext(page.Reads, read);
        var oldLoad = page.CallAsync("LoadWorkspaceAsync");
        await page.UntilAsync(() => old.IsAsked, "the old load reads");
        // The turn after the old load: what it left behind is seen before the load of the Feature begins.
        var gate = page.Field<SemaphoreSlim>("_reloadGate");
        var turn = gate.WaitAsync();
        var chosen = page.SelectAsync(page.Feature);
        await page.UntilAsync(() => page.Selected == page.Feature, "the Feature is chosen");
        old.Release();
        await oldLoad;
        await turn;

        Assert.True(page.Field<bool>("isInitialLoading"));
        Assert.Null(page.Branch);
        if (read != "GetByIdsAsync")
            Assert.Empty(page.Field<System.Collections.IEnumerable>("_slots"));

        gate.Release();
        await chosen;
        Assert.False(page.Field<bool>("isInitialLoading"));
        Assert.Equal("other", page.Branch);
    }

    // ---- which context

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_context_that_was_chosen_last_wins(bool withTheAddress)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Contexts, "GetRequiredAsync");
        var first = page.SelectAsync(page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature is looked up");

        if (withTheAddress)
        {
            // Forward to the Feature and Back to the Workspace, which is still shown.
            await page.FollowAsync(page.Feature);
            await page.FollowAsync(null);
        }
        else
            await page.SelectAsync(page.Workspace);
        held.Release();
        await first;

        Assert.Equal((page.Workspace, "feature/x", false), (page.Selected!.Value, page.Branch, page.Field<bool>("isInitialLoading")));
    }

    [Fact]
    public async Task A_Feature_that_is_gone_when_it_is_chosen_shows_the_Workspace_and_says_so_once()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        await page.RemoveFeatureAsync();

        await page.CallAsync("OnFeatureStatusChangedAsync");

        Assert.Equal((page.Workspace, "feature/x"), (page.Selected!.Value, page.Branch));

        await page.SelectAsync(page.Feature);

        Assert.Equal((page.Workspace, "feature/x"), (page.Selected!.Value, page.Branch));
        Assert.Contains("no longer exists", Assert.Single(page.Toasts.Toasts).Message);
    }

    [Theory]
    [MemberData(nameof(ActionsInAFeature))]
    public async Task An_action_whose_Feature_is_removed_never_reaches_the_Workspace(string action, string read)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        await ClickAndLeaveAsync(page, action, read, async () =>
        {
            await page.RemoveFeatureAsync();
            await page.SelectAsync(page.Workspace);
        });

        Assert.DoesNotContain(page.Mutations, m => m.Context == page.Workspace);
        Assert.Empty(page.Dialogs);
    }

    /// <summary>
    /// With two quick Backs one load begins while the other still reads its header. Through the DbContext of the tab the
    /// second read is refused, and the tab can stay broken.
    /// </summary>
    [Fact]
    public async Task A_change_of_context_reads_the_header_beside_the_DbContext_of_the_tab()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        using var sent = new SentCommands(page.Get<AppDbContext>());
        await page.OpenAsync();

        await page.FollowAsync(page.Feature);
        await page.UntilAsync(() => page.Branch == "other", "the Feature is shown");

        Assert.DoesNotContain(sent.Texts, text => text.Contains("FROM \"Workspaces\"", StringComparison.Ordinal));
    }

    /// <summary>Return to Default is refused in a Feature before it reads anything, so nothing can go wrong while it reads.</summary>
    [Theory]
    [InlineData("ReturnAllToDefaultAsync")]
    [InlineData("ShowConfirmReturnToDefaultLevel")]
    public async Task Return_to_Default_is_refused_in_a_Feature(string action)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);

        await page.CallAsync(action, ArgumentsOf(action, page));

        Assert.Contains("Return to Default is Workspace-only", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Empty(page.Mutations);
        Assert.Empty(page.Syncs.Named("AnalyzeReturnToDefaultAsync"));
        Assert.Empty(page.Dialogs);
    }
}
