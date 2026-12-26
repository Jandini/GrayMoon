using System.Reflection;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Components;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Documents;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchActivity;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using RouteData = Microsoft.AspNetCore.Components.RouteData;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>The Versions, Projects and Actions pages while the person chooses another context: a click and a load belong to the context they began in.</summary>
public sealed class ContextPageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Version_files_are_updated_in_the_context_of_the_click(bool failed)
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        var files = page.Of<IWorkspaceFileOperations>();
        files.Answers["UpdateVersionsAsync"] = _ => Task.FromResult(new WorkspaceFileVersionUpdateResult(1, 0, failed ? "The file is locked." : null, []));
        await page.OpenAsync(page.Feature);
        var held = page.HoldNext(page.Of<IWorkspaceManifestService>(), "CheckVersionFilesAsync");
        var update = page.CallAsync("UpdateVersionsAsync");
        await page.UntilAsync(() => held.IsAsked, "the definition is compared");

        await page.CallAsync("OnSelectedContextChangedAsync", page.Workspace);
        held.Release();
        await update;

        Assert.Equal(page.Feature, Assert.Single(files.Named("UpdateVersionsAsync"))[1]);
        // About files that are not on the page any more.
        Assert.Null(page.Field("errorMessage"));
        Assert.Contains(failed ? "The file is locked." : "Versions updated", Assert.Single(page.Toasts).Message);
    }

    [Fact]
    public async Task An_update_that_goes_on_after_its_context_was_left_takes_no_error_of_the_next_one_away()
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        page.Of<IWorkspaceFileOperations>().Answers["UpdateVersionsAsync"] = _ => Task.FromResult(new WorkspaceFileVersionUpdateResult(0, 0, "The file is locked.", []));
        await page.OpenAsync(page.Feature);
        var held = page.HoldNext(page.Of<IWorkspaceManifestService>(), "CheckVersionFilesAsync");
        var update = page.CallAsync("UpdateVersionsAsync");
        await page.UntilAsync(() => held.IsAsked, "the definition is compared");
        await page.CallAsync("OnSelectedContextChangedAsync", page.Workspace);
        await page.CallAsync("ShowFailure", page.Generation, "The Workspace has another one.");

        held.Release();
        await update;

        Assert.Equal("The Workspace has another one.", page.Field("errorMessage"));
    }

    /// <summary>The pattern stayed in graymoon.json, because the page looked for it in what it shows by then.</summary>
    [Fact]
    public async Task A_removed_file_takes_its_pattern_out_of_the_definition_also_when_the_page_loaded_meanwhile()
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        page.Of<IWorkspaceManifestService>().Answers["WriteVersionFilesAsync"] = _ => Task.FromResult(OperationResult.Ok());
        await page.OpenAsync(page.Feature);
        var file = new WorkspaceFileDto { FileId = 7, FileName = "version.txt", FilePath = "version.txt" };
        ((Dictionary<int, string>)page.Field("fileVersionConfigs")!).Add(7, "{api}");
        var held = page.HoldNext(page.Of<IWorkspaceManifestService>(), "CheckVersionFilesAsync");
        var remove = page.CallAsync("RemoveFileAsync", file);
        await page.UntilAsync(() => held.IsAsked, "the definition is compared");
        await page.CallAsync("OnSelectedContextChangedAsync", page.Workspace);
        Assert.Empty((Dictionary<int, string>)page.Field("fileVersionConfigs")!);

        held.Release();
        await remove;

        Assert.Single(page.Of<IWorkspaceManifestService>().Named("WriteVersionFilesAsync"));
    }

    [Fact]
    public async Task A_failed_update_of_the_version_files_on_the_page_is_said_above_them()
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        page.Of<IWorkspaceFileOperations>().Answers["UpdateVersionsAsync"] = _ => Task.FromResult(new WorkspaceFileVersionUpdateResult(0, 0, "The file is locked.", []));
        await page.OpenAsync(page.Feature);

        await page.CallAsync("UpdateVersionsAsync");

        Assert.Equal("The file is locked.", page.Field("errorMessage"));
        Assert.Empty(page.Toasts);
    }

    [Fact]
    public async Task Projects_that_were_read_for_the_context_that_was_left_are_not_shown()
    {
        await using var page = await ContextPage<WorkspaceProjects>.CreateAsync();
        var projects = page.Of<IWorkspaceProjectListQueryService>();
        projects.Answers["CountAsync"] = args => Task.FromResult(((WorkspaceProjectListFilter)args[0]!).WorkspaceFeatureContextId == page.Feature.Value ? 2 : 1);
        await page.OpenAsync();
        var old = page.HoldNext(projects, "CountAsync");
        var search = page.CallAsync("OnSearchTermChangedAsync", "x");
        await page.UntilAsync(() => old.IsAsked, "the projects are counted");

        await page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        Assert.Equal(2, page.Field("totalCount"));
        old.Release();
        await search;

        Assert.Equal(2, page.Field("totalCount"));
    }

    [Fact]
    public async Task Links_that_were_read_for_the_context_that_was_left_do_not_change_the_rows_of_the_Actions_page()
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync();
        Assert.Equal("feature/x", Assert.Single(page.Rows).Link.BranchName);
        var held = page.HoldNext(page.Of<IWorkspaceRepositoryLinkListQueryService>(), "GetAllSnapshotsAsync");
        var refresh = page.CallAsync("RefreshFromSyncAsync");
        await page.UntilAsync(() => held.IsAsked, "the links are read again");

        await page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        held.Release();
        await refresh;

        var row = Assert.Single(page.Rows);
        Assert.Equal(("other", "other"), (row.Link.BranchName, row.CiBranchName));
    }

    /// <summary>The result is stored for a context, so a row that waited for its turn asks for its own and not for the one that is shown.</summary>
    [Fact]
    public async Task A_row_of_the_Actions_page_is_refreshed_for_the_context_it_was_loaded_for()
    {
        await using var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync();
        var row = Assert.Single(page.Rows);
        using var turn = new SemaphoreSlim(0);
        var refresh = page.CallAsync("RefreshRowThrottledAsync", row, turn, CancellationToken.None);

        await page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        turn.Release();
        await refresh;

        var asked = page.Of<IWorkspaceCiProvider>().Named("RefreshStatusesAsync").Select(a => ((WorkspaceFeatureContextId?)a[0], (string)a[3]!)).Distinct().ToList();
        Assert.Contains((null, "feature/x"), asked);
        Assert.DoesNotContain((page.Feature, "feature/x"), asked);
    }

    [Fact]
    public Task The_context_chosen_last_wins_on_Versions() => TheLastChoiceWinsAsync<WorkspaceVersions>();

    [Fact]
    public Task The_context_chosen_last_wins_on_Actions() => TheLastChoiceWinsAsync<WorkspaceActions>();

    private static async Task TheLastChoiceWinsAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Of<IWorkspaceFeatureContextResolver>(), "GetRequiredAsync");
        var first = page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature is looked up");

        await page.CallAsync("OnSelectedContextChangedAsync", page.Workspace);
        held.Release();
        await first;

        Assert.Equal(page.Workspace, page.Field("_selectedContextId"));
    }

    /// <summary>
    /// The page opens the stored Feature and adds it to its address. Until the new address reaches the page it still has the old
    /// one, without a context: that is no choice of the Workspace.
    /// </summary>
    [Theory]
    [InlineData(typeof(WorkspaceActions))]
    [InlineData(typeof(WorkspaceDependencies))]
    [InlineData(typeof(WorkspaceDocuments))]
    [InlineData(typeof(WorkspacePackages))]
    [InlineData(typeof(WorkspaceProjects))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task A_page_opened_without_a_context_keeps_the_stored_Feature(Type page) =>
        (Task)GetType().GetMethod(nameof(KeepsTheStoredFeatureAsync), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(page).Invoke(null, null)!;

    private static async Task KeepsTheStoredFeatureAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.StoreSelectionAsync(page.Feature);
        await page.OpenAsync();

        await page.CallAsync("OnParametersSetAsync");

        Assert.Equal(page.Feature, page.Field("_selectedContextId"));
        Assert.Equal(page.Feature, await page.StoredSelectionAsync());

        // The new address comes, and then the person goes back to one without a context.
        await page.FollowAsync(page.Feature);
        await page.UntilShownAsync(page.Feature);
        await page.FollowAsync(null);
        await page.UntilShownAsync(page.Workspace);
        Assert.Equal(1, page.Instances);
    }

    /// <summary>A page that was replaced loaded the context twice, and what was clicked or typed meanwhile was gone.</summary>
    [Theory]
    [InlineData(typeof(WorkspaceActions))]
    [InlineData(typeof(WorkspaceDependencies))]
    [InlineData(typeof(WorkspaceDocuments))]
    [InlineData(typeof(WorkspacePackages))]
    [InlineData(typeof(WorkspaceProjects))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task A_page_stays_when_another_context_is_chosen(Type page) =>
        (Task)GetType().GetMethod(nameof(StaysAsync), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(page).Invoke(null, null)!;

    private static async Task StaysAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.OpenAsync();

        await page.ChooseAsync(page.Feature);
        await page.UntilShownAsync(page.Feature);
        await page.ChooseAsync(page.Workspace);
        await page.UntilShownAsync(page.Workspace);

        Assert.Equal(1, page.Instances);
    }

    /// <summary>The definition is compared before a pattern is stored, and that asks the Worker.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_pattern_is_stored_for_the_file_it_was_written_for(bool isLeft)
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        var (a, b) = (await page.AddFileAsync("a.txt"), await page.AddFileAsync("b.txt"));
        await page.OpenAsync();
        await page.CallAsync("OpenVersionConfigModal", a);
        var held = page.HoldNext(page.Of<IWorkspaceManifestService>(), "CheckVersionFilesAsync");
        var save = page.CallAsync("OnVersionPatternSaved", "of a {version}");
        await page.UntilAsync(() => held.IsAsked, "the definition is compared");

        if (isLeft)
            await page.ChooseAsync(page.Feature);
        else
            await page.CallAsync("CloseVersionConfigModal");
        await page.CallAsync("OpenVersionConfigModal", b);
        held.Release();
        await save;

        Assert.Empty(await page.PatternsAsync());
        // The dialog of the other file is still open, and a context that was left is said.
        Assert.True((bool)page.Field("showVersionConfigModal")!);
        Assert.Equal(isLeft ? 1 : 0, page.Toasts.Count);
    }

    [Fact]
    public async Task A_version_pattern_is_stored()
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        var a = await page.AddFileAsync("a.txt");
        await page.OpenAsync();
        await page.CallAsync("OpenVersionConfigModal", a);
        await page.CallAsync("OnVersionPatternSaved", "of a");
        Assert.Equal([(a.FileId, "of a")], await page.PatternsAsync());
        Assert.False((bool)page.Field("showVersionConfigModal")!);
    }

    /// <summary>Two loads at once share the DbContext of the circuit, and EF Core throws.</summary>
    [Fact]
    public async Task A_load_after_an_action_waits_for_the_load_of_the_context_that_was_chosen()
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        await page.OpenAsync();
        var profile = page.Of<IWorkspaceCapabilitiesResolver>();
        var held = page.HoldNext(profile, "GetAsync");
        var before = profile.Named("GetAsync").Count;
        var choice = page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature loads");

        var add = page.CallAsync("OnFilesAdded", new List<WorkspaceFileAddItem> { page.NewFile("a.txt") });
        await page.UntilAsync(() => page.FileNames().Count == 1, "the file is stored");
        for (var turn = 0; turn < 50 && !add.IsCompleted; turn++)
            await Task.Delay(1);
        Assert.False(add.IsCompleted);
        Assert.Equal(before + 1, profile.Named("GetAsync").Count);
        held.Release();
        await Task.WhenAll(choice, add);

        Assert.Equal(before + 2, profile.Named("GetAsync").Count);
    }

    [Theory]
    [InlineData("OnVersionPatternSaved", true)]
    [InlineData("OnVersionPatternSaved", false)]
    [InlineData("UpdateVersionsAsync", true)]
    [InlineData("UpdateVersionsAsync", false)]
    public async Task An_action_on_the_version_files_that_failed_is_said_above_them_only_while_they_are_shown(string action, bool isLeft)
    {
        await using var page = await ContextPage<WorkspaceVersions>.CreateAsync();
        var file = await page.AddFileAsync("a.txt");
        await page.OpenAsync();
        await page.CallAsync("OpenVersionConfigModal", file);
        var answer = new TaskCompletionSource<WorkspaceVersionFilesState>();
        var manifest = page.Of<IWorkspaceManifestService>();
        var asked = manifest.Named("CheckVersionFilesAsync").Count;
        manifest.Answers["CheckVersionFilesAsync"] = _ => answer.Task;
        var run = page.CallAsync(action, action == "OnVersionPatternSaved" ? ["x"] : []);
        await page.UntilAsync(() => manifest.Named("CheckVersionFilesAsync").Count > asked, "the definition is compared");

        if (isLeft)
            await page.ChooseAsync(page.Feature);
        answer.SetException(new IOException("The file is locked."));
        await run;

        Assert.Equal(!isLeft, page.Field("errorMessage") is not null);
        Assert.Equal(isLeft ? 1 : 0, page.Toasts.Count);
    }

    /// <summary>
    /// The loads of a page share the circuit's services, so every one of them waits for its turn. Those of the Changes page read
    /// through a DbContext of their own, and the newest one drops the others by its generation.
    /// </summary>
    [Fact]
    public void No_page_with_a_context_loads_beside_its_binding()
    {
        var pages = Directory.GetFiles(Path.Combine(ConventionSource.AppDirectory, "Components", "Pages"), "*.*")
            .Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => f.Text.Contains("_contextBinding", StringComparison.Ordinal) && !f.Name.StartsWith("WorkspaceGitChanges.", StringComparison.Ordinal)).ToList();

        Assert.Contains(pages, p => p.Name == "WorkspacePackages.razor");
        Assert.Empty(pages.SelectMany(p => System.Text.RegularExpressions.Regex.Matches(p.Text, @"await (LoadAsync|LoadWorkspaceAsync)\(").Select(m => p.Name + ": " + m.Value)));
    }

    [Fact]
    public async Task A_context_that_was_looked_up_after_the_Documents_page_was_left_starts_nothing()
    {
        await using var page = await ContextPage<WorkspaceDocuments>.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Of<IWorkspaceFeatureContextResolver>(), "GetRequiredAsync");
        var choice = page.CallAsync("OnSelectedContextChangedAsync", page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature is looked up");

        await page.LeaveAsync();
        held.Release();
        await choice;

        Assert.Equal(page.Workspace, page.Field("_selectedContextId"));
    }

    /// <summary>The first page load is slow and the person chooses again: the address follows the last choice, or the page goes back to the first.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_address_follows_the_context_that_was_chosen_last(bool isFirstInTheMenu, bool isSecondInTheMenu)
    {
        // A choice in the menu of the selector and one of the bar itself (a new Feature) count together.
        var component = typeof(WorkspaceContextBar);
        var selector = new WorkspaceContextBar();
        var menu = new WorkspaceFeatureSelector { OnChosen = new EventCallback<WorkspaceFeatureContextInfo>(null, (WorkspaceFeatureContextInfo c) => InBarAsync(c)) };
        var address = new RepositoriesPageFixture.Navigation();
        var slow = new TaskCompletionSource();
        var others = Recorder<IWorkspaceSelectedFeatureContextService>.Create().Service;
        Set("SelectedContextService", others);
        Set("Navigation", address);
        Set("WorkspaceId", 1);
        Set("SelectedContextIdChanged", new EventCallback<WorkspaceFeatureContextId>(null, (WorkspaceFeatureContextId id) => id.Value == 2 ? slow.Task : Task.CompletedTask));

        var first = SelectAsync(2, isFirstInTheMenu);
        await SelectAsync(3, isSecondInTheMenu);
        slow.SetResult();
        await first;

        Assert.EndsWith("?context=3", address.Uri);

        void Set(string name, object value) => component.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(selector, value);

        Task InBarAsync(WorkspaceFeatureContextInfo c) => (Task)component.GetMethod("SelectContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(selector, [c.ContextId, c.IsSpecialWorkspace])!;

        Task SelectAsync(int id, bool isInTheMenu)
        {
            var info = new WorkspaceFeatureContextInfo { ContextId = new WorkspaceFeatureContextId(id), WorkspaceId = 1, IsSpecialWorkspace = false, LifecycleState = "Ready" };
            return isInTheMenu
                ? (Task)typeof(WorkspaceFeatureSelector).GetMethod("SelectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(menu, [info])!
                : InBarAsync(info);
        }
    }

    /// <summary>
    /// The address was changed by Back before the page is asked. An exception out of the parameters of a page ends the tab; the
    /// page stays where it was, and so do the address and what is stored.
    /// </summary>
    [Theory]
    [InlineData(typeof(WorkspaceActions))]
    [InlineData(typeof(WorkspaceDependencies))]
    [InlineData(typeof(WorkspaceDocuments))]
    [InlineData(typeof(WorkspacePackages))]
    [InlineData(typeof(WorkspaceProjects))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task Back_that_cannot_be_stored_is_said_and_the_page_stays_as_it_is(Type page) =>
        (Task)typeof(ContextPageTests).GetMethod(nameof(StaysAfterBackAsync), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(page).Invoke(null, null)!;

    private static async Task StaysAfterBackAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        await page.StoreSelectionAsync(page.Feature);
        await page.OpenAsync(page.Feature);
        await page.ExecuteSqlAsync("CREATE TRIGGER no_update BEFORE UPDATE ON WorkspaceSelectedFeatureContexts BEGIN SELECT RAISE(ABORT, 'disk is full'); END");
        page.Address.NavigateTo("/workspaces/1/some?q=api");

        await page.FollowAsync(null);
        await page.UntilAsync(() => page.Toasts.Count > 0, "the failure is said");

        Assert.Equal("Could not switch to the Workspace.", Assert.Single(page.Toasts).Message);
        Assert.EndsWith($"/workspaces/1/some?q=api&context={page.Feature.Value}", page.Address.Uri);
        // The address reaches the page, and nothing is asked again.
        await page.FollowAsync(page.Feature);
        await page.UntilShownAsync(page.Feature);
        Assert.Equal(page.Feature, await page.StoredSelectionAsync());
        Assert.Single(page.Toasts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_load_of_the_projects_ends_with_the_next_context(bool isChosen)
    {
        await using var page = await ContextPage<WorkspaceProjects>.CreateAsync();
        await page.OpenAsync();
        var projects = page.Of<IWorkspaceProjectListQueryService>();
        projects.Answers["CountAsync"] = _ => Task.FromException<int>(new IOException("disk is full"));
        await page.CallAsync("OnSearchTermChangedAsync", "x");
        Assert.NotNull(page.Field("errorMessage"));
        projects.Answers["CountAsync"] = _ => Task.FromResult(2);

        await (isChosen ? page.ChooseAsync(page.Feature) : page.FollowAsync(page.Feature));
        await page.UntilShownAsync(page.Feature);

        Assert.Null(page.Field("errorMessage"));
        Assert.Equal(2, page.Field("totalCount"));
    }

    /// <summary>The header does not depend on the context, and the page reads it through the DbContext of the tab: two quick Backs would overlap.</summary>
    [Fact]
    public async Task Projects_reads_its_header_once_also_when_the_context_changes()
    {
        await using var page = await ContextPage<WorkspaceProjects>.CreateAsync();
        await page.OpenAsync();
        Assert.Single(page.Sent.Texts, IsHeader);

        await page.FollowAsync(page.Feature);
        await page.UntilShownAsync(page.Feature);

        Assert.Single(page.Sent.Texts, IsHeader);
    }

    private static bool IsHeader(string text) => text.Contains("FROM \"Workspaces\"", StringComparison.Ordinal);

    /// <summary>The address of the Feature is looked up while the person chooses the Workspace.</summary>
    [Fact]
    public async Task The_context_chosen_last_wins_on_Projects()
    {
        await using var page = await ContextPage<WorkspaceProjects>.CreateAsync();
        await page.OpenAsync();
        var held = page.HoldNext(page.Of<IWorkspaceFeatureContextResolver>(), "GetRequiredAsync");
        await page.FollowAsync(page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature is looked up");

        await page.ChooseAsync(page.Workspace);
        held.Release();

        await page.UntilShownAsync(page.Workspace);
    }

    /// <summary>The selector is there while these look up what they open.</summary>
    [Theory]
    [InlineData(typeof(WorkspaceDocuments))]
    [InlineData(typeof(WorkspaceProjects))]
    [InlineData(typeof(WorkspaceVersions))]
    public Task What_was_chosen_while_the_page_opened_stays(Type page) =>
        (Task)typeof(ContextPageTests).GetMethod(nameof(StaysChosenAsync), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(page).Invoke(null, null)!;

    private static async Task StaysChosenAsync<TPage>() where TPage : ComponentBase
    {
        await using var page = await ContextPage<TPage>.CreateAsync();
        var held = page.HoldNext(page.Of<IWorkspaceFeatureContextResolver>(), "GetRequiredAsync");
        var opened = page.OpenAsync(page.Feature);
        await page.UntilAsync(() => held.IsAsked, "the Feature is looked up");

        await page.ChooseAsync(page.Workspace);
        await page.UntilShownAsync(page.Workspace);
        var generation = page.Generation;
        held.Release();
        await opened;

        await page.UntilShownAsync(page.Workspace);
        Assert.Equal(generation, page.Generation);
    }
}

/// <summary>One page over the real database and contexts, without the components on it.</summary>
internal sealed class ContextPage<TPage> : IAsyncDisposable where TPage : ComponentBase
{
    private readonly SyncStateTestContext _ctx;
    private readonly AsyncServiceScope _scope;
    private readonly ComponentTestRenderer _renderer;
    private readonly RepositoriesPageFixture.PageActivator _activator;
    private readonly List<Action> _atEnd = [];

    private ContextPage(SyncStateTestContext ctx)
    {
        _ctx = ctx;
        _scope = ctx.CreateScope();
        // Before the first command: EF remembers for a second that nobody listens.
        Sent = new SentCommands(_scope.ServiceProvider.GetRequiredService<AppDbContext>());
        _activator = (RepositoriesPageFixture.PageActivator)_scope.ServiceProvider.GetRequiredService<IComponentActivator>();
        _renderer = new ComponentTestRenderer(_scope.ServiceProvider);
    }

    public NavigationManager Address => _scope.ServiceProvider.GetRequiredService<NavigationManager>();
    public WorkspaceFeatureContextId Workspace { get; private set; }
    public WorkspaceFeatureContextId Feature { get; private set; }
    public IReadOnlyList<ToastItem> Toasts => ((ToastService)_scope.ServiceProvider.GetRequiredService<IToastService>()).Toasts;
    public IReadOnlyList<CornerResult> Corner => _scope.ServiceProvider.GetRequiredService<MessageCornerService>().Results;
    public Recorder<T> Of<T>() where T : class => (Recorder<T>)(object)_scope.ServiceProvider.GetRequiredService<T>();
    public List<WorkspaceActions.WorkspaceActionRow> Rows => (List<WorkspaceActions.WorkspaceActionRow>)Field("rows")!;
    public TPage Instance => Page;
    private TPage Page => _activator.Created.OfType<TPage>().Last();

    /// <summary>How often the page was created: more than once means that it was replaced.</summary>
    public int Instances => _activator.Created.OfType<TPage>().Count();


    public static async Task<ContextPage<TPage>> CreateAsync()
    {
        var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<IJSRuntime>(new MapBrowser());
            services.AddScoped<NavigationManager, RepositoriesPageFixture.Navigation>();
            services.AddScoped<IToastService, ToastService>();
            services.AddScoped<MessageCornerService>();
            services.AddScoped<WorkerNoticeService>();
            services.AddScoped<WorkspaceContextNavigationService>();
            services.AddScoped<AppActivityStateService>();
            services.AddScoped<WorkspaceDocumentsViewMemory>();
            services.AddSingleton(TimeProvider.System);
            services.AddScoped<WorkspaceFileRepository>();
            services.AddScoped<WorkspaceFileVersionConfigRepository>();
            services.AddScoped<WorkspaceFileVersionService>();
            services.AddSingleton<IWorkspacePageAccessResolver, WorkspacePageAccessResolver>();
            services.AddScoped<WorkspaceCapabilitiesResolver>();
            services.AddSingleton(sp => Recorder<IWorkspaceCapabilitiesResolver>.Create(sp.CreateScope().ServiceProvider.GetRequiredService<WorkspaceCapabilitiesResolver>()).Service);
            // One recorder for every scope: the Actions page reads its links in a scope of its own.
            services.AddScoped<WorkspaceRepositoryLinkListQueryService>();
            services.AddSingleton(sp => Recorder<IWorkspaceRepositoryLinkListQueryService>.Create(sp.CreateScope().ServiceProvider.GetRequiredService<WorkspaceRepositoryLinkListQueryService>()).Service);
            services.AddScoped<WorkspaceFeatureContextResolver>();
            services.AddScoped(sp => Recorder<IWorkspaceFeatureContextResolver>.Create(sp.GetRequiredService<WorkspaceFeatureContextResolver>()).Service);
            var manifest = Recorder<IWorkspaceManifestService>.Create();
            manifest.Answers["CheckVersionFilesAsync"] = _ => Task.FromResult(new WorkspaceVersionFilesState(WorkspaceVersionFilesStatus.InSync));
            services.AddSingleton(manifest.Service);
            var provider = Recorder<IWorkspaceCiProvider>.Create();
            provider.Answers["get_IsEnabled"] = _ => true;
            provider.Answers["get_Kind"] = _ => WorkspaceCiProvider.GitHubActions;
            provider.Answers["GetPersistedStatusesAsync"] = _ => Task.FromResult<IReadOnlyDictionary<int, RepositoryActionsPersistedState>>(new Dictionary<int, RepositoryActionsPersistedState>());
            services.AddSingleton(provider.Service);
            var providers = Recorder<IWorkspaceCiProviderResolver>.Create();
            providers.Answers["GetForWorkspaceAsync"] = _ => Task.FromResult(provider.Service);
            providers.Answers["Get"] = _ => provider.Service;
            services.AddSingleton(providers.Service);
            var projects = Recorder<IWorkspaceProjectListQueryService>.Create();
            projects.Answers["GetIndexAsync"] = _ => Task.FromResult<IReadOnlyList<int>>([]);
            services.AddSingleton(projects.Service);
            services.AddSingleton(Recorder<IWorkspaceFileOperations>.Create().Service);
            services.AddScoped<IComponentActivator>(sp => new RepositoriesPageFixture.PageActivator(sp, typeof(TPage)));
            RepositoriesPageFixture.AddWhatIsMissing(services, typeof(TPage));
        });
        await ctx.UseDotNetDependencyProfileAsync();
        return new ContextPage<TPage>(ctx)
        {
            Workspace = await ctx.GetSpecialContextIdAsync(),
            Feature = await RepositoriesPageFixture.AddFeatureAsync(ctx, "other"),
        };
    }

    public async Task OpenAsync(WorkspaceFeatureContextId? context = null)
    {
        await _renderer.RenderAsync<Host>(new() { ["WorkspaceId"] = _ctx.WorkspaceId, ["Context"] = context?.Value });
        await UntilAsync(() => IsLoaded, "the page is loaded");
        if (typeof(TPage) != typeof(WorkspaceDocuments))
            Assert.Null(Field("errorMessage"));
    }

    public WorkspaceFileAddItem NewFile(string name) => new() { RepositoryId = _ctx.RepositoryId, FileName = name, FilePath = name };

    public async Task<WorkspaceFileDto> AddFileAsync(string name)
    {
        await using var db = await Database();
        var file = new WorkspaceFile { WorkspaceId = _ctx.WorkspaceId, RepositoryId = _ctx.RepositoryId, FileName = name, FilePath = name };
        db.Add(file);
        await db.SaveChangesAsync();
        return new WorkspaceFileDto { FileId = file.FileId, WorkspaceId = file.WorkspaceId, RepositoryId = file.RepositoryId, FileName = name, FilePath = name };
    }

    public List<string> FileNames()
    {
        using var db = _ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContext();
        return db.Set<WorkspaceFile>().Select(f => f.FileName).ToList();
    }

    public async Task<List<(int FileId, string Pattern)>> PatternsAsync()
    {
        await using var db = await Database();
        return (await db.Set<WorkspaceFileVersionConfig>().ToListAsync()).Select(c => (c.FileId, c.VersionPattern)).ToList();
    }

    private Task<AppDbContext> Database() => _ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

    public async Task ExecuteSqlAsync(string sql)
    {
        await using var db = await Database();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    public Task StoreSelectionAsync(WorkspaceFeatureContextId context) =>
        _scope.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().SetSelectedAsync(_ctx.WorkspaceId, context);

    public async Task<WorkspaceFeatureContextId?> StoredSelectionAsync()
    {
        await using var scope = _ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().GetSelectedAsync(_ctx.WorkspaceId);
    }

    /// <summary>Another page is shown in the same circuit.</summary>
    public Task LeaveAsync() => _renderer.Dispatcher.InvokeAsync(() => _activator.Created.OfType<Host>().Single().Leave());

    /// <summary>What the page sends to the database through the services of its circuit.</summary>
    public SentCommands Sent { get; }

    /// <summary>The address names another context, and the App gives it to the page as its routes do.</summary>
    public Task FollowAsync(WorkspaceFeatureContextId? context, string? query = null) =>
        _renderer.Dispatcher.InvokeAsync(() => _activator.Created.OfType<Host>().Single().Follow(context?.Value, query));

    /// <summary>What the selector does: the page shows the context, and then the address names it.</summary>
    public async Task ChooseAsync(WorkspaceFeatureContextId context)
    {
        await CallAsync("OnSelectedContextChangedAsync", context);
        await FollowAsync(context == Workspace ? null : context);
    }

    public Task UntilShownAsync(WorkspaceFeatureContextId context) =>
        UntilAsync(() => IsLoaded && Equals(Field("_selectedContextId"), context), "the page shows the context " + context.Value);

    private bool IsLoaded => Field("isLoading", "isInitialLoading", "_phase") is { } loading && loading is false or Enum && loading.ToString() != "Loading"
        && Field("_selectedContextId") is not null;

    public Task CallAsync(string method, params object?[] args) => _renderer.Dispatcher.InvokeAsync(() =>
        typeof(TPage).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Single(m => m.Name == method).Invoke(Page, args) as Task ?? Task.CompletedTask);

    /// <summary>Several calls in one turn of the page.</summary>
    public Task TurnAsync(Func<Func<string, Task>, Task> act) => _renderer.Dispatcher.InvokeAsync(() =>
        act(method => (Task)typeof(TPage).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, [])!));

    public int Generation => ((PageContextBinding)Field("_contextBinding")!).Generation;

    /// <summary>The value of the first of these fields that the page has.</summary>
    public object? Field(params string[] names) =>
        names.Select(n => typeof(TPage).GetField(n, BindingFlags.Instance | BindingFlags.NonPublic)).First(f => f is not null)!.GetValue(Page);

    public RepositoriesPageFixture.HeldAnswer HoldNext<T>(Recorder<T> service, string method) where T : class
    {
        var held = RepositoriesPageFixture.Hold(service, method);
        _atEnd.Add(held.Release);
        return held;
    }

    public async Task UntilAsync(Func<bool> isSo, string what)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (await _renderer.Dispatcher.InvokeAsync(isSo))
                return;
            await Task.Delay(10);
        }

        Assert.Fail("It did not happen: " + what);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var end in _atEnd)
            end();
        Sent.Dispose();
        await _renderer.DisposeAsync();
        await _scope.DisposeAsync();
        await _ctx.DisposeAsync();
    }

    private sealed class Host : ComponentBase
    {
        [Parameter] public int WorkspaceId { get; set; }
        [Parameter] public int? Context { get; set; }
        private string? _query;
        private bool _isLeft;

        public void Leave()
        {
            _isLeft = true;
            StateHasChanged();
        }

        public void Follow(int? context, string? query)
        {
            Context = context;
            _query = query;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (_isLeft)
                return;
            var route = PageQueryRouteData.WithQueryParameters(
                new RouteData(typeof(TPage), new Dictionary<string, object?> { ["WorkspaceId"] = WorkspaceId }), "/?" + string.Join("&", new[] { Context is null ? null : $"context={Context}", _query is null ? null : $"q={Uri.EscapeDataString(_query)}" }.Where(p => p is not null)));
            builder.OpenComponent<TPage>(0);
            foreach (var (name, value) in route.RouteValues)
                builder.AddComponentParameter(1, name, value);
            // Blazor replaces the page in a circuit when a parameter changes and PageRouteView gave it no key.
            builder.SetKey(PageQueryRouteData.InstanceKey(route) ?? "replaced " + Context);
            builder.CloseComponent();
        }
    }
}
