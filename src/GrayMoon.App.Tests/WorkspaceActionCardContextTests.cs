using GrayMoon.App.Components.Modals;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// The Workspace action card shows the work of one context, and its buttons change that context. The selected context of a
/// Workspace is one stored value for all tabs, so it can be another one by the time a person clicks.
/// </summary>
public sealed class WorkspaceActionCardContextTests
{
    private const string Removing = "This Feature is being removed.";

    public static TheoryData<string> Actions => new(
        "Push Updated", "Level 1 Only", "Update Only", "Update Files", "Push Only", "Undo Push Commits", "Pull",
        "push badge", "push badge with dependencies", "pull badge");

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task An_action_changes_the_context_its_card_shows_when_another_tab_selected_another(string action)
    {
        await using var f = await Fixture.CreateAsync();
        await f.ShowCardAsync(f.Feature, action);
        await f.SelectAsync(f.Other);

        await f.ClickAsync(action);

        Assert.Equal([f.Feature], await f.ChangedContextsAsync());
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task An_action_of_a_Workspace_card_never_reaches_a_Feature_that_was_selected_since(string action)
    {
        await using var f = await Fixture.CreateAsync();
        await f.ShowCardAsync(f.Workspace, action);
        await f.SelectAsync(f.Other);

        await f.ClickAsync(action);

        Assert.Equal([f.Workspace], await f.ChangedContextsAsync());
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task An_action_in_a_Feature_that_is_being_removed_is_refused_and_the_card_stays(string action)
    {
        await using var f = await Fixture.CreateAsync();
        await f.ShowCardAsync(f.Feature, action);
        await f.SelectAsync(f.Feature);
        Assert.True(f.Lock.TryBeginClosing(f.Feature, f.Ctx.WorkspaceId, out var closing));

        await f.ClickAsync(action);

        await f.UntilAsync(() => f.Toasts.Toasts.Any(t => t.Message.Contains(Removing)), "the refusal is said");
        Assert.Empty(f.Changes);
        Assert.Single(f.Cards.Notifications);

        // The removal failed: the same card works again.
        closing.Dispose();
        await f.ClickAsync(action);
        Assert.Equal([f.Feature], await f.ChangedContextsAsync());
    }

    [Fact]
    public async Task The_card_of_another_context_works_while_a_Feature_is_being_removed()
    {
        await using var f = await Fixture.CreateAsync();
        Assert.True(f.Lock.TryBeginClosing(f.Feature, f.Ctx.WorkspaceId, out _));
        await f.ShowCardAsync(f.Other, "Update Files");
        await f.SelectAsync(f.Other);

        await f.ClickAsync("Update Files");

        Assert.Equal([f.Other], await f.ChangedContextsAsync());
        Assert.Empty(f.Cards.Notifications);
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task An_action_of_a_Feature_that_was_removed_changes_nothing(string action)
    {
        await using var f = await Fixture.CreateAsync();
        await f.ShowCardAsync(f.Feature, action);
        await f.SelectAsync(f.Other);
        await f.RemoveFeatureAsync();

        await f.ClickAsync(action);

        await f.UntilAsync(() => f.Toasts.Toasts.Count > 0, "the person is told");
        Assert.Empty(f.Changes);
    }

    /// <summary>The refusal of the Worker says which path, and only the App knows which repository. The number of it helps nobody.</summary>
    [Fact]
    public async Task An_undo_that_was_refused_is_an_error_with_the_name_of_the_repository()
    {
        await using var f = await Fixture.CreateAsync();
        const string refusal = "lib/x.txt: The path leaves the repository through a link. Nothing was undone. Remove the link and try again, or undo with \"Keep changes\".";
        f.Syncs.Answers["UndoPushAsync"] = _ => Task.FromResult(OperationResult.Fail("Undo push failed for one or more repositories.", new Dictionary<int, string> { [f.Ctx.RepositoryId] = refusal }));
        await f.ShowCardAsync(f.Workspace, "Undo Push Commits");

        await f.ClickAsync("Undo Push Commits");

        await f.UntilAsync(() => f.Toasts.Toasts.Count > 0, "the refusal is said");
        var toast = Assert.Single(f.Toasts.Toasts);
        Assert.Equal("graymoon-api: " + refusal, toast.Message);
    }

    [Fact]
    public async Task A_start_does_not_hide_the_card_of_another_context_that_came_meanwhile()
    {
        await using var f = await Fixture.CreateAsync();
        var review = new TaskCompletionSource<UpdateAndPushDefaultBranchReview>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.UpdateAndPush.Answers["GetDefaultBranchReviewAsync"] = _ => review.Task;
        await f.ShowCardAsync(f.Feature, "Push Updated");
        await f.SelectAsync(f.Feature);
        // The click ends when the job was started, so it is not awaited before the answer.
        var click = f.ClickAsync("Push Updated");
        await f.UntilAsync(() => f.UpdateAndPush.Named("GetDefaultBranchReviewAsync").Count > 0, "the default branches are read");

        await f.ShowCardAsync(f.Other, "Push Updated");
        review.SetResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>()));
        await click;

        Assert.Equal([f.Feature], await f.ChangedContextsAsync());
        Assert.Equal(f.Other.Value, Assert.Single(f.Cards.Notifications).ContextId);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;
        private readonly Activator _activator;
        private readonly ComponentTestRenderer _renderer;

        public SyncStateTestContext Ctx { get; }
        public WorkspaceFeatureContextId Workspace { get; private set; }
        public WorkspaceFeatureContextId Feature { get; private set; }
        public WorkspaceFeatureContextId Other { get; private set; }
        private int DependentRepositoryId { get; set; }

        public WorkspacePendingActionsService Cards => Get<WorkspacePendingActionsService>();
        public ToastService Toasts => (ToastService)Get<IToastService>();
        public IWorkspaceOperationLock Lock => Get<IWorkspaceOperationLock>();
        public Recorder<IWorkspaceUpdateAndPushOperations> UpdateAndPush => Of<IWorkspaceUpdateAndPushOperations>();
        public Recorder<IWorkspaceSyncOperations> Syncs => Of<IWorkspaceSyncOperations>();
        private T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();
        private Recorder<T> Of<T>() where T : class => (Recorder<T>)(object)Get<T>();

        private Fixture(SyncStateTestContext ctx)
        {
            Ctx = ctx;
            _scope = ctx.CreateScope();
            _activator = (Activator)Get<IComponentActivator>();
            _renderer = new ComponentTestRenderer(_scope.ServiceProvider);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
            {
                services.AddSingleton<IJSRuntime, NoBrowser>();
                services.AddScoped<NavigationManager, Navigation>();
                services.AddSingleton<WorkerConnectionTracker>();
                services.AddScoped<WorkerNoticeService>();
                services.AddScoped<IToastService, ToastService>();
                services.AddScoped<MessageCornerService>();
                services.AddScoped<IBackgroundJobService, BackgroundJobService>();
                services.AddScoped<WorkspacePendingActionsService>();
                services.AddScoped<IWorkspaceRepositoryLinkListQueryService, WorkspaceRepositoryLinkListQueryService>();
                services.AddSingleton(Recorder<IWorkspaceUpdateAndPushOperations>.Create().Service);
                services.AddSingleton(Recorder<IWorkspaceUpdateOperations>.Create().Service);
                services.AddSingleton(Recorder<IWorkspaceFileOperations>.Create().Service);
                services.AddSingleton(Recorder<IWorkspacePushOperations>.Create().Service);
                services.AddSingleton(Recorder<IWorkspaceSyncOperations>.Create().Service);
                services.AddScoped<IComponentActivator, Activator>();
            });
            await ctx.UseDotNetDependencyProfileAsync();
            var f = new Fixture(ctx) { Workspace = await ctx.GetSpecialContextIdAsync() };
            var ok = new OperationResult(true);
            f.UpdateAndPush.Answers["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>()));
            f.UpdateAndPush.Answers["ExecuteAsync"] = args =>
            {
                var command = (UpdateAndPushCommand)args[0]!;
                return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.Completed, "Done."));
            };
            f.Of<IWorkspaceUpdateOperations>().Answers["UpdateAsync"] = _ => Task.FromResult(DependencyUpdateRunResult.Ok());
            f.Of<IWorkspaceFileOperations>().Answers["UpdateVersionsAsync"] = _ => Task.FromResult(new WorkspaceFileVersionUpdateResult(1, 0, null, []));
            f.Of<IWorkspacePushOperations>().Answers["GetPlanAsync"] = _ => Task.FromResult(new WorkspacePushPlan(new HashSet<int> { ctx.RepositoryId }, new HashSet<string>(), true));
            foreach (var push in new[] { "PushAsync", "PushSingleAsync" })
                f.Of<IWorkspacePushOperations>().Answers[push] = _ => Task.FromResult(ok);
            foreach (var sync in new[] { "PullAsync", "PullLevelAsync", "UndoPushAsync" })
                f.Of<IWorkspaceSyncOperations>().Answers[sync] = _ => Task.FromResult(ok);
            await f.SeedAsync();
            await f._renderer.RenderAsync<WorkspaceActionNotificationPanel>();
            return f;
        }

        /// <summary>Two repositories in three contexts, the second one with a package of the first; commits to push and to pull in each.</summary>
        private async Task SeedAsync()
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var first = await db.WorkspaceRepositories.Include(l => l.Repository).SingleAsync();
            var repository = new Repository
            {
                ConnectorId = first.Repository!.ConnectorId, RepositoryName = "graymoon-web", OrgName = "acme", Visibility = "Public",
                CloneUrl = "https://github.com/acme/graymoon-web.git",
            };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync();
            DependentRepositoryId = repository.RepositoryId;
            var second = new WorkspaceRepositoryLink
            {
                WorkspaceId = Ctx.WorkspaceId, RepositoryId = repository.RepositoryId, GitVersion = "1.0.0", BranchName = "feature/x", DefaultBranchName = "main",
                OutgoingCommits = 1, IncomingCommits = 1, BranchHasUpstream = true, SyncStatus = RepoSyncStatus.InSync, RepositoryType = ProjectType.Library, DependencyLevel = 2,
            };
            first.DependencyLevel = 1;
            db.WorkspaceRepositories.Add(second);
            await db.SaveChangesAsync();

            await SeedContextAsync(db, Workspace, first, second, addRepositories: false);
            Feature = await AddFeatureAsync(db, "feat-card", first, second);
            Other = await AddFeatureAsync(db, "feat-selected", first, second);
        }

        private async Task<WorkspaceFeatureContextId> AddFeatureAsync(AppDbContext db, string name, params WorkspaceRepositoryLink[] links)
        {
            var context = new WorkspaceFeatureContext
            {
                WorkspaceId = Ctx.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, CreatedAt = DateTime.UtcNow,
                WorkspaceFeature = new WorkspaceFeature
                {
                    WorkspaceId = Ctx.WorkspaceId, Name = name, LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                    BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                },
            };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            var id = new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
            await SeedContextAsync(db, id, links[0], links[1], addRepositories: true);
            return id;
        }

        private async Task SeedContextAsync(AppDbContext db, WorkspaceFeatureContextId context, WorkspaceRepositoryLink first, WorkspaceRepositoryLink second, bool addRepositories)
        {
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == context.Value).ExecuteDeleteAsync();
            foreach (var (link, level) in new[] { (first, 1), (second, 2) })
            {
                if (addRepositories)
                    db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
                    {
                        WorkspaceFeatureContextId = context.Value, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorktreePath = $@"C:\features\{context.Value}\{link.WorkspaceRepositoryId}",
                        BaseCommitSha = "", ParentBranchName = "main", State = WorkspaceFeatureRepositoryState.Ready,
                    });
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = context.Value, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "work", HeadCommit = new string('f', 40), GitVersion = "1.0.1",
                    OutgoingCommits = 1, IncomingCommits = 1, DefaultBranchAheadCommits = 1, BranchHasUpstream = true, SyncStatus = RepoSyncStatus.InSync, DependencyLevel = level,
                });
            }

            WorkspaceProject Project(int repositoryId, string name) => new()
            {
                WorkspaceId = Ctx.WorkspaceId, WorkspaceFeatureContextId = context.Value, RepositoryId = repositoryId, ProjectName = name, PackageId = name,
                ProjectFilePath = $"{name}.csproj", ProjectType = ProjectType.Library, TargetFramework = "net10.0",
            };
            var api = Project(first.RepositoryId, "Acme.Api");
            var web = Project(second.RepositoryId, "Acme.Web");
            api.RefreshIdentityKey();
            web.RefreshIdentityKey();
            db.WorkspaceProjects.AddRange(api, web);
            await db.SaveChangesAsync();
            db.ProjectDependencies.Add(new ProjectDependency { DependentProjectId = web.ProjectId, ReferencedProjectId = api.ProjectId, Version = "1.0.1" });
            await db.SaveChangesAsync();
        }

        /// <summary>The card as the service computed it for this context, with the buttons <paramref name="action"/> needs.</summary>
        public Task ShowCardAsync(WorkspaceFeatureContextId context, string action)
        {
            var toPull = action is "Pull" or "pull badge";
            NotificationRepo Repo(int id, string name) => new(id, name, toPull ? 0 : 1, 1, 1, toPull ? 1 : 0, [], "work", "main");
            int? cardContext = context == Workspace ? null : context.Value;
            var card = new WorkspaceNotification(
                Ctx.WorkspaceId, "test-ws", HasUnmatchedDependencies: !toPull, IsPushRecommended: true, HasIncomingCommits: toPull,
                [Repo(Ctx.RepositoryId, "graymoon-api"), Repo(DependentRepositoryId, "graymoon-web")],
                LowestLevelNeedingWork: 1, TotalActionRepoCount: 2, cardContext, context == Workspace ? null : $"feature-{context.Value}", $"state-{context.Value}");
            return _renderer.Dispatcher.InvokeAsync(() => Cards.Apply(Ctx.WorkspaceId, cardContext, card, NotificationRefreshTrigger.StateChange));
        }

        public Task SelectAsync(WorkspaceFeatureContextId context) => Get<IWorkspaceSelectedFeatureContextService>().SetSelectedAsync(Ctx.WorkspaceId, context);

        public async Task RemoveFeatureAsync()
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == Feature.Value).ExecuteDeleteAsync();
        }

        public async Task ClickAsync(string action)
        {
            await UntilAsync(() => !Get<IBackgroundJobService>().IsRunning($"/workspaces/{Ctx.WorkspaceId}"), "nothing runs");
            switch (action)
            {
                case "Push Updated" or "Pull":
                    await _renderer.ClickAsync(action);
                    break;
                case "push badge" or "pull badge" or "push badge with dependencies":
                    var repositoryId = action == "push badge with dependencies" ? DependentRepositoryId : Ctx.RepositoryId;
                    var badge = _activator.Created.OfType<CommitsBadge>().Last(b => b.RepositoryId == repositoryId);
                    await _renderer.Dispatcher.InvokeAsync(() => action == "pull badge" ? badge.OnPullClick.InvokeAsync() : badge.OnPushClick.InvokeAsync());
                    if (action == "push badge with dependencies")
                        await ProceedAsync<PushWithDependenciesModal>(m => m.IsVisible, m => m.OnProceed.InvokeAsync(true));
                    break;
                default:
                    await _renderer.ClickLabelledAsync("Toggle Push Updated menu");
                    await _renderer.ClickAsync(action);
                    if (action == "Undo Push Commits")
                        await ProceedAsync<UndoPushModal>(m => m.IsVisible, m => m.OnProceed.InvokeAsync(true));
                    break;
            }
        }

        /// <summary>Confirms the dialog; an action that was not prepared tells the person and opens none.</summary>
        private async Task ProceedAsync<TModal>(Func<TModal, bool> isVisible, Func<TModal, Task> proceed) where TModal : IComponent
        {
            var modal = _activator.Created.OfType<TModal>().Single();
            await UntilAsync(() => isVisible(modal) || Toasts.Toasts.Count > 0, "the dialog opens");
            await _renderer.Dispatcher.InvokeAsync(() => isVisible(modal) ? proceed(modal) : Task.CompletedTask);
        }

        /// <summary>The context of every call that changes a checkout.</summary>
        public IReadOnlyList<WorkspaceFeatureContextId> Changes =>
        [
            .. Of<IWorkspaceUpdateAndPushOperations>().Named("ExecuteAsync").Select(a => ((UpdateAndPushCommand)a[0]!).ContextId),
            .. new[]
            {
                Of<IWorkspaceUpdateOperations>().Named("UpdateAsync"), Of<IWorkspaceFileOperations>().Named("UpdateVersionsAsync"),
                Of<IWorkspacePushOperations>().Named("PushAsync"), Of<IWorkspacePushOperations>().Named("PushSingleAsync"),
                Of<IWorkspaceSyncOperations>().Named("PullAsync"), Of<IWorkspaceSyncOperations>().Named("PullLevelAsync"), Of<IWorkspaceSyncOperations>().Named("UndoPushAsync"),
            }.SelectMany(calls => calls).Select(a => a.OfType<WorkspaceFeatureContextId>().Single()),
        ];

        public async Task<IReadOnlyList<WorkspaceFeatureContextId>> ChangedContextsAsync()
        {
            await UntilAsync(() => Changes.Count > 0, "the action runs");
            return Changes;
        }

        public async Task UntilAsync(Func<bool> isSo, string what)
        {
            for (var i = 0; i < 1000; i++)
            {
                if (await _renderer.Dispatcher.InvokeAsync(isSo))
                    return;
                await Task.Delay(10);
            }

            Assert.Fail($"It did not happen: {what}. Toasts: {string.Join(" | ", Toasts.Toasts.Select(t => t.Message))}");
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _scope.DisposeAsync();
            await Ctx.DisposeAsync();
        }
    }

    private sealed class Activator(IServiceProvider services) : IComponentActivator
    {
        public List<IComponent> Created { get; } = [];

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)ActivatorUtilities.CreateInstance(services, componentType);
            Created.Add(component);
            return component;
        }
    }

    private sealed class Navigation : NavigationManager
    {
        // Port 9 is closed on every machine: the card tries its hub once and goes on without it.
        public Navigation() => Initialize("http://127.0.0.1:9/", "http://127.0.0.1:9/");
    }

    private sealed class NoBrowser : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }
}
