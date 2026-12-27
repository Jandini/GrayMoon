using System.Reflection;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>What still runs when the person leaves a page, or the context it shows.</summary>
public sealed class LeftContextTests
{
    // ---- the page is left: it shares the DbContext with the page that is shown next

    [Theory]
    [InlineData(typeof(WorkspaceActions))]
    [InlineData(typeof(WorkspaceDependencies))]
    [InlineData(typeof(WorkspaceDocuments))]
    [InlineData(typeof(WorkspacePackages))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task A_page_that_was_left_while_a_context_was_looked_up_reads_nothing(Type page) => OnAsync(page, nameof(LeftWhileLookedUpAsync));

    private static async Task LeftWhileLookedUpAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Of<IWorkspaceFeatureContextResolver>(), "GetRequiredAsync");
        var choice = page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature is looked up");
        await page.LeaveAsync();
        page.Sent.Forget();

        held.Release();
        await choice;

        Assert.Empty(page.Sent.Texts);
    }

    [Theory]
    [InlineData(typeof(WorkspaceActions))]
    [InlineData(typeof(WorkspaceDependencies))]
    [InlineData(typeof(WorkspacePackages))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task A_page_that_was_left_during_a_read_reads_nothing_more(Type page) => OnAsync(page, nameof(LeftDuringAReadAsync));

    private static async Task LeftDuringAReadAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.OpenAsync();
        Task? left = null;
        // The first read of a load: the Workspace with its repositories.
        page.Sent.OnSend = text =>
        {
            if (left is not null || !text.Contains("\"Connectors\""))
                return;
            page.Sent.Forget();
            left = page.LeaveAsync();
        };

        await page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await Assert.IsAssignableFrom<Task>(left);

        Assert.Empty(page.Sent.Texts);
    }

    /// <summary>A load that waits for its turn asks before its first read.</summary>
    [Theory]
    [InlineData(typeof(WorkspaceActions))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task A_load_that_waited_while_the_page_was_left_does_not_begin(Type page) => OnAsync(page, nameof(LeftBeforeItsTurnAsync));

    private static async Task LeftBeforeItsTurnAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Of<IWorkspaceCapabilitiesResolver>(), "GetAsync");
        var first = page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature loads");
        var second = page.CallAsync("OnSelectedContextChangedAsync", page.Workspace);
        await page.UntilAsync(() => Equals(page.Field("_selectedContextId"), page.Workspace), "the Workspace waits for its turn");
        await page.LeaveAsync();
        page.Sent.Forget();

        held.Release();
        await Task.WhenAll(first, second);

        Assert.Empty(page.Sent.Texts);
    }

    /// <summary>These reads have a scope of their own in the test, so the page's DbContext does not see them.</summary>
    [Fact]
    public async Task The_Actions_page_that_was_left_during_a_later_read_reads_nothing_more()
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Of<IWorkspaceCapabilitiesResolver>(), "GetAsync");
        var choice = page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature loads");
        await page.LeaveAsync();
        var before = Reads();

        held.Release();
        await choice;

        Assert.Equal(before, Reads());

        int Reads() => page.Of<IWorkspaceCiProvider>().Named("GetPersistedStatusesAsync").Count() + page.Of<IWorkspaceRepositoryLinkListQueryService>().Named("GetAllSnapshotsAsync").Count();
    }

    private static Task OnAsync(Type page, string test) =>
        (Task)typeof(LeftContextTests).GetMethod(test, BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(page).Invoke(null, null)!;

    // ---- the filter

    /// <summary>A link sets the filter. Its address goes when the person chooses another context, and the filter stays, as one that was typed.</summary>
    [Fact]
    public async Task The_filter_of_a_link_to_Actions_stays_in_the_next_context()
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync();
        await page.FollowAsync(null, "repo:web");
        Assert.Equal("repo:web", page.Field("searchTerm"));

        await page.ChooseAsync(page.Feature);
        Assert.Equal("repo:web", page.Field("searchTerm"));

        await page.CallAsync("OnSearchChanged", new ChangeEventArgs { Value = "typed" });
        // Back to the address of the link: it was taken already.
        await page.FollowAsync(null, "repo:web");
        await page.UntilShownAsync(page.Workspace);
        Assert.Equal("typed", page.Field("searchTerm"));

        await page.FollowAsync(null, "repo:api");
        Assert.Equal("repo:api", page.Field("searchTerm"));
    }

    [Fact]
    public async Task The_filter_of_a_link_to_Changes_stays_in_the_next_context()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        await page.ScanAsync(files: ChangesPageFixture.Changed("work.cs"));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, "other", ChangesPageFixture.Changed("work.cs"));
        await page.OpenAsync("repo:graymoon-api");
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");
        Assert.Equal("repo:graymoon-api", page.Field<string>("_filterQuery"));

        await page.ChooseAsync(feature);
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == feature, "the files of the Feature");

        Assert.Equal("repo:graymoon-api", page.Field<string>("_filterQuery"));
    }

    // ---- the folders of the Changes page

    /// <summary>The page was replaced for another context once, and a small one opened expanded.</summary>
    [Fact]
    public async Task What_was_collapsed_in_one_context_is_open_in_the_next_one_and_stays_collapsed_after_a_refresh()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        await page.ScanAsync(files: ChangesPageFixture.Changed("src/work.cs"));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, "other", ChangesPageFixture.Changed("src/work.cs"));
        await page.OpenAsync();
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");
        var keys = page.Field<HashSet<string>>("_collapsedKeys");
        var folder = page.Field<IReadOnlyList<GrayMoon.App.Services.GitChanges.GitChangesTreeRow>>("_rows").Last(row => row.HasChildren);
        await page.CallAsync("ToggleExpandedAsync", folder);
        Assert.Equal([folder.Key], keys);

        await page.CallAsync("LoadAsync");
        Assert.Equal([folder.Key], keys);

        await page.ChooseAsync(feature);
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == feature, "the files of the Feature");
        Assert.Empty(keys);
    }

    /// <summary>A large inventory opens with its repositories collapsed. What a commit leaves of it is small, and small ones open expanded.</summary>
    [Fact]
    public async Task What_was_collapsed_because_there_was_so_much_is_open_when_little_is_left()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        var options = page.Ctx.Resolve<Microsoft.Extensions.Options.IOptions<GrayMoon.Common.Git.GitChangesOptions>>().Value;
        options.FullHydrationMaxEntries = 0;
        await page.ScanAsync(files: ChangesPageFixture.Changed("src/work.cs"));
        await page.OpenAsync();
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");
        Assert.NotEmpty(page.Field<HashSet<string>>("_collapsedKeys"));

        options.FullHydrationMaxEntries = 100;
        await page.CallAsync("LoadAsync");

        Assert.Empty(page.Field<HashSet<string>>("_collapsedKeys"));
        Assert.Contains(page.Field<IReadOnlyList<GrayMoon.App.Services.GitChanges.GitChangesTreeRow>>("_rows"), row => row.FilePath == "src/work.cs");
    }

    /// <summary>The sign that something is searched for stayed on, because only a newer search or an empty filter ended it.</summary>
    [Fact]
    public async Task A_load_that_ends_the_first_search_ends_its_sign_too()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        page.Ctx.Resolve<Microsoft.Extensions.Options.IOptions<GrayMoon.Common.Git.GitChangesOptions>>().Value.FullHydrationMaxEntries = 0;
        await page.ScanAsync(files: ChangesPageFixture.Changed("src/work.cs"));
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");
        var isCancelled = false;
        page.Reads.Answers["SearchEntriesAsync"] = args =>
        {
            page.Reads.Answers.Remove("SearchEntriesAsync");
            var search = new TaskCompletionSource<GrayMoon.App.Services.GitChanges.GitChangesSearchPage>();
            args.OfType<CancellationToken>().Single().Register(() => { isCancelled = true; search.TrySetCanceled(); });
            return search.Task;
        };
        await page.TypeInSearchAsync("work");
        await page.UntilAsync(() => page.Field<bool>("_searchInFlight"), "the search runs");

        await page.CallAsync("LoadAsync");

        Assert.True(isCancelled);
        Assert.False(page.Field<bool>("_searchInFlight"));
        Assert.NotNull(page.Field<object?>("_search"));
    }

    // ---- the tree of the Documents page

    [Fact]
    public async Task A_tree_that_was_being_built_when_the_rows_changed_is_built_again()
    {
        await using var page = await ContextPage<WorkspaceDocuments>.CreateAsync();
        await page.OpenAsync();
        Set("_showTree", true);
        Set("_treeStale", true);

        // The person hides the tree while it is built, and the rows change. All before the build comes back.
        await page.CallAsync("EnsureTreeAsync").WaitAsync(TimeSpan.FromMinutes(1));
        Assert.False((bool)page.Field("_treeStale")!);
        Set("_treeStale", true);
        await page.TurnAsync(call =>
        {
            var building = call("EnsureTreeAsync");
            Set("_showTree", false);
            return Task.WhenAll(building, call("RebuildTreeAsync"));
        });

        Assert.True((bool)page.Field("_treeStale")!);

        void Set(string field, object value) => typeof(WorkspaceDocuments).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page.Instance, value);
    }

    // ---- workflows

    /// <summary>The next context replaced the token, so what was confirmed was not started any more.</summary>
    [Theory]
    [InlineData(null, "Re-ran 40 workflows in Feature other.")]
    [InlineData("Level 2", "Re-ran 40 workflows in Level 2 of Feature other.")]
    public async Task Workflows_that_were_confirmed_are_started_also_when_their_Feature_is_left(string? scope, string message)
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync(page.Feature);
        var row = Assert.Single(page.Rows);
        var github = new TaskCompletionSource();
        var started = 0;
        var run = page.CallAsync("RunBulkAsync", Lines(row, 40), "Re-running", "Re-run all", "Re-ran", scope,
            (Func<GitHubActionEntry, Task>)(_ => { Interlocked.Increment(ref started); return github.Task; }), false);
        await page.UntilAsync(() => started > 0, "the first ones are asked for");
        Assert.InRange(started, 1, 39);

        await page.ChooseAsync(page.Workspace);
        var refreshed = RefreshesOf(page, page.Feature);
        github.SetResult();
        await run;

        Assert.Equal(40, started);
        Assert.Equal(message, Assert.Single(page.Toasts).Message);
        Assert.Equal(refreshed, RefreshesOf(page, page.Feature));
        Assert.False((bool)page.Field("isRerunningAll")!);
    }

    [Fact]
    public async Task Only_the_rows_that_are_shown_are_followed_after_the_wait_for_GitHub()
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync(page.Feature);
        var of = page.Rows.ToList();
        await page.ChooseAsync(page.Workspace);
        var shown = Assert.Single(page.Rows);
        var started = of.Append(shown).Select(row => WorkspaceActions.StartedRun.From(row, Lines(row, 1)[0].Item2)).ToList();

        var followed = (IEnumerable<WorkspaceActions.WorkspaceActionRow>)typeof(WorkspaceActions).GetMethod("RowsToFollow", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, [started])!;

        Assert.Same(shown, Assert.Single(followed));
    }

    /// <summary>The last answer of the context that was left was still on its way, and until then no other loop began.</summary>
    [Fact]
    public async Task Running_workflows_are_polled_in_the_next_context_while_the_last_answer_for_the_former_one_is_on_its_way()
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        var ci = page.Of<IWorkspaceCiProvider>();
        ci.Answers["RefreshStatusesAsync"] = args => Task.FromResult<IReadOnlyList<ActionStatusInfo>?>([new ActionStatusInfo { Status = "running", BranchName = (string)args[3]!, WorkflowId = 1, RunId = 1 }]);
        await page.OpenAsync(page.Feature);
        await page.UntilAsync(IsWaiting, "the running workflow of the Feature is polled");
        var held = page.HoldNext(ci, "RefreshStatusesAsync");
        await page.CallAsync("OnActivityBecameActive");
        await page.UntilAsync(() => held.IsAsked, "GitHub is asked for the Feature");

        await page.ChooseAsync(page.Workspace);
        await page.UntilAsync(() => page.Rows is [{ IsVerified: true }], "the workflows of the Workspace are read");
        held.Release();

        await page.UntilAsync(IsWaiting, "the running workflow of the Workspace is polled");
        var before = RefreshesOf(page, null);
        await page.CallAsync("OnActivityBecameActive");
        await page.UntilAsync(() => RefreshesOf(page, null) > before, "GitHub is asked for the Workspace");

        bool IsWaiting() => page.Field("_autoPollWakeCts") is not null;
    }

    private static int RefreshesOf(ContextPage<WorkspaceActions> page, WorkspaceFeatureContextId? context) =>
        page.Of<IWorkspaceCiProvider>().Named("RefreshStatusesAsync").Count(args => Equals((WorkspaceFeatureContextId?)args[0], context));

    private static List<(WorkspaceActions.WorkspaceActionRow, WorkspaceActions.WorkflowActionLine)> Lines(WorkspaceActions.WorkspaceActionRow row, int count) =>
        [.. Enumerable.Range(1, count).Select(i => (row, new WorkspaceActions.WorkflowActionLine { Action = new ActionStatusInfo { Status = "failed", BranchName = row.CiBranchName, WorkflowId = i, RunId = i } }))];

    // ---- errors of a hook, and a Feature that is gone

    [Fact]
    public async Task The_next_hook_sync_of_a_repository_replaces_what_the_last_one_said_and_nothing_else()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        await page.CallAsync("SetRepositoryError", page.Workspace, page.Ctx.RepositoryId, "Push failed.");
        await HookAsync(page.Workspace, "GitVersion failed.");
        await HookAsync(page.Workspace, "GitVersion failed again.");
        await HookAsync(page.Feature, "The Feature has another one.");
        Assert.Equal("Push failed.\nGitVersion failed again.", page.Errors);

        await HookAsync(page.Workspace, null);
        Assert.Equal("Push failed.", page.Errors);

        await page.SelectAsync(page.Feature);
        Assert.Equal("The Feature has another one.", page.Errors);

        Task HookAsync(WorkspaceFeatureContextId context, string? message) => page.CallAsync("ShowHookError", context, page.Ctx.RepositoryId, message);
    }

    [Fact]
    public async Task Back_to_a_Feature_that_was_removed_shows_the_Workspace_and_takes_the_Feature_out_of_the_address()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        await page.CallAsync("SetRepositoryError", page.Feature, page.Ctx.RepositoryId, "Push failed.");
        await page.SelectAsync(page.Workspace);
        await page.FollowAsync(null);
        await page.RemoveFeatureAsync();
        var address = page.Get<NavigationManager>();
        address.NavigateTo($"/workspaces/1?search=api&context={page.Feature.Value}");

        await page.FollowAsync(page.Feature);

        await page.UntilAsync(() => address.Uri.EndsWith("/workspaces/1?search=api", StringComparison.Ordinal), "the address without the Feature");
        Assert.Equal(page.Workspace, page.Selected);
        Assert.DoesNotContain(page.Feature, page.Field<Dictionary<WorkspaceFeatureContextId, ContextErrors>>("_errors").Keys);
    }
}
