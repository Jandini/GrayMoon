using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;

namespace GrayMoon.Worker.Services;

public sealed class CommandDispatcher(
    ICommandHandler<SyncRepositoryRequest, SyncRepositoryResponse> syncRepositoryCommand,
    ICommandHandler<RefreshRepositoryVersionRequest, RefreshRepositoryVersionResponse> refreshRepositoryVersionCommand,
    ICommandHandler<GetCommitCountsRequest, GetCommitCountsResponse> getCommitCountsCommand,
    ICommandHandler<EnsureWorkspaceRequest, EnsureWorkspaceResponse> ensureWorkspaceCommand,
    ICommandHandler<GetWorkspaceRepositoriesRequest, GetWorkspaceRepositoriesResponse> getWorkspaceRepositoriesCommand,
    ICommandHandler<GetRepositoryVersionRequest, GetRepositoryVersionResponse> getRepositoryVersionCommand,
    ICommandHandler<GetWorkspaceExistsRequest, GetWorkspaceExistsResponse> getWorkspaceExistsCommand,
    ICommandHandler<GetHostInfoRequest, GetHostInfoResponse> getHostInfoCommand,
    ICommandHandler<SyncRepositoryDependenciesRequest, SyncRepositoryDependenciesResponse> syncRepositoryDependenciesCommand,
    ICommandHandler<RefreshRepositoryProjectsRequest, RefreshRepositoryProjectsResponse> refreshRepositoryProjectsCommand,
    ICommandHandler<CommitSyncRepositoryRequest, CommitSyncRepositoryResponse> commitSyncRepositoryCommand,
    ICommandHandler<GetBranchesRequest, GetBranchesResponse> getBranchesCommand,
    ICommandHandler<CheckoutBranchRequest, CheckoutBranchResponse> checkoutBranchCommand,
    ICommandHandler<CheckoutTagRequest, CheckoutTagResponse> checkoutTagCommand,
    ICommandHandler<ReturnToDefaultBranchRequest, ReturnToDefaultBranchResponse> returnToDefaultBranchCommand,
    ICommandHandler<RefreshBranchesRequest, RefreshBranchesResponse> refreshBranchesCommand,
    ICommandHandler<CreateBranchRequest, CreateBranchResponse> createBranchCommand,
    ICommandHandler<SetUpstreamBranchRequest, SetUpstreamBranchResponse> setUpstreamBranchCommand,
    ICommandHandler<DeleteBranchRequest, DeleteBranchResponse> deleteBranchCommand,
    ICommandHandler<StageAndCommitRequest, StageAndCommitResponse> stageAndCommitCommand,
    ICommandHandler<PushRepositoryRequest, PushRepositoryResponse> pushRepositoryCommand,
    ICommandHandler<SearchFilesRequest, SearchFilesResponse> searchFilesCommand,
    ICommandHandler<UpdateFileVersionsRequest, UpdateFileVersionsResponse> updateFileVersionsCommand,
    ICommandHandler<GetFileContentsRequest, GetFileContentsResponse> getFileContentsCommand,
    ICommandHandler<ValidatePathRequest, ValidatePathResponse> validatePathCommand,
    ICommandHandler<DotnetRestoreRequest, DotnetRestoreResponse> dotnetRestoreCommand,
    ICommandHandler<UndoPushRequest, UndoPushResponse> undoPushCommand,
    ICommandHandler<SelfUpdateRequest, SelfUpdateResponse> selfUpdateCommand,
    ICommandHandler<CheckFileVersionsRequest, CheckFileVersionsResponse> checkFileVersionsCommand,
    ICommandHandler<GetHeadCommitsRequest, GetHeadCommitsResponse> getHeadCommitsCommand,
    ICommandHandler<PublishBranchNameRequest, PublishBranchNameResponse> publishBranchNameCommand,
    ICommandHandler<ResolveFeatureBaseRequest, ResolveFeatureBaseResponse> resolveFeatureBaseCommand,
    ICommandHandler<ResolveGeneratedPackageReferencesRequest, ResolveGeneratedPackageReferencesResponse> resolveGeneratedPackageReferencesCommand,
    ICommandHandler<UpdateBranchFromDefaultRequest, UpdateBranchFromDefaultResponse> updateBranchFromDefaultCommand,
    ICommandHandler<FetchCommitsRequest, FetchCommitsResponse> fetchCommitsCommand,
    ICommandHandler<GetGitChangeStatusRequest, GetGitChangeStatusResponse> getGitChangeStatusCommand,
    ICommandHandler<EnsureGitChangesWatchersRequest, EnsureGitChangesWatchersResponse> ensureGitChangesWatchersCommand,
    ICommandHandler<GetGitFileDiffRequest, GetGitFileDiffResponse> getGitFileDiffCommand,
    ICommandHandler<GetGitBranchHistoryRequest, GetGitBranchHistoryResponse> getGitBranchHistoryCommand,
    ICommandHandler<CompareGitRevisionsRequest, CompareGitRevisionsResponse> compareGitRevisionsCommand,
    ICommandHandler<GetGitRevisionFileDiffRequest, GetGitRevisionFileDiffResponse> getGitRevisionFileDiffCommand,
    ICommandHandler<GetGitRevisionTreeRequest, GetGitRevisionTreeResponse> getGitRevisionTreeCommand,
    ICommandHandler<GetGitRevisionFileRequest, GetGitRevisionFileResponse> getGitRevisionFileCommand,
    ICommandHandler<QueryCodeSymbolsRequest, QueryCodeSymbolsResponse> queryCodeSymbolsCommand,
    ICommandHandler<StageGitChangesRequest, GitMutationResponse> stageGitChangesCommand,
    ICommandHandler<UnstageGitChangesRequest, GitMutationResponse> unstageGitChangesCommand,
    ICommandHandler<DiscardGitChangesRequest, GitMutationResponse> discardGitChangesCommand,
    ICommandHandler<CommitGitChangesRequest, CommitGitChangesResponse> commitGitChangesCommand,
    ICommandHandler<ListGitWorktreesRequest, ListGitWorktreesResponse> listGitWorktreesCommand,
    ICommandHandler<CreateGitWorktreeRequest, CreateGitWorktreeResponse> createGitWorktreeCommand,
    ICommandHandler<RemoveGitWorktreeRequest, RemoveGitWorktreeResponse> removeGitWorktreeCommand,
    ICommandHandler<GetGitVersionAtDefaultTipRequest, GetGitVersionAtDefaultTipResponse> getGitVersionAtDefaultTipCommand,
    ICommandHandler<GetGitVersionAtBranchPointRequest, GetGitVersionAtBranchPointResponse> getGitVersionAtBranchPointCommand,
    ICommandHandler<InspectWorktreeRequest, InspectWorktreeResponse> inspectWorktreeCommand,
    ICommandHandler<CleanupFeatureFolderRequest, CleanupFeatureFolderResponse> cleanupFeatureFolderCommand,
    ICommandHandler<SweepPendingFeatureFoldersRequest, SweepPendingFeatureFoldersResponse> sweepPendingFeatureFoldersCommand,
    ICommandHandler<HoldWorktreeHookSyncsRequest, HoldWorktreeHookSyncsResponse> holdWorktreeHookSyncsCommand,
    ICommandHandler<AttachWorkspaceRepositoryRequest, AttachWorkspaceRepositoryResponse> attachWorkspaceRepositoryCommand,
    ICommandHandler<DiscardWorkspaceRootRequest, DiscardWorkspaceRootResponse> discardWorkspaceRootCommand,
    ICommandHandler<WriteRepositoryFileRequest, WriteRepositoryFileResponse> writeRepositoryFileCommand,
    ICommandHandler<PrepareLocalSettingsFileRequest, PrepareLocalSettingsFileResponse> prepareLocalSettingsFileCommand,
    ICommandHandler<InitCodeGraphRequest, InitCodeGraphResponse> initCodeGraphCommand,
    ICommandHandler<UninitCodeGraphRequest, UninitCodeGraphResponse> uninitCodeGraphCommand,
    ICommandHandler<WatchCodeGraphInitRequest, WatchCodeGraphInitResponse> watchCodeGraphInitCommand,
    ICommandHandler<CollectGitEvidenceRequest, CollectGitEvidenceResponse> collectGitEvidenceCommand,
    ICommandHandler<GetAiProvidersRequest, GetAiProvidersResponse> getAiProvidersCommand,
    ICommandHandler<GenerateAiTextRequest, GenerateAiTextResponse> generateAiTextCommand,
    ICommandHandler<DetachRepositoriesRequest, DetachRepositoriesResponse> detachRepositoriesCommand,
    ICommandHandler<GetGitChangesMonitoringRequest, GetGitChangesMonitoringResponse> getGitChangesMonitoringCommand,
    ICommandHandler<ListWorkspaceRootFoldersRequest, ListWorkspaceRootFoldersResponse> listWorkspaceRootFoldersCommand,
    ICommandHandler<InspectWorkspaceFolderRequest, InspectWorkspaceFolderResponse> inspectWorkspaceFolderCommand,
    ICommandHandler<ReadDocumentCatalogRequest, ReadDocumentCatalogResponse> readDocumentCatalogCommand,
    ICommandHandler<ReconcileDocumentCatalogRequest, ReconcileDocumentCatalogResponse> reconcileDocumentCatalogCommand,
    ICommandHandler<ReadDocumentFileRequest, ReadDocumentFileResponse> readDocumentFileCommand,
    IWorkspaceCapabilityProvider capabilityProvider) : ICommandDispatcher
    {
    private readonly IReadOnlyDictionary<string, Func<object, CancellationToken, Task<object?>>> _executors = new Dictionary<string, Func<object, CancellationToken, Task<object?>>>(StringComparer.Ordinal)
    {
        ["SyncRepository"] = async (req, ct) => await syncRepositoryCommand.ExecuteAsync((SyncRepositoryRequest)req, ct),
        ["RefreshRepositoryVersion"] = async (req, ct) => await refreshRepositoryVersionCommand.ExecuteAsync((RefreshRepositoryVersionRequest)req, ct),
        ["GetCommitCounts"] = async (req, ct) => await getCommitCountsCommand.ExecuteAsync((GetCommitCountsRequest)req, ct),
        ["RefreshRepositoryProjects"] = async (req, ct) => await refreshRepositoryProjectsCommand.ExecuteAsync((RefreshRepositoryProjectsRequest)req, ct),
        ["EnsureWorkspace"] = async (req, ct) => await ensureWorkspaceCommand.ExecuteAsync((EnsureWorkspaceRequest)req, ct),
        ["GetWorkspaceRepositories"] = async (req, ct) => await getWorkspaceRepositoriesCommand.ExecuteAsync((GetWorkspaceRepositoriesRequest)req, ct),
        ["GetRepositoryVersion"] = async (req, ct) => await getRepositoryVersionCommand.ExecuteAsync((GetRepositoryVersionRequest)req, ct),
        ["GetGitVersionAtDefaultTip"] = async (req, ct) => await getGitVersionAtDefaultTipCommand.ExecuteAsync((GetGitVersionAtDefaultTipRequest)req, ct),
        [WorkerHubMethods.GetGitVersionAtBranchPoint] = async (req, ct) => await getGitVersionAtBranchPointCommand.ExecuteAsync((GetGitVersionAtBranchPointRequest)req, ct),
        ["GetWorkspaceExists"] = async (req, ct) => await getWorkspaceExistsCommand.ExecuteAsync((GetWorkspaceExistsRequest)req, ct),
        ["GetHostInfo"] = async (req, ct) => await getHostInfoCommand.ExecuteAsync((GetHostInfoRequest)req, ct),
        ["SyncRepositoryDependencies"] = async (req, ct) => await syncRepositoryDependenciesCommand.ExecuteAsync((SyncRepositoryDependenciesRequest)req, ct),
        ["CommitSyncRepository"] = async (req, ct) => await commitSyncRepositoryCommand.ExecuteAsync((CommitSyncRepositoryRequest)req, ct),
        ["GetBranches"] = async (req, ct) => await getBranchesCommand.ExecuteAsync((GetBranchesRequest)req, ct),
        ["CheckoutBranch"] = async (req, ct) => await checkoutBranchCommand.ExecuteAsync((CheckoutBranchRequest)req, ct),
        ["CheckoutTag"] = async (req, ct) => await checkoutTagCommand.ExecuteAsync((CheckoutTagRequest)req, ct),
        ["ReturnToDefaultBranch"] = async (req, ct) => await returnToDefaultBranchCommand.ExecuteAsync((ReturnToDefaultBranchRequest)req, ct),
        ["RefreshBranches"] = async (req, ct) => await refreshBranchesCommand.ExecuteAsync((RefreshBranchesRequest)req, ct),
        ["CreateBranch"] = async (req, ct) => await createBranchCommand.ExecuteAsync((CreateBranchRequest)req, ct),
        ["SetUpstreamBranch"] = async (req, ct) => await setUpstreamBranchCommand.ExecuteAsync((SetUpstreamBranchRequest)req, ct),
        ["DeleteBranch"] = async (req, ct) => await deleteBranchCommand.ExecuteAsync((DeleteBranchRequest)req, ct),
        ["StageAndCommit"] = async (req, ct) => await stageAndCommitCommand.ExecuteAsync((StageAndCommitRequest)req, ct),
        ["PushRepository"] = async (req, ct) => await pushRepositoryCommand.ExecuteAsync((PushRepositoryRequest)req, ct),
        ["SearchFiles"] = async (req, ct) => await searchFilesCommand.ExecuteAsync((SearchFilesRequest)req, ct),
        ["UpdateFileVersions"] = async (req, ct) => await updateFileVersionsCommand.ExecuteAsync((UpdateFileVersionsRequest)req, ct),
        ["GetFileContents"] = async (req, ct) => await getFileContentsCommand.ExecuteAsync((GetFileContentsRequest)req, ct),
        ["ValidatePath"] = async (req, ct) => await validatePathCommand.ExecuteAsync((ValidatePathRequest)req, ct),
        ["DotnetRestore"] = async (req, ct) => await dotnetRestoreCommand.ExecuteAsync((DotnetRestoreRequest)req, ct),
        ["UndoPush"] = async (req, ct) => await undoPushCommand.ExecuteAsync((UndoPushRequest)req, ct),
        [WorkerHubMethods.SelfUpdate] = async (req, ct) => await selfUpdateCommand.ExecuteAsync((SelfUpdateRequest)req, ct),
        [WorkerHubMethods.CheckFileVersions] = async (req, ct) => await checkFileVersionsCommand.ExecuteAsync((CheckFileVersionsRequest)req, ct),
        [WorkerHubMethods.GetHeadCommits] = async (req, ct) => await getHeadCommitsCommand.ExecuteAsync((GetHeadCommitsRequest)req, ct),
        [WorkerHubMethods.PublishBranchName] = async (req, ct) => await publishBranchNameCommand.ExecuteAsync((PublishBranchNameRequest)req, ct),
        [WorkerHubMethods.ResolveFeatureBase] = async (req, ct) => await resolveFeatureBaseCommand.ExecuteAsync((ResolveFeatureBaseRequest)req, ct),
        [WorkerHubMethods.ResolveGeneratedPackageReferences] = async (req, ct) => await resolveGeneratedPackageReferencesCommand.ExecuteAsync((ResolveGeneratedPackageReferencesRequest)req, ct),
        ["UpdateBranchFromDefault"] = async (req, ct) => await updateBranchFromDefaultCommand.ExecuteAsync((UpdateBranchFromDefaultRequest)req, ct),
        ["FetchCommits"] = async (req, ct) => await fetchCommitsCommand.ExecuteAsync((FetchCommitsRequest)req, ct),
        ["GetGitChangeStatus"] = async (req, ct) => await getGitChangeStatusCommand.ExecuteAsync((GetGitChangeStatusRequest)req, ct),
        ["EnsureGitChangesWatchers"] = async (req, ct) => await ensureGitChangesWatchersCommand.ExecuteAsync((EnsureGitChangesWatchersRequest)req, ct),
        ["GetGitFileDiff"] = async (req, ct) => await getGitFileDiffCommand.ExecuteAsync((GetGitFileDiffRequest)req, ct),
        [WorkerHubMethods.GetGitBranchHistory] = async (req, ct) => await getGitBranchHistoryCommand.ExecuteAsync((GetGitBranchHistoryRequest)req, ct),
        [WorkerHubMethods.CompareGitRevisions] = async (req, ct) => await compareGitRevisionsCommand.ExecuteAsync((CompareGitRevisionsRequest)req, ct),
        [WorkerHubMethods.GetGitRevisionFileDiff] = async (req, ct) => await getGitRevisionFileDiffCommand.ExecuteAsync((GetGitRevisionFileDiffRequest)req, ct),
        [WorkerHubMethods.GetGitRevisionTree] = async (req, ct) => await getGitRevisionTreeCommand.ExecuteAsync((GetGitRevisionTreeRequest)req, ct),
        [WorkerHubMethods.GetGitRevisionFile] = async (req, ct) => await getGitRevisionFileCommand.ExecuteAsync((GetGitRevisionFileRequest)req, ct),
        [WorkerHubMethods.QueryCodeSymbols] = async (req, ct) => await queryCodeSymbolsCommand.ExecuteAsync((QueryCodeSymbolsRequest)req, ct),
        ["StageGitChanges"] = async (req, ct) => await stageGitChangesCommand.ExecuteAsync((StageGitChangesRequest)req, ct),
        ["UnstageGitChanges"] = async (req, ct) => await unstageGitChangesCommand.ExecuteAsync((UnstageGitChangesRequest)req, ct),
        ["DiscardGitChanges"] = async (req, ct) => await discardGitChangesCommand.ExecuteAsync((DiscardGitChangesRequest)req, ct),
        ["CommitGitChanges"] = async (req, ct) => await commitGitChangesCommand.ExecuteAsync((CommitGitChangesRequest)req, ct),
        [WorkerHubMethods.ListGitWorktrees] = async (req, ct) => await listGitWorktreesCommand.ExecuteAsync((ListGitWorktreesRequest)req, ct),
        [WorkerHubMethods.CreateGitWorktree] = async (req, ct) => await createGitWorktreeCommand.ExecuteAsync((CreateGitWorktreeRequest)req, ct),
        [WorkerHubMethods.RemoveGitWorktree] = async (req, ct) => await removeGitWorktreeCommand.ExecuteAsync((RemoveGitWorktreeRequest)req, ct),
        [WorkerHubMethods.InspectWorktree] = async (req, ct) => await inspectWorktreeCommand.ExecuteAsync((InspectWorktreeRequest)req, ct),
        [WorkerHubMethods.CleanupFeatureFolder] = async (req, ct) => await cleanupFeatureFolderCommand.ExecuteAsync((CleanupFeatureFolderRequest)req, ct),
        [WorkerHubMethods.SweepPendingFeatureFolders] = async (req, ct) => await sweepPendingFeatureFoldersCommand.ExecuteAsync((SweepPendingFeatureFoldersRequest)req, ct),
        [WorkerHubMethods.HoldWorktreeHookSyncs] = async (req, ct) => await holdWorktreeHookSyncsCommand.ExecuteAsync((HoldWorktreeHookSyncsRequest)req, ct),
        [WorkerHubMethods.AttachWorkspaceRepository] = async (req, ct) => await attachWorkspaceRepositoryCommand.ExecuteAsync((AttachWorkspaceRepositoryRequest)req, ct),
        [WorkerHubMethods.DiscardWorkspaceRoot] = async (req, ct) => await discardWorkspaceRootCommand.ExecuteAsync((DiscardWorkspaceRootRequest)req, ct),
        [WorkerHubMethods.WriteRepositoryFile] = async (req, ct) => await writeRepositoryFileCommand.ExecuteAsync((WriteRepositoryFileRequest)req, ct),
        [WorkerHubMethods.PrepareLocalSettingsFile] = async (req, ct) => await prepareLocalSettingsFileCommand.ExecuteAsync((PrepareLocalSettingsFileRequest)req, ct),
        [WorkerHubMethods.InitCodeGraph] = async (req, ct) => await initCodeGraphCommand.ExecuteAsync((InitCodeGraphRequest)req, ct),
        [WorkerHubMethods.UninitCodeGraph] = async (req, ct) => await uninitCodeGraphCommand.ExecuteAsync((UninitCodeGraphRequest)req, ct),
        [WorkerHubMethods.WatchCodeGraphInit] = async (req, ct) => await watchCodeGraphInitCommand.ExecuteAsync((WatchCodeGraphInitRequest)req, ct),
        [WorkerHubMethods.CollectGitEvidence] = async (req, ct) => await collectGitEvidenceCommand.ExecuteAsync((CollectGitEvidenceRequest)req, ct),
        [WorkerHubMethods.GetAiProviders] = async (req, ct) => await getAiProvidersCommand.ExecuteAsync((GetAiProvidersRequest)req, ct),
        [WorkerHubMethods.GenerateAiText] = async (req, ct) => await generateAiTextCommand.ExecuteAsync((GenerateAiTextRequest)req, ct),
        [WorkerHubMethods.DetachRepositories] = async (req, ct) => await detachRepositoriesCommand.ExecuteAsync((DetachRepositoriesRequest)req, ct),
        [WorkerHubMethods.GetGitChangesMonitoring] = async (req, ct) => await getGitChangesMonitoringCommand.ExecuteAsync((GetGitChangesMonitoringRequest)req, ct),
        [WorkerHubMethods.ListWorkspaceRootFolders] = async (req, ct) => await listWorkspaceRootFoldersCommand.ExecuteAsync((ListWorkspaceRootFoldersRequest)req, ct),
        [WorkerHubMethods.InspectWorkspaceFolder] = async (req, ct) => await inspectWorkspaceFolderCommand.ExecuteAsync((InspectWorkspaceFolderRequest)req, ct),
        [WorkerHubMethods.ReadDocumentCatalog] = async (req, ct) => await readDocumentCatalogCommand.ExecuteAsync((ReadDocumentCatalogRequest)req, ct),
        [WorkerHubMethods.ReconcileDocumentCatalog] = async (req, ct) => await reconcileDocumentCatalogCommand.ExecuteAsync((ReconcileDocumentCatalogRequest)req, ct),
        [WorkerHubMethods.ReadDocumentFile] = async (req, ct) => await readDocumentFileCommand.ExecuteAsync((ReadDocumentFileRequest)req, ct),
    };

    public Task<object?> ExecuteAsync(string commandName, object request, CancellationToken cancellationToken = default)
    {
        WarmWorkspaceCapabilities(request);
        if (_executors.TryGetValue(commandName, out var executor))
            return executor(request, cancellationToken);
        throw new NotSupportedException($"Unknown command: {commandName}");
    }

    /// <summary>
    /// Every app-initiated command carries the workspace's capabilities, so this is the one place the worker
    /// can learn them for free. The git hooks have no request of their own and read the cache this fills; a
    /// cold miss costs them an HTTP call to the app.
    /// </summary>
    private void WarmWorkspaceCapabilities(object request)
    {
        // Only requests that identify a workspace can warm anything, which is why this is an explicit list
        // rather than a check on the WorkspaceCommandRequest base class.
        switch (request)
        {
            case SyncRepositoryRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case CommitSyncRepositoryRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case PushRepositoryRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case UndoPushRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case FetchCommitsRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case EnsureGitChangesWatchersRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case GetGitChangeStatusRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case ReturnToDefaultBranchRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case CreateBranchRequest r:
                capabilityProvider.Remember(r.WorkspaceId, r.Capabilities);
                break;
            case CreateGitWorktreeRequest { WorkspaceId: { } worktreeWorkspaceId } r:
                capabilityProvider.Remember(worktreeWorkspaceId, r.Capabilities);
                break;
        }
    }
}
