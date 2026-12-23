using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Operations;

/// <summary>Two Workspaces with a Feature each, one connected client, MCP on, and the stores an agent's requests go to.</summary>
internal sealed class AgentDecisionTestContext : IAsyncDisposable
{
    public const string Client = "Claude Code on this computer";

    private readonly SyncStateTestContext _context;
    private readonly AsyncServiceScope _scope;

    private AgentDecisionTestContext(SyncStateTestContext context, ManualClock clock, FakeHubContext<DesktopNotificationHub> desktop)
    {
        _context = context;
        _scope = context.CreateScope();
        Clock = clock;
        Desktop = desktop;
    }

    public ManualClock Clock { get; }
    public FakeHubContext<DesktopNotificationHub> Desktop { get; }
    public int GrantId { get; private set; }
    public (int WorkspaceId, WorkspaceFeatureContextId Feature) A { get; private set; }
    public (int WorkspaceId, WorkspaceFeatureContextId Feature) B { get; private set; }

    /// <summary>The services of one browser tab.</summary>
    public IServiceProvider Tab => _scope.ServiceProvider;

    public OperationApprovalStore Approvals => _context.Resolve<OperationApprovalStore>();
    public MergeAuthorizationStore Merges => _context.Resolve<MergeAuthorizationStore>();
    public WorkAuthorizationStore Work => _context.Resolve<WorkAuthorizationStore>();
    public OperationHoldStore Holds => _context.Resolve<OperationHoldStore>();
    public Services.Jobs.OperationCoordinator Operations => _context.Resolve<Services.Jobs.OperationCoordinator>();
    public McpAccessState McpAccess => _context.Resolve<McpAccessState>();
    public AiOperationsControls Controls => Tab.GetRequiredService<AiOperationsControls>();

    public T Create<T>() => ActivatorUtilities.CreateInstance<T>(_context.Resolve<IServiceProvider>());

    /// <summary>The hub as SignalR makes it for one call of the connection <paramref name="connectionId"/>.</summary>
    public DesktopNotificationHub CreateHub(AgentDecisionDesktopNotifier notifier, string connectionId) =>
        new(new DesktopWorkspaceContextTracker(), new DesktopTopBarState(), Tab.GetRequiredService<Repositories.AppSettingRepository>(),
            new Services.Worker.WorkerUpgradeStartupPrompt(), _context.Resolve<Services.Worker.WorkerConnectionTracker>(), notifier, _context.WorkerBridge)
        {
            Context = new HubConnection(connectionId),
            Clients = new HubCallers(),
        };

    private sealed class HubConnection(string connectionId) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort()
        {
        }
    }

    /// <summary>What the hub says to its caller goes to a proxy of its own, not among the notifications.</summary>
    private sealed class HubCallers : IHubCallerClients
    {
        private readonly FakeHubClients _clients = new();

        public IClientProxy Caller => _clients.All;
        public IClientProxy Others => _clients.All;
        public IClientProxy OthersInGroup(string groupName) => _clients.All;
        public IClientProxy All => _clients.All;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _clients.All;
        public IClientProxy Client(string connectionId) => _clients.All;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _clients.All;
        public IClientProxy Group(string groupName) => _clients.All;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _clients.All;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => _clients.All;
        public IClientProxy User(string userId) => _clients.All;
        public IClientProxy Users(IReadOnlyList<string> userIds) => _clients.All;
    }

    public static async Task<AgentDecisionTestContext> CreateAsync()
    {
        var clock = new ManualClock();
        var desktop = new FakeHubContext<DesktopNotificationHub>();
        var context = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IHubContext<DesktopNotificationHub>>(desktop);
            services.AddSingleton<IComponentActivator>(new StubbingComponentActivator(typeof(WorkspaceContextBar)));
            services.AddSingleton<NavigationManager, FixedNavigation>();
            services.AddScoped<WorkspaceContextNavigationService>();
            services.AddScoped<IToastService, ToastService>();
            services.AddScoped<MessageCornerService>();
            services.AddSingleton<OperationApprovalStore>();
            services.AddSingleton<OperationHoldStore>();
            services.AddSingleton<MergeAuthorizationStore>();
            services.AddSingleton<WorkAuthorizationStore>();
            services.AddSingleton<OperationJournal>();
            services.AddSingleton<McpGrantStore>();
            services.AddSingleton<McpCiWaits>();
            services.AddSingleton<McpAccessState>();
            services.AddScoped<AiOperationsControls>();
            services.AddScoped<ClosedAgentDecisionCards>();
        });
        var result = new AgentDecisionTestContext(context, clock, desktop);
        await using (var db = await context.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var other = new Workspace { Name = "Beta" };
            db.Workspaces.Add(other);
            await db.SaveChangesAsync();
            async Task<WorkspaceFeatureContextId> AddFeatureAsync(int workspaceId, string name)
            {
                var row = new WorkspaceFeatureContext
                {
                    WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature,
                    WorkspaceFeature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = name, LifecycleState = WorkspaceFeatureLifecycleState.Ready },
                };
                db.WorkspaceFeatureContexts.Add(row);
                await db.SaveChangesAsync();
                return new WorkspaceFeatureContextId(row.WorkspaceFeatureContextId);
            }

            result.A = (context.WorkspaceId, await AddFeatureAsync(context.WorkspaceId, "orders"));
            result.B = (other.WorkspaceId, await AddFeatureAsync(other.WorkspaceId, "billing"));
        }

        var (grant, _) = await context.Resolve<McpGrantStore>().CreateAsync("claude", McpCapabilities.Default, maxCapabilities: McpCapabilities.Commit | McpCapabilities.RemotePush);
        result.GrantId = grant.GrantId;
        result.McpAccess.SetForTest(true);
        return result;
    }

    public async Task RenameAsync((int WorkspaceId, WorkspaceFeatureContextId Feature) place, string workspace, string feature)
    {
        await using var db = await _context.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        (await db.Workspaces.SingleAsync(w => w.WorkspaceId == place.WorkspaceId)).Name = workspace;
        (await db.WorkspaceFeatures.SingleAsync(x => x.WorkspaceId == place.WorkspaceId)).Name = feature;
        await db.SaveChangesAsync();
    }

    public Task<OperationApproval> RequestApprovalAsync((int WorkspaceId, WorkspaceFeatureContextId Feature) place, string summary = "Remove the Feature and its branches") =>
        Approvals.RequestAsync(GrantId, "feature.remove", OperationScope.Context(place.WorkspaceId, place.Feature), "args", "evidence", summary);

    public Task<MergeAuthorization> RequestMergeAsync((int WorkspaceId, WorkspaceFeatureContextId Feature) place) =>
        Merges.RequestAsync(GrantId, place.WorkspaceId, place.Feature, [3], null, TestMergeMethods.Methods([3], MergeMethod.Merge), 10, true,
            ["3|example-core|head|aaaa"], "Merge example-core #7");

    public async Task<WorkAuthorization> RequestWorkAsync((int WorkspaceId, WorkspaceFeatureContextId Feature) place, string? note = null) =>
        (await Work.RequestAsync(GrantId, place.WorkspaceId, place.Feature, McpCapabilities.Commit | McpCapabilities.RemotePush, note, null)).Authorization;

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _context.DisposeAsync();
    }

    private sealed class FixedNavigation : NavigationManager
    {
        public FixedNavigation() => Initialize("http://localhost/", "http://localhost/workspaces/1/changes");

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }
}
