using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Desktop;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Ai;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Connectors;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Security;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Common.Manifest;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App;

/// <summary>
/// Every service registration of the App, kept out of Program.cs so a test can build the same container
/// with scope and build validation on (see ServiceContainerConventionTests).
/// </summary>
public static class GrayMoonServiceRegistration
{
    /// <param name="connectionString">The SQLite connection string after Program.cs added its defaults.</param>
    public static IServiceCollection AddGrayMoonServices(this IServiceCollection services, IConfiguration configuration, string connectionString)
    {
        services.Configure<WorkspaceOptions>(configuration.GetSection("Workspace"));
        services.Configure<GitChangesOptions>(configuration.GetSection("GitChanges"));
        // Legacy section name (before the Agent -> Worker rename) is applied first so an existing override keeps
        // working; the current section wins when both are set.
        services.Configure<WorkerBridgeOptions>(configuration.GetSection(WorkerBridgeOptions.LegacySectionName));
        services.Configure<WorkerBridgeOptions>(configuration.GetSection(WorkerBridgeOptions.SectionName));
        services.Configure<SecurityOptions>(configuration.GetSection(SecurityOptions.SectionName));
        services.Configure<AiGenerationOptions>(configuration.GetSection(AiGenerationOptions.SectionName));

        // Add services to the container.
        services.AddRazorComponents()
            .AddInteractiveServerComponents();

        // Default SignalR incoming message limit is 32KB. SyncRepository ResponseCommand carries branch lists
        // plus full .csproj/package graphs; larger repos exceed that and the server closes the connection,
        // which surfaces on the worker as HubException during InvokeAsync (not a git failure).
        // SyncCommand no longer awaits worker responses inline - it enqueues to WorkerSyncNotificationQueue and
        // returns immediately - so the default MaximumParallelInvocationsPerClient = 1 is sufficient.
        services.AddSignalR(options =>
        {
            options.MaximumReceiveMessageSize = 10 * 1024 * 1024;
        });

        // AddDbContext + AddDbContextFactory together fails on EF Core 10 (scoped
        // IDbContextOptionsConfiguration resolved from the root provider). Register the
        // factory only, then supply scoped AppDbContext instances from it.
        // Every context waits for the same write lease, one per container (DatabaseWriteGate).
        services.AddSingleton(sp => new DatabaseWriteGate(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DatabaseWriteGate>>(),
            () => OperationAmbient.Current is { } operation ? $"operation {operation.OperationKind} ({operation.Id})" : null));
        services.AddDbContextFactory<AppDbContext>((sp, options) =>
            options.UseAppDatabase(connectionString, sp.GetRequiredService<DatabaseWriteGate>()));
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        services.AddScoped<ConnectorRepository>();
        services.AddScoped<GitHubRepositoryRepository>();
        services.AddScoped<WorkspaceProjectRepository>();
        services.AddScoped<WorkspaceFileRepository>();
        services.AddScoped<WorkspaceFileVersionConfigRepository>();
        services.AddScoped<WorkspaceRepositoryCustomDependencyRepository>();
        services.AddScoped<WorkspaceRepository>();
        services.AddScoped<AppSettingRepository>();
        services.AddScoped<NavbarCollapseService>();
        services.AddSingleton<DesktopTopBarState>();
        services.AddSingleton<WorkerConnectionTracker>();
        services.AddSingleton<WorkerUpgradeStartupPrompt>();
        services.AddScoped<HostPrerequisiteInstallService>();
        services.AddScoped<HostPrerequisiteRequirementsProvider>();
        services.AddScoped<WorkerInstallService>();
        services.AddScoped<WorkerRestartService>();
        services.AddScoped<DesktopSignInStartupClient>();
        services.AddHostedService<WorkerUpdateDesktopNotifier>();
        services.AddSingleton<WorkerQueueStateService>();
        services.AddSingleton<AppBackgroundWorkStateService>();
        services.AddSingleton<WorkerCommandActivity>();
        services.AddSingleton<WorkerCommandCancelSender>();
        services.AddSingleton<LateMergeFailures>();
        services.AddSingleton<OverlayCommandTerminalService>();
        services.AddScoped<IToastService, ToastService>();
        services.AddScoped<MessageCornerService>();
        services.AddScoped<WorkerNoticeService>();
        services.AddSingleton<MatrixOverlayPreferenceService>();
        services.AddSingleton<CommandTerminalOverlayPreferenceService>();
        services.AddSingleton<MergePullRequestReturnToDefaultPreferenceService>();
        services.AddSingleton<LoadingOverlayUiSettingsService>();
        services.AddSingleton<IGitHubRateLimitTracker, GitHubRateLimitTracker>();
        services.AddSingleton<GrayMoon.App.Services.GitHub.GitHubSsoRequirementStore>();
        services.AddSingleton<IGitHubETagCache, GitHubETagCache>();
        services.AddSingleton<IGhaLiveFeedJobsCache, GhaLiveFeedJobsCache>();
        services.AddSingleton<IGitHubApiUsageRecorder, GitHubApiUsageRecorder>();
        services.AddHostedService<GitHubApiUsageLoggerBackgroundService>();
        services.AddScoped<SyncCommandHandler>();
        services.AddScoped<ISyncNotificationHandler>(sp => sp.GetRequiredService<SyncCommandHandler>());
        services.AddScoped<IWorkerBridge, WorkerBridge>();
        services.AddScoped<WorkspaceService>();
        services.AddScoped<IWorkspaceFeatureContextResolver, WorkspaceFeatureContextResolver>();
        services.AddScoped<IWorkspaceCapabilitiesResolver, WorkspaceCapabilitiesResolver>();
        services.AddScoped<IWorkspacePageAccessResolver, WorkspacePageAccessResolver>();
        services.AddScoped<IWorkspaceContextPathResolver, WorkspaceContextPathResolver>();
        services.AddScoped<IWorkspaceSelectedFeatureContextService, WorkspaceSelectedFeatureContextService>();
        services.AddScoped<IWorkspaceHookContextAttributor, WorkspaceHookContextAttributor>();
        services.AddScoped<FeatureCodeGraphService>();
        services.AddScoped<WorkspaceCodeGraphActivation>();
        services.AddScoped<FeatureAdmissionService>();
        services.AddScoped<IWorkspaceFeatureOperations, WorkspaceFeatureOperations>();
        services.AddSingleton<IWorkspaceFeatureReconciler, WorkspaceFeatureReconciler>();
        services.AddHostedService(sp => (WorkspaceFeatureReconciler)sp.GetRequiredService<IWorkspaceFeatureReconciler>());
        services.AddHostedService<FeatureLeftoverCleanupService>();
        services.AddSingleton<FeatureRemovalQueue>();
        services.AddSingleton<IFeatureRemovalQueue>(sp => sp.GetRequiredService<FeatureRemovalQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<FeatureRemovalQueue>());
        services.AddSingleton<IWorkspaceRemoteRefresh, WorkspaceRemoteRefresh>();
        services.AddSingleton<IMainCheckoutsPull, MainCheckoutsPull>();
        services.AddScoped<IFeatureRemovalDeparture, FeatureRemovalDeparture>();
        services.AddSingleton<FeatureFolderCleanupService>();
        services.AddSingleton<IFeatureFolderCleanupService>(sp => sp.GetRequiredService<FeatureFolderCleanupService>());
        services.AddHostedService(sp => sp.GetRequiredService<FeatureFolderCleanupService>());
        services.AddScoped<WorkspaceContextNavigationService>();
        services.AddScoped<IWorkspaceExternalWorktreeOperations, WorkspaceExternalWorktreeOperations>();
        services.AddScoped<IWorkspaceNativeLaunchService, WorkspaceNativeLaunchService>();
        services.AddHttpContextAccessor();
        services.AddScoped<WorkspaceOpenInRecentTools>();
        services.AddScoped<AgentOpenInPreferences>();
        services.AddScoped<IWorkspaceBranchOccupancyService, WorkspaceBranchOccupancyService>();
        services.AddScoped<IFeatureBranchGuard, FeatureBranchGuard>();
        services.AddScoped<WorkspaceGitService>();
        services.AddScoped<ConnectorHealthService>();
        services.AddScoped<HomeNavAttentionMonitor>();
        services.AddScoped<GitHubRepositoryService>();
        services.AddScoped<IRepositoryCatalogRefresher>(provider => provider.GetRequiredService<GitHubRepositoryService>());
        services.AddScoped<IRepositoryListQueryService, RepositoryListQueryService>();
        services.AddScoped<IWorkspaceProjectListQueryService, WorkspaceProjectListQueryService>();
        services.AddScoped<IWorkspaceRepositoryLinkListQueryService, WorkspaceRepositoryLinkListQueryService>();
        services.AddMemoryCache();
        services.AddScoped<GitHubActionsService>();
        services.AddScoped<GhaWorkflowLiveFeedService>();
        services.AddScoped<GitHubPullRequestService>();
        services.AddScoped<GrayMoon.App.Services.GitProviders.GitHubGitProvider>();
        services.AddScoped<GrayMoon.App.Services.GitProviders.IGitProviderResolver, GrayMoon.App.Services.GitProviders.GitProviderResolver>();
        services.AddScoped<GitHubPullRequestMergeService>();
        services.AddScoped<WorkspacePullRequestRepository>();
        services.AddScoped<WorkspacePullRequestService>();
        services.AddScoped<RepositoryBranchWriter>();
        services.AddScoped<WorkspaceRepositoryStateWriter>();
        // Process-wide, not per circuit: the sync queue and every operation scope must see the same record.
        services.AddSingleton<RepositoryStateFreshness>();
        services.AddSingleton<RepositoryStateReconciler>();
        services.AddSingleton<IRepositoryStateReconciler>(sp => sp.GetRequiredService<RepositoryStateReconciler>());
        services.AddHostedService(sp => sp.GetRequiredService<RepositoryStateReconciler>());
        services.AddSingleton<IRepositoryStateDriftMonitor, RepositoryStateDriftMonitor>();
        services.AddSingleton<GrayMoon.Application.Repositories.Policy.IWorkspaceRepositoryOperationPolicy, GrayMoon.App.Services.Policy.WorkspaceRepositoryOperationPolicyService>();
        services.AddScoped<GrayMoon.App.Services.Policy.ReferenceActivationChecker>();
        services.AddScoped<GrayMoon.App.Services.Policy.ReferenceImportGuard>();
        services.AddSingleton<GrayMoon.App.Services.Policy.ReferenceRevisionRecorder>();
        services.AddScoped<GrayMoon.App.Services.Policy.IRepositoryArchiveProbe, GrayMoon.App.Services.Policy.GitHubRepositoryArchiveProbe>();
        services.AddScoped<GrayMoon.App.Services.Policy.ArchivedRepositoryVerifier>();
        services.AddScoped<WorkspaceStateRecomputeScope>();
        services.AddSingleton<SyncRecomputeCoalescer>();
        services.AddSingleton<FileVersionCheckCoalescer>();
        services.AddSingleton<FeatureFinalizationCoordinator>();
        services.AddSingleton<FeatureVersionStage>();
        services.AddScoped<WorkspaceActionRepository>();
        services.AddScoped<WorkspaceActionService>();
        services.AddScoped<GitHubActionsCiProvider>();
        services.AddScoped<IWorkspaceCiProviderResolver, WorkspaceCiProviderResolver>();
        services.AddScoped<PackageRegistrySyncService>();
        services.AddSingleton<GrayMoon.App.Services.Versions.PackageAvailabilityCache>();
        services.AddSingleton<GrayMoon.App.Services.Versions.BranchPointVersionCache>();
        services.AddScoped<GrayMoon.App.Services.Versions.PackageAvailabilityVerifier>();
        services.AddScoped<GrayMoon.App.Services.Versions.EffectiveVersionResolver>();
        services.AddScoped<GrayMoon.App.Services.Versions.EffectiveVersionStartCheck>();
        services.AddScoped<IWorkspaceFileSearchService, WorkspaceFileSearchService>();
        services.AddScoped<WorkspaceFileVersionService>();
        services.AddScoped<WorkspaceCommitSyncHandler>();
        services.AddScoped<WorkspaceBranchUpdateHandler>();
        services.AddScoped<WorkspaceSyncHandler>();
        services.AddScoped<DependencyUpdateOrchestrator>();
        services.AddScoped<IDependencyUpdateLane>(sp => sp.GetRequiredService<DependencyUpdateOrchestrator>());
        services.AddScoped<UpdateAndPushOrchestrator>();
        services.AddScoped<WorkspaceUpdateHandler>();
        services.AddScoped<PushOrchestrator>();
        services.AddScoped<WorkspacePushService>();
        services.AddScoped<IPushLane>(sp => sp.GetRequiredService<WorkspacePushService>());
        services.AddScoped<WorkspacePushHandler>();
        services.AddScoped<BasicGitPushStrategy>();
        services.AddScoped<DotNetDependencyPushStrategy>();
        services.AddScoped<WorkspacePushStrategySelector>();
        services.AddScoped<WorkspaceUndoPushHandler>();
        services.AddScoped<WorkspaceDependencyService>();
        services.AddScoped<WorkspacePendingActionsService>();
        services.AddScoped<AppActivityStateService>();
        services.AddScoped<IWorkspaceBranchOperations, WorkspaceBranchOperations>();
        services.AddScoped<IWorkspaceCatalogOperations, WorkspaceCatalogOperations>();
        services.AddScoped<IWorkspacePushOperations, WorkspacePushOperations>();
        services.AddScoped<IWorkspaceUpdateOperations, WorkspaceUpdateOperations>();
        services.AddScoped<IWorkspaceUpdateAndPushOperations, WorkspaceUpdateAndPushOperations>();
        services.AddScoped<IWorkspacePreparationOperations, WorkspacePreparationOperations>();
        services.AddScoped<IWorkspaceSyncOperations, WorkspaceSyncOperations>();
        services.AddScoped<IWorkspacePullRequestOperations, WorkspacePullRequestOperations>();
        services.AddScoped<IWorkspaceFileOperations, WorkspaceFileOperations>();
        services.AddScoped<IWorkspaceGitChangesOperations, WorkspaceGitChangesOperations>();
        services.AddScoped<GrayMoon.Application.Documents.IWorkspaceDocumentsOperations, WorkspaceDocumentsOperations>();
        services.AddSingleton<CursorCliChoice>();
        services.AddSingleton<HostInfoCache>();
        services.AddSingleton<AiProviderAvailabilityCache>();
        services.AddSingleton<AgentEnvironmentStore>();
        services.AddScoped<WorkspaceAiProviderPins>();
        services.AddSingleton<PullRequestEvidenceCache>();
        services.AddScoped<IWorkspaceAiGenerationOperations, WorkspaceAiGenerationOperations>();
        services.AddSingleton<IWorkspaceManifestFile, WorkspaceManifestFile>();
        services.AddScoped<GrayMoon.App.Services.WorkspaceManifest.WorkspaceLocalSettings>();
        services.AddScoped<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService, GrayMoon.App.Services.WorkspaceManifest.WorkspaceManifestService>();
        services.AddScoped<GrayMoon.Application.WorkspaceManifest.IWorkspaceIncomingRepositories, GrayMoon.App.Services.WorkspaceManifest.WorkspaceIncomingRepositories>();
        services.AddScoped<GrayMoon.App.Services.WorkspaceManifest.IRemoteWorkspaceManifestReader, GrayMoon.App.Services.WorkspaceManifest.GitHubRemoteWorkspaceManifestReader>();
        services.AddScoped<GrayMoon.Application.Workspaces.IRemoteRepositoryBranchReader, GrayMoon.App.Services.WorkspaceManifest.GitHubRemoteWorkspaceManifestReader>();
        services.AddScoped<WorkspaceRepositoryDetacher>();
        services.AddScoped<GrayMoon.App.Services.Application.WorkspaceRepositoryOperations>();
        services.AddScoped<IWorkspaceRepositoryOperations>(sp => sp.GetRequiredService<GrayMoon.App.Services.Application.WorkspaceRepositoryOperations>());
        services.AddScoped<IWorkspaceImportOperations>(sp => sp.GetRequiredService<GrayMoon.App.Services.Application.WorkspaceRepositoryOperations>());
        services.AddScoped<IWorkspaceReferenceOperations, GrayMoon.App.Services.Application.WorkspaceReferenceOperations>();
        services.AddScoped<WorkspaceBranchHandler>();
        services.AddScoped<IPrepareWorkspacePhases, PrepareWorkspacePhases>();
        services.AddScoped<PrepareWorkspaceOrchestrator>();
        // The runner is the lock; only the coordinator starts work on it. Readers take IWorkspaceOperationRunner.
        services.AddSingleton<WorkspaceOperationRunner>();
        services.AddSingleton<IWorkspaceOperationRunner>(sp => sp.GetRequiredService<WorkspaceOperationRunner>());
        // Step C: the journal of AI operations, the person's holds on AI work and one-time approvals.
        services.AddSingleton<GrayMoon.App.Services.Operations.OperationJournal>();
        services.AddSingleton<GrayMoon.App.Services.Operations.OperationHoldStore>();
        services.AddSingleton<GrayMoon.App.Services.Operations.OperationApprovalStore>();
        // Step E: the merge workflow, its steps over the existing services, and its authorizations.
        services.AddSingleton<GrayMoon.App.Services.Operations.MergeAuthorizationStore>();
        // What a person lets one client commit and push in one Feature, for a time.
        services.AddSingleton<GrayMoon.App.Services.Operations.WorkAuthorizationStore>();
        // Ends what was asked or approved in a Feature or Workspace together with the deletion of its rows.
        services.AddSingleton<GrayMoon.App.Services.Operations.RemovedContextApprovals>();
        services.AddScoped<GrayMoon.App.Services.Merging.IMergeSteps, GrayMoon.App.Services.Merging.MergeSteps>();
        services.AddScoped<GrayMoon.Application.Merging.IWorkspaceMergeOperations, GrayMoon.App.Services.Merging.WorkspaceMergeOperations>();
        services.AddSingleton<OperationCoordinator>();
        services.AddSingleton<GrayMoon.Application.Operations.IOperationCoordinator>(sp => sp.GetRequiredService<OperationCoordinator>());
        services.AddSingleton<IWorkspaceOperationLock>(sp => sp.GetRequiredService<OperationCoordinator>());

        services.AddScoped<IBackgroundJobService, BackgroundJobService>();
        services.AddScoped<IWorkspacePageService, WorkspacePageService>();
        services.AddScoped<IWorkspaceTopBarService, WorkspaceTopBarService>();
        services.AddSingleton<DesktopWorkspaceContextTracker>();
        services.AddSingleton<WorkspaceOperationOutcomeStore>();
        services.AddSingleton<UpdateAndPushApprovalStore>();

        services.AddScoped<IWorkspaceGitChangesReadService, WorkspaceGitChangesReadService>();
        services.AddScoped<IGitChangesWorkerClient, GitChangesWorkerClient>();
        services.AddSingleton<MarkdownProseDiffService>();
        services.AddScoped<MarkdownImageEmbedder>();
        services.AddHttpClient(nameof(MarkdownImageEmbedder))
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("GrayMoon-MarkdownPreview/1.0");
            });

        services.AddScoped<GitChangesSnapshotPushHandler>();
        services.AddSingleton<IWorkspaceGitChangesNotifier, WorkspaceGitChangesNotifier>();
        services.AddScoped<WorkspaceGitChangesSelectionMemory>();
        services.AddScoped<GrayMoon.App.Services.Documents.WorkspaceDocumentsViewMemory>();
        services.AddSingleton<IGitChangesFileOrdering, TreeGitChangesFileOrdering>();
        services.AddSingleton<WorkspaceGitChangesCommitMessageMemory>();
        services.AddSingleton<WorkspaceGitChangesPushAfterCommitMemory>();
        services.AddSingleton<WorkspaceGitChangesGenerateMessageOnCommitMemory>();
        services.AddSingleton<WorkspaceGitChangesCommitGeneration>();
        services.AddSingleton<WorkspacePullRequestDraftMemory>();
        services.AddSingleton<WorkspacePullRequestTextGeneration>();
        services.AddSingleton<IWorkspaceGitChangesActivityTracker, WorkspaceGitChangesActivityTracker>();
        // The audit scheduler needs the pause and the pause asks the scheduler for an audit, so it gets it when a pause begins.
        services.AddSingleton<IWorkspaceGitChangesMonitoringPause>(sp => new WorkspaceGitChangesMonitoringPause(
            sp.GetRequiredService<IGitChangesAuditScheduler>,
            sp.GetRequiredService<ILogger<WorkspaceGitChangesMonitoringPause>>()));
        services.AddSingleton<WorkspaceGitChangesListening>();
        services.AddSingleton<IGitChangesWorkspaceScanner, GitChangesWorkspaceScanner>();
        services.AddSingleton<IGitChangesLineStatsRefresh, GitChangesLineStatsRefresh>();
        services.AddScoped<IWorkspaceGitChangesActivation, WorkspaceGitChangesActivation>();
        services.AddScoped<WorkspaceGitChangesRouteActivity>();

        services.AddSingleton<ICommandLineService, CommandLineService>();
        services.AddSingleton<IScopedServiceExecutor, ScopedServiceExecutor>();

        // Token protection
        services.AddSingleton<ITokenEncryptionKeyProvider, TokenEncryptionKeyProvider>();
        services.AddSingleton<ITokenProtector, AesGcmTokenProtector>();

        // Worker secret (F2) and one-time pairing codes
        services.AddSingleton<IWorkerSecretSeenStore, DbWorkerSecretSeenStore>();
        services.AddSingleton<WorkerSecretService>();
        services.AddSingleton<WorkerPairingService>();

        // Background services
        services.AddSingleton<SyncBackgroundService>();
        services.AddHostedService(sp => sp.GetRequiredService<SyncBackgroundService>());
        services.AddSingleton<WorkerSyncNotificationQueue>();
        services.AddHostedService(sp => sp.GetRequiredService<WorkerSyncNotificationQueue>());
        services.AddSingleton<IWorkerSyncNotificationBarrier>(sp => sp.GetRequiredService<WorkerSyncNotificationQueue>());
        services.AddHostedService<TokenHealthBackgroundService>();
        services.AddSingleton<WorkspaceGitChangesWriteQueue>();
        services.AddHostedService(sp => sp.GetRequiredService<WorkspaceGitChangesWriteQueue>());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IGitChangesContextEnsurer, GitChangesContextEnsurer>();
        services.AddSingleton<GitChangesAuditScheduler>();
        services.AddSingleton<IGitChangesAuditScheduler>(sp => sp.GetRequiredService<GitChangesAuditScheduler>());
        services.AddHostedService(sp => sp.GetRequiredService<GitChangesAuditScheduler>());
        services.AddHostedService<GitChangesWatcherKeeper>();
        services.AddBranchActivity(configuration);

        // Connector services
        services.AddTransient<GitHubOverlayLoggingHandler>();
        services.AddHttpClient<GitHubService>()
            .AddHttpMessageHandler<GitHubOverlayLoggingHandler>();
        services.AddHttpClient<NuGetService>();
        services.AddHttpClient<ConnectorEndpointTester>();
        services.AddScoped<ConnectorServiceFactory>();
        services.AddScoped<IPullRequestService, PullRequestService>();

        // Persist Data Protection keys to db volume so antiforgery and other protected data survive container restarts
        var keyRingDir = Path.Combine(Path.GetDirectoryName(DatabasePathResolver.GetDatabasePath(connectionString) ?? "db") ?? "db", "DataProtection-Keys");
        services.AddDataProtection()
            .SetApplicationName("GrayMoon")
            .PersistKeysToFileSystem(new DirectoryInfo(keyRingDir));

        return services;
    }
}
