using GrayMoon.App.Components.Features;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.App.Services.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Features;

/// <summary>New Feature: the first click checks the parent branches, the second one publishes what the dialog showed.</summary>
public sealed class CreateFeatureModalPublicationTests
{
    private static readonly ParentBranchPublication Core = new(1, "Core", "engineering", new string('a', 40));
    private static readonly ParentBranchPublication Site = new(2, "Site", "engineering", new string('b', 40));

    [Fact]
    public async Task Nothing_to_publish_takes_one_click_and_the_dialog_checks_nothing_when_it_opens()
    {
        await using var fx = await Fixture.StartAsync(new CreateFeatureResult { Success = true });
        Assert.Empty(fx.Features.Consents);

        await fx.Page.ClickAsync("New Feature");

        Assert.Null(Assert.Single(fx.Features.Consents));
        Assert.NotNull(fx.Created);
    }

    [Fact]
    public async Task The_second_click_publishes_exactly_what_the_dialog_showed()
    {
        await using var fx = await Fixture.StartAsync(Required(Core, Site), new CreateFeatureResult { Success = true });

        await fx.Page.ClickAsync("New Feature");

        var html = await fx.Page.HtmlAsync();
        Assert.Contains("engineering", html);
        Assert.Contains("Core, Site", html);
        Assert.Contains("No commits are uploaded", html);
        Assert.Null(fx.Created);
        Assert.Null(fx.Features.Consents[0]);

        await fx.Page.ClickAsync("Publish and create");

        var consent = fx.Features.Consents[1];
        Assert.NotNull(consent);
        Assert.True(consent.Covers(Core) && consent.Covers(Site));
        Assert.False(consent.Covers(Core with { CommitSha = new string('c', 40) }));
        Assert.NotNull(fx.Created);
    }

    [Fact]
    public async Task A_refusal_after_the_second_click_asks_again_from_the_start()
    {
        await using var fx = await Fixture.StartAsync(
            Required(Core),
            new CreateFeatureResult { Success = false, Condition = "ParentPublicationFailed", Error = "The Feature was not created. Not published: engineering in Core (declined)." });

        await fx.Page.ClickAsync("New Feature");
        await fx.Page.ClickAsync("Publish and create");

        var html = await fx.Page.HtmlAsync();
        Assert.Contains("Not published: engineering in Core (declined).", html);
        Assert.DoesNotContain("Publish and create", html);
        await fx.Page.ClickAsync("New Feature");
        Assert.Null(fx.Features.Consents[2]);
    }

    private static CreateFeatureResult Required(params ParentBranchPublication[] publications) => new()
    {
        Success = false,
        Condition = CreateFeatureResult.ParentPublicationRequiredCondition,
        Error = "has to be published first",
        ParentPublications = publications,
    };

    private sealed class Fixture : IAsyncDisposable
    {
        public required SyncStateTestContext Context { get; init; }
        public required AsyncServiceScope Scope { get; init; }
        public required ComponentTestRenderer Page { get; init; }
        public required ScriptedFeatureOperations Features { get; init; }
        public CreateFeatureResult? Created { get; private set; }

        public static async Task<Fixture> StartAsync(params CreateFeatureResult[] results)
        {
            var features = new ScriptedFeatureOperations(results);
            var context = await SyncStateTestContext.CreateAsync(configureServices: services =>
            {
                services.AddSingleton<IJSRuntime>(new NoScript());
                services.AddSingleton(sp => new WorkerNoticeService(sp.GetRequiredService<WorkerConnectionTracker>(), sp.GetRequiredService<IWorkerBridge>()));
                services.AddScoped<IToastService, ToastService>();
                services.AddSingleton<HostInfoCache>();
                services.AddScoped<FeatureCodeGraphService>();
                services.AddSingleton<IWorkspaceFeatureOperations>(features);
            });
            var scope = context.CreateScope();
            var fixture = new Fixture { Context = context, Scope = scope, Page = new ComponentTestRenderer(scope.ServiceProvider), Features = features };
            await fixture.Page.RenderAsync<CreateFeatureModal>(new()
            {
                [nameof(CreateFeatureModal.IsVisible)] = true,
                [nameof(CreateFeatureModal.WorkspaceId)] = context.WorkspaceId,
                [nameof(CreateFeatureModal.InitialName)] = "login",
                [nameof(CreateFeatureModal.OnCreated)] = EventCallback.Factory.Create<CreateFeatureResult>(fixture, r => fixture.Created = r),
            });
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await Scope.DisposeAsync();
            await Context.DisposeAsync();
        }
    }

    private sealed class NoScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult<TValue>(default!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult<TValue>(default!);
    }

    /// <summary>Answers each Create with the next result, the last one again after that.</summary>
    private sealed class ScriptedFeatureOperations(CreateFeatureResult[] results) : IWorkspaceFeatureOperations
    {
        public List<ParentPublicationConsent?> Consents { get; } = [];

        public Task<CreateFeatureResult> CreateFeatureAsync(
            int workspaceId, string featureName, WorkspaceFeatureBaseKindApplication baseKind, IProgress<OperationProgress>? progress = null,
            CancellationToken cancellationToken = default, bool? createCodeGraphIndex = null, bool watchCodeGraphBuild = true,
            bool selectAsWorkspaceContext = true, ParentPublicationConsent? parentPublicationConsent = null)
        {
            Consents.Add(parentPublicationConsent);
            return Task.FromResult(results[Math.Min(Consents.Count, results.Length) - 1]);
        }

        public Task<CreateFeatureResult> CreateFeatureWithRepositoriesAsync(int w, string n, IReadOnlyCollection<int> r, IProgress<OperationProgress>? p = null, CancellationToken t = default, bool? i = null, bool b = true, bool s = true, ParentPublicationConsent? c = null) => throw new NotSupportedException();
        public Task<RemoveFeatureSummary> GetRemoveFeatureSummaryAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<RemoveFeaturePlan> AnalyzeRemoveFeatureAsync(WorkspaceFeatureContextId c, CancellationToken t = default, IProgress<OperationProgress>? p = null) => throw new NotSupportedException();
        public Task<OperationResult> RemoveFeatureAsync(WorkspaceFeatureContextId c, RemoveFeatureOptions o, IProgress<OperationProgress>? p = null, CancellationToken t = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkspaceFeatureContextInfo>> ListFeaturesAsync(int w, CancellationToken t = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, string?>> GetParentBranchNamesByRepositoryIdAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<bool> IsRemoveIncompleteAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<FeatureStatusSnapshot?> GetFeatureStatusAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<RepairFeatureResult> RepairFeatureAsync(WorkspaceFeatureContextId c, IProgress<OperationProgress>? p = null, CancellationToken t = default, bool w = true) => throw new NotSupportedException();
        public Task<RepairFeatureResult?> GetRepairRefusalAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<FeatureAdditionResult?> AnswerAdditionWithoutLockAsync(int w, WorkspaceFeatureContextId c, IReadOnlyCollection<int> r, CancellationToken t = default) => throw new NotSupportedException();
        public Task<FeatureAdditionResult> AddRepositoriesAsync(int w, WorkspaceFeatureContextId c, IReadOnlyCollection<int> r, bool b, IProgress<OperationProgress>? p = null, CancellationToken t = default) => throw new NotSupportedException();
        public Task<RollbackFeatureResult> RollbackFeatureAsync(WorkspaceFeatureContextId c, IProgress<OperationProgress>? p = null, CancellationToken t = default) => throw new NotSupportedException();
    }
}
