using System.Data.Common;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Manifest;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Tests;

/// <summary>Records which repositories were asked to be read again, and reads none.</summary>
public sealed class RecordingStateReconciler : IRepositoryStateReconciler
{
    public System.Collections.Concurrent.ConcurrentQueue<(int ContextId, int RepositoryId)> Requests { get; } = new();

    public bool Request(int workspaceId, GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, int repositoryId, string reason)
    {
        Requests.Enqueue((contextId.Value, repositoryId));
        return true;
    }
}

/// <summary>
/// Real DI container over an in-memory SQLite database (or a file, when a test asks for one), used by the write-side tests
/// (sync command handling, return-to-default persistence, PR refresh). The only substituted
/// dependencies are the worker transport and the SignalR hub, so the services under test run
/// their production code paths against a real EF Core model.
/// </summary>
public sealed class SyncStateTestContext : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly DirectoryInfo? _directory;

    public FakeWorkerBridge WorkerBridge { get; }
    public FakeHubContext<WorkspaceSyncHub> HubContext { get; }
    public int WorkspaceId { get; private set; }
    public int RepositoryId { get; private set; }
    public int WorkspaceRepositoryId { get; private set; }

    private SyncStateTestContext(SqliteConnection connection, ServiceProvider provider, FakeWorkerBridge workerBridge, FakeHubContext<WorkspaceSyncHub> hubContext, DirectoryInfo? directory)
    {
        _directory = directory;
        _connection = connection;
        _provider = provider;
        WorkerBridge = workerBridge;
        HubContext = hubContext;
    }

    /// <param name="isInFile">
    /// A WAL file with the options of the App, for a test in which something reads while something else writes. In memory a read waits for the
    /// writer and fails after five seconds ("database table is locked"), which no database of the App does.
    /// </param>
    public static async Task<SyncStateTestContext> CreateAsync(
        string? userToken = null,
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureDb = null,
        bool isInFile = false)
    {
        var directory = isInFile ? Directory.CreateTempSubdirectory("graymoon-db-") : null;
        // One SqliteConnection cannot serve the parallel writes Feature removal makes. A shared-cache
        // memory database gives every context its own connection, and this connection keeps the database alive.
        var connectionString = directory is not null
            ? AppDatabase.WithDefaults($"Data Source={Path.Combine(directory.FullName, "graymoon.db")}")
            : $"Data Source=file:gm{Guid.NewGuid():N}?mode=memory&cache=shared;Pooling=False;Default Timeout=5";
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        TestDatabaseSchema.CopyInto(connection);
        if (directory is not null)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL;";
            await command.ExecuteNonQueryAsync();
        }

        var workerBridge = new FakeWorkerBridge();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<WorkspaceOptions>(o => o.MaxParallelOperations = 4);
        services.AddSingleton<IGitHubRateLimitTracker, GitHubRateLimitTracker>();
        services.AddSingleton<IGitHubETagCache, GitHubETagCache>();
        services.AddSingleton<IGitHubApiUsageRecorder, FakeGitHubApiUsageRecorder>();
        services.AddSingleton(new HttpClient());
        services.AddSingleton<IWorkerBridge>(workerBridge);
        services.AddSingleton<IHubContext<WorkspaceSyncHub>>(hubContext);

        void ConfigureDb(DbContextOptionsBuilder o)
        {
            o.UseSqlite(connectionString);
            o.AddInterceptors(SqliteBusyTimeoutInterceptor.Instance);
            configureDb?.Invoke(o);
        }

        if (directory is null)
        {
            services.AddDbContext<AppDbContext>(ConfigureDb, ServiceLifetime.Scoped);
            services.AddDbContextFactory<AppDbContext>(ConfigureDb, ServiceLifetime.Singleton);
        }
        else
        {
            services.AddSingleton(sp => new DatabaseWriteGate(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<DatabaseWriteGate>>(), () => null));
            services.AddDbContextFactory<AppDbContext>((sp, o) =>
            {
                o.UseAppDatabase(connectionString, sp.GetRequiredService<DatabaseWriteGate>());
                configureDb?.Invoke(o);
            });
            services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        }

        services.AddSingleton<IWorkspaceGitChangesNotifier, WorkspaceGitChangesNotifier>();
        services.AddSingleton<IWorkspaceGitChangesMonitoringPause>(sp => new WorkspaceGitChangesMonitoringPause(
            sp.GetRequiredService<IGitChangesAuditScheduler>, sp.GetRequiredService<ILogger<WorkspaceGitChangesMonitoringPause>>()));
        services.AddSingleton<WorkspaceGitChangesListening>();
        services.AddSingleton<RecordingAuditScheduler>();
        services.AddSingleton<IGitChangesAuditScheduler>(sp => sp.GetRequiredService<RecordingAuditScheduler>());
        services.AddScoped<AppSettingRepository>();
        services.AddScoped<ConnectorRepository>();
        services.AddScoped<GitHubRepositoryRepository>();
        services.AddScoped<WorkspaceRepository>();
        services.AddScoped<WorkspaceProjectRepository>();
        services.AddScoped<WorkspacePullRequestRepository>();
        services.AddScoped<WorkspaceFileVersionConfigRepository>();
        services.AddScoped<WorkspaceRepositoryCustomDependencyRepository>();

        services.AddScoped<WorkspaceService>();
        services.AddScoped<IWorkspaceCapabilitiesResolver, WorkspaceCapabilitiesResolver>();
        services.AddScoped<IWorkspaceFeatureContextResolver, WorkspaceFeatureContextResolver>();
        services.AddScoped<IWorkspaceContextPathResolver, WorkspaceContextPathResolver>();
        services.AddScoped<IWorkspaceSelectedFeatureContextService, WorkspaceSelectedFeatureContextService>();
        services.AddScoped<IWorkspaceHookContextAttributor, WorkspaceHookContextAttributor>();
        services.AddScoped<FeatureAdmissionService>();
        services.AddScoped<IWorkspaceFeatureOperations, WorkspaceFeatureOperations>();
        services.AddScoped<IWorkspaceExternalWorktreeOperations, WorkspaceExternalWorktreeOperations>();
        services.AddSingleton<WorkerConnectionTracker>();
        services.AddSingleton<FeatureFinalizationCoordinator>();
        services.AddSingleton<GrayMoon.App.Services.Ai.CursorCliChoice>();
        services.AddSingleton<HostInfoCache>();
        services.AddSingleton<IWorkspaceFeatureReconciler, WorkspaceFeatureReconciler>();
        services.AddSingleton<WorkspaceOperationRunner>();
        services.AddSingleton<IWorkspaceOperationRunner>(sp => sp.GetRequiredService<WorkspaceOperationRunner>());
        services.AddSingleton<GrayMoon.App.Services.Operations.OperationHoldStore>();
        services.AddSingleton<GrayMoon.App.Services.Operations.OperationApprovalStore>();
        services.AddSingleton<GrayMoon.App.Services.Operations.MergeAuthorizationStore>();
        services.AddSingleton<GrayMoon.App.Services.Operations.WorkAuthorizationStore>();
        services.AddSingleton<GrayMoon.App.Services.Operations.RemovedContextApprovals>();
        services.AddSingleton<OperationCoordinator>();
        services.AddSingleton<IWorkspaceOperationLock>(sp => sp.GetRequiredService<OperationCoordinator>());
        services.AddSingleton<IWorkspaceRemoteRefresh, WorkspaceRemoteRefresh>();
        services.AddSingleton<IMainCheckoutsPull, MainCheckoutsPull>();
        services.AddScoped<GitHubService>();
        services.AddScoped<GitHubPullRequestService>();
        services.AddScoped<GrayMoon.App.Services.GitProviders.GitHubGitProvider>();
        services.AddScoped<GrayMoon.App.Services.GitProviders.IGitProviderResolver, GrayMoon.App.Services.GitProviders.GitProviderResolver>();
        services.AddScoped<GitHubPullRequestMergeService>();
        services.AddScoped<WorkspacePullRequestService>();
        services.AddScoped<RepositoryBranchWriter>();
        services.AddScoped<WorkspaceRepositoryStateWriter>();
        services.AddSingleton<RepositoryStateFreshness>();
        services.AddSingleton<RecordingStateReconciler>();
        services.AddSingleton<IRepositoryStateReconciler>(sp => sp.GetRequiredService<RecordingStateReconciler>());
        services.AddSingleton<GrayMoon.Application.Repositories.Policy.IWorkspaceRepositoryOperationPolicy, GrayMoon.App.Services.Policy.WorkspaceRepositoryOperationPolicyService>();
        services.AddScoped<GrayMoon.App.Services.Policy.ReferenceActivationChecker>();
        services.AddSingleton<GrayMoon.App.Services.Policy.ReferenceRevisionRecorder>();
        services.AddScoped<GrayMoon.App.Services.Policy.IRepositoryArchiveProbe, GrayMoon.App.Services.Policy.GitHubRepositoryArchiveProbe>();
        services.AddScoped<GrayMoon.App.Services.Policy.ArchivedRepositoryVerifier>();
        services.AddScoped<GrayMoon.Application.Workspaces.IWorkspaceReferenceOperations, GrayMoon.App.Services.Application.WorkspaceReferenceOperations>();
        services.AddScoped<WorkspaceStateRecomputeScope>();
        services.AddScoped<WorkspaceDependencyService>();
        // Effective versions (resolver, start check, registry verifier). A test that reaches a registry replaces the
        // HttpClient; without a recorded branch point nothing here calls the Worker or a registry.
        services.AddScoped<GrayMoon.App.Services.Connectors.NuGetService>();
        services.AddScoped<GrayMoon.App.Services.Connectors.PackageRegistrySyncService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<GrayMoon.App.Services.Versions.PackageAvailabilityCache>();
        services.AddSingleton<GrayMoon.App.Services.Versions.BranchPointVersionCache>();
        services.AddScoped<GrayMoon.App.Services.Versions.PackageAvailabilityVerifier>();
        services.AddScoped<GrayMoon.App.Services.Versions.EffectiveVersionResolver>();
        services.AddScoped<GrayMoon.App.Services.Versions.EffectiveVersionStartCheck>();
        // Per-host singleton: parallel tests seed workspace id 1 in separate DBs and must not share the process
        // coalescer key, or one fixture can swallow the other's CheckFileVersions call.
        services.AddSingleton<FileVersionCheckCoalescer>();
        services.AddScoped<WorkspaceFileVersionService>();
        services.AddSingleton<IWorkspaceManifestFile, WorkspaceManifestFile>();
        services.AddScoped<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService, GrayMoon.App.Services.WorkspaceManifest.WorkspaceManifestService>();
        services.AddScoped<WorkspaceGitService>();
        services.AddScoped<ConnectorHealthService>();
        services.AddScoped<WorkspaceCommitSyncHandler>();
        services.AddScoped<IWorkspaceRepositoryLinkListQueryService, WorkspaceRepositoryLinkListQueryService>();
        services.AddScoped<WorkspaceRepositoryLinkListQueryService>();
        services.AddScoped<WorkspaceSyncHandler>();
        services.AddScoped<SyncCommandHandler>();
        services.AddScoped<ISyncNotificationHandler>(sp => sp.GetRequiredService<SyncCommandHandler>());
        // Per-host singleton, like the file-version check coalescer below.
        services.AddSingleton<SyncRecomputeCoalescer>();
        services.AddScoped<WorkspaceBranchUpdateHandler>();
        services.AddScoped<IFeatureBranchGuard, FeatureBranchGuard>();
        services.AddScoped<IWorkspaceBranchOperations, WorkspaceBranchOperations>();

        // Last registration wins for GetRequiredService; tests can replace path resolution, etc.
        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider();

        var ctx = new SyncStateTestContext(connection, provider, workerBridge, hubContext, directory);
        await ctx.SeedAsync(userToken);
        return ctx;
    }

    /// <summary>As <see cref="CreateAsync"/>, with a GitHub that answers every pull request lookup with "there is none".</summary>
    public static Task<SyncStateTestContext> CreateWithoutPullRequestsAsync(Action<IServiceCollection>? configureServices = null) =>
        CreateAsync("test-token", services =>
        {
            services.AddSingleton(new HttpClient(new NoPullRequestsGitHub()));
            configureServices?.Invoke(services);
        });

    private sealed class NoPullRequestsGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isList = request.RequestUri!.AbsolutePath.EndsWith("/pulls", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(isList ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.NotFound)
            {
                Content = new StringContent(isList ? "[]" : "{}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private async Task SeedAsync(string? userToken)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var connector = new Connector
        {
            ConnectorName = "github-prod",
            ConnectorType = ConnectorType.GitHub,
            ApiBaseUrl = "https://api.github.com",
            IsActive = true,
            IsHealthy = true,
            UserToken = userToken,
        };
        db.Connectors.Add(connector);
        await db.SaveChangesAsync();

        var repository = new Repository
        {
            ConnectorId = connector.ConnectorId,
            RepositoryName = "graymoon-api",
            OrgName = "acme",
            Visibility = "Public",
            CloneUrl = "https://github.com/acme/graymoon-api.git",
        };
        db.Repositories.Add(repository);
        await db.SaveChangesAsync();

        var workspace = new Workspace { Name = "test-ws", RootPath = @"C:\gm-test-root" };
        db.Workspaces.Add(workspace);
        db.Settings.Add(new Setting
        {
            Key = AppSettingRepository.FeatureStorageRootPathKey,
            Value = @"C:\Users\test\.graymoon",
        });
        await db.SaveChangesAsync();

        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = workspace.WorkspaceId,
            RepositoryId = repository.RepositoryId,
            GitVersion = "1.0.0",
            BranchName = "feature/x",
            DefaultBranchName = "main",
            OutgoingCommits = 3,
            IncomingCommits = 2,
            DefaultBranchAheadCommits = 4,
            DefaultBranchBehindCommits = 5,
            BranchHasUpstream = true,
            SyncStatus = RepoSyncStatus.InSync,
            RepositoryType = ProjectType.Library,
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();

        await Migrations.MigrateWorkspaceFeatureContextSchemaAsync(db);

        WorkspaceId = workspace.WorkspaceId;
        RepositoryId = repository.RepositoryId;
        WorkspaceRepositoryId = link.WorkspaceRepositoryId;
    }

    public AsyncServiceScope CreateScope() => _provider.CreateAsyncScope();

    public T Resolve<T>() where T : notnull => _provider.GetRequiredService<T>();

    /// <summary>
    /// The seeded workspace carries the model defaults (Basic, no versioning, no CI), which persist no
    /// project state. Tests of .NET project and dependency behaviour switch to the migrated .NET triple.
    /// </summary>
    public async Task UseDotNetDependencyProfileAsync()
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var workspace = await db.Workspaces.FirstAsync(w => w.WorkspaceId == WorkspaceId);
        workspace.Type = WorkspaceType.DotNetDependency;
        workspace.VersioningMode = WorkspaceVersioningMode.GitVersion;
        workspace.CiProvider = WorkspaceCiProvider.GitHubActions;
        await db.SaveChangesAsync();
    }

    /// <summary>Reads the link fresh from its own context so tests never assert against a tracked instance the service under test still holds.</summary>
    public async Task<WorkspaceRepositoryLink> ReadLinkAsync()
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        return await db.WorkspaceRepositories
            .AsNoTracking()
            .FirstAsync(wr => wr.WorkspaceId == WorkspaceId && wr.RepositoryId == RepositoryId);
    }

    public async Task<List<RepositoryBranch>> ReadBranchesAsync()
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        return await db.RepositoryBranches
            .AsNoTracking()
            .Where(rb => rb.WorkspaceRepositoryId == WorkspaceRepositoryId)
            .ToListAsync();
    }

    public async Task<List<WorkspaceProject>> ReadProjectsAsync()
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        return await db.WorkspaceProjects
            .AsNoTracking()
            .Where(p => p.WorkspaceId == WorkspaceId && p.RepositoryId == RepositoryId)
            .ToListAsync();
    }

    public async Task<List<ProjectDependency>> ReadDependenciesAsync()
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        return await db.ProjectDependencies
            .AsNoTracking()
            .Include(d => d.DependentProject)
            .Include(d => d.ReferencedProject)
            .Where(d => d.DependentProject != null && d.DependentProject.WorkspaceId == WorkspaceId)
            .ToListAsync();
    }

    public async Task<WorkspaceRepositoryPullRequest?> ReadPullRequestAsync()
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        return await db.Set<WorkspaceRepositoryPullRequest>()
            .AsNoTracking()
            .FirstOrDefaultAsync(pr => pr.WorkspaceRepositoryId == WorkspaceRepositoryId);
    }

    public async Task MutateLinkAsync(Action<WorkspaceRepositoryLink> mutate)
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var link = await db.WorkspaceRepositories
            .FirstAsync(wr => wr.WorkspaceId == WorkspaceId && wr.RepositoryId == RepositoryId);
        mutate(link);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Stores <paramref name="status"/> as the repository's sync status, on the link and on every state row it has:
    /// the starting point of a test about a repository that is not in sync yet.
    /// </summary>
    public async Task SetStoredSyncStatusAsync(RepoSyncStatus status)
    {
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.WorkspaceRepositories
            .Where(wr => wr.WorkspaceRepositoryId == WorkspaceRepositoryId)
            .ExecuteUpdateAsync(s => s.SetProperty(wr => wr.SyncStatus, status));
        await db.WorkspaceRepositoryContextStates
            .Where(s => s.WorkspaceRepositoryId == WorkspaceRepositoryId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SyncStatus, status));
    }

    public async Task<WorkspaceFeatureContextId> GetSpecialContextIdAsync()
    {
        await using var scope = CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
        return await resolver.GetOrCreateSpecialWorkspaceContextIdAsync(WorkspaceId);
    }

    /// <summary>
    /// Stores the canned <c>GetHeadCommits</c> answer (commit, branch, tag per repository name) as the special
    /// Workspace's state, as a Sync or a hook would have. Create Feature compares its HEAD snapshot with that
    /// state and synchronizes a repository that differs, so a test of anything else in Create starts from a
    /// Workspace whose stored state is current. Call it after the response is registered.
    /// </summary>
    public async Task StoreHeadSnapshotAsCurrentStateAsync()
    {
        var canned = WorkerBridge.Peek(WorkerHubMethods.GetHeadCommits)
            ?? throw new InvalidOperationException("Register the GetHeadCommits response first.");
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(canned.Data);
        var commits = ReadNameMap(payload, "commits");
        var branches = ReadNameMap(payload, "branches");
        var tags = ReadNameMap(payload, "tags");

        var specialId = await GetSpecialContextIdAsync();
        var factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var links = await db.WorkspaceRepositories
            .Include(l => l.Repository)
            .Where(l => l.WorkspaceId == WorkspaceId)
            .ToListAsync();
        var states = await db.WorkspaceRepositoryContextStates
            .Where(s => s.WorkspaceFeatureContextId == specialId.Value)
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId);
        foreach (var link in links)
        {
            var name = link.Repository?.RepositoryName;
            if (name is null || !commits.TryGetValue(name, out var commit))
                continue;

            if (!states.TryGetValue(link.WorkspaceRepositoryId, out var state))
            {
                state = new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = specialId.Value,
                    WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                    SyncStatus = link.SyncStatus,
                };
                db.WorkspaceRepositoryContextStates.Add(state);
            }

            state.HeadCommit = commit;
            state.BranchName = branches.GetValueOrDefault(name);
            state.CheckedOutTag = tags.GetValueOrDefault(name);
        }

        await db.SaveChangesAsync();
    }

    private static Dictionary<string, string> ReadNameMap(System.Text.Json.JsonElement payload, string propertyName)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (payload.ValueKind != System.Text.Json.JsonValueKind.Object)
            return map;

        foreach (var property in payload.EnumerateObject())
        {
            if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != System.Text.Json.JsonValueKind.Object)
                continue;

            foreach (var entry in property.Value.EnumerateObject())
            {
                if (entry.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    map[entry.Name] = entry.Value.GetString()!;
            }
        }

        return map;
    }

    public IReadOnlyList<(string Method, object?[] Args)> Broadcasts => HubContext.ClientsImpl.AllProxy.Sent;

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
        if (_directory is null)
            return;
        // The bridge of Branch Activity does not wait for its read when it is closed: it cancels it and drops the answer. SQLite ends the query it is
        // in first, and gives the connection back to the pool after that.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            SqliteConnection.ClearPool(_connection);
            try
            {
                _directory.Delete(recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50);
            }
        }
    }
}

/// <summary>
/// Matches the application's per-connection busy timeout. The pragma is not stored in the database, so every
/// connection has to set it or a second writer fails at once with "database is locked".
/// </summary>
file sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
{
    public static readonly SqliteBusyTimeoutInterceptor Instance = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Worker transport stub. Tests register a canned response per command name; unregistered commands fail like a disconnected worker would.</summary>
/// <summary>Answers the App as the Worker does: see <see cref="WorkerAnswers.AsSent"/>.</summary>
public sealed class FakeWorkerBridge : IWorkerBridge
{
    private readonly Dictionary<string, Func<object, WorkerCommandResponse>> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<object, CancellationToken, Task<WorkerCommandResponse>>> _asyncHandlers = new(StringComparer.OrdinalIgnoreCase);

    public bool IsWorkerConnected { get; set; } = true;
    public Recorded<(string Command, object Args)> Calls { get; } = new();

    public void Respond(string command, object? data, bool success = true, string? error = null)
        => _handlers[command] = _ => new WorkerCommandResponse(success, data, error);

    public void Respond(string command, Func<object, WorkerCommandResponse> handler)
        => _handlers[command] = handler;

    public void RespondAsync(string command, Func<object, CancellationToken, Task<WorkerCommandResponse>> handler)
        => _asyncHandlers[command] = handler;

    /// <summary>The canned response of a command registered with <see cref="Respond(string, object?, bool, string?)"/>, without recording a call. Null when none is registered.</summary>
    public WorkerCommandResponse? Peek(string command)
        => _handlers.TryGetValue(command, out var handler) ? WorkerAnswers.AsSent(handler(new { })) : null;

    public async Task<WorkerCommandResponse> SendCommandAsync(string command, object args, CancellationToken cancellationToken = default)
    {
        Calls.Add((command, args));
        if (_asyncHandlers.TryGetValue(command, out var asyncHandler))
            return WorkerAnswers.AsSent(await asyncHandler(args, cancellationToken));
        if (_handlers.TryGetValue(command, out var handler))
            return WorkerAnswers.AsSent(handler(args));
        return new WorkerCommandResponse(false, null, $"No canned response for '{command}'.");
    }
}
