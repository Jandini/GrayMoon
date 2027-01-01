using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// The slice 2 Workspace and Feature tools: each starts its facade inside one admitted MCP operation. Create Feature's
/// real facade takes the structural lock itself, so its call joins the MCP operation instead of being refused.
/// </summary>
public sealed class McpWorkspaceMutationToolTests
{
    private sealed class RecordingSync : IWorkspaceSyncOperations
    {
        public List<IReadOnlyList<int>?> Calls { get; } = [];

        /// <summary>The repository whose fetch fails.</summary>
        public int? FetchFailure { get; init; } = 2;

        /// <summary>What the failure left: a checkout whose fetch failed, or no checkout at all.</summary>
        public RepoSyncStatus FailureStatus { get; init; } = RepoSyncStatus.Error;

        /// <summary>The repository the Feature does not have.</summary>
        public int? Skipped { get; init; }

        public Task<IReadOnlyDictionary<int, RepoGitVersionInfo>> SyncAsync(
            int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyList<int>? repositoryIds, bool skipDependencyLevelPersistence,
            CancellationToken cancellationToken, IProgress<OperationProgress>? progress,
            Action<int, RepoGitVersionInfo> updateRepoGitInfo, Action<int, RepoSyncStatus> setRepoSyncStatus)
        {
            Calls.Add(repositoryIds);
            setRepoSyncStatus(1, FetchFailure == 1 ? FailureStatus : RepoSyncStatus.InSync);
            setRepoSyncStatus(2, FetchFailure == 2 ? FailureStatus : RepoSyncStatus.InSync);
            return Task.FromResult<IReadOnlyDictionary<int, RepoGitVersionInfo>>(Skipped is { } id
                ? new Dictionary<int, RepoGitVersionInfo> { [1] = new(), [id] = new() { Skipped = true, ErrorMessage = "It is not in the Feature." } }
                : []);
        }

        public Task<ReturnToDefaultPlan> AnalyzeReturnToDefaultAsync(int w, WorkspaceFeatureContextId c, IReadOnlyList<int> r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public Task<OperationResult> ExecuteReturnToDefaultAsync(int w, WorkspaceFeatureContextId c, IReadOnlyList<int> r, ReturnToDefaultOptions o, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public Task<UnattendedReturnToDefaultResult> ReturnToDefaultAsync(int w, WorkspaceFeatureContextId c, IReadOnlyList<int> r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public Task<UnattendedReturnToDefaultBatchResult> ReturnToDefaultBatchAsync(int w, WorkspaceFeatureContextId c, IReadOnlyList<int> r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public Task<OperationResult> PullAsync(int w, WorkspaceFeatureContextId c, int r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public List<PullBehindRequest> Pulls { get; } = [];
        public PullBehindResult PullAnswer { get; init; } = PullBehindResult.Nothing;

        public Task<PullBehindResult> PullBehindAsync(PullBehindRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Pulls.Add(request);
            return Task.FromResult(PullAnswer);
        }

        public Task<OperationResult> PullWithoutPushAsync(int w, WorkspaceFeatureContextId c, int r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();

        public Task<OperationResult> PullLevelAsync(int w, WorkspaceFeatureContextId c, IReadOnlyList<int> r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public Task<OperationResult> UndoPushAsync(int w, WorkspaceFeatureContextId c, bool k, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
        public Task<OperationResult> QuickFetchAsync(int w, WorkspaceFeatureContextId c, IReadOnlyCollection<int>? r, IProgress<OperationProgress>? p, CancellationToken t) => throw new NotSupportedException();
    }

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    /// <summary>
    /// The real Create Feature facade, with only what its first step reads: it locks the Workspace through the coordinator
    /// port, then refuses a duplicate name. A start that did not join the MCP operation would answer WorkspaceBusy instead.
    /// </summary>
    private static void AddRealFeatureFacade(IServiceCollection services) =>
        services.AddScoped<IWorkspaceFeatureOperations>(sp => new WorkspaceFeatureOperations(
            sp.GetRequiredService<IDbContextFactory<Data.AppDbContext>>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<OperationCoordinator>(),
            null!, null!, null!,
            sp.GetRequiredService<IWorkerBridge>(),
            null!, null!, null!, null!,
            Options.Create(new WorkspaceOptions()),
            sp.GetRequiredService<RemovedContextApprovals>(),
            null!,
            NullLogger<WorkspaceFeatureOperations>.Instance));

    [Fact]
    public async Task Create_feature_s_own_lock_joins_the_admitted_MCP_operation()
    {
        await using var server = await McpTestServer.StartAsync(AddRealFeatureFacade);
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using (var db = await server.CreateDbAsync())
        {
            db.WorkspaceFeatures.Add(new WorkspaceFeature { WorkspaceId = workspaceId, Name = "login", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var receipt = McpResultReader.Read(await Call(client, "gm_feature_create", new { workspaceId, name = "login", waitMs = 15000 })).Payload;

        Assert.Equal("settled", receipt.GetProperty("state").GetString());
        Assert.Equal("Failed", receipt.GetProperty("outcome").GetString());
        Assert.Contains("already exists", receipt.GetProperty("summary").GetString());
        Assert.Empty(server.Services.GetRequiredService<OperationCoordinator>().ListActive(workspaceId));
    }

    /// <summary>Records how Create Feature was asked for; every other member is not used by these tests.</summary>
    private sealed class RecordingFeatureOperations : IWorkspaceFeatureOperations
    {
        public List<(bool? CreateCodeGraphIndex, bool WatchCodeGraphBuild, bool SelectAsWorkspaceContext)> Creates { get; } = [];
        public List<ParentPublicationConsent?> Consents { get; } = [];
        public List<(int ContextId, bool WatchCodeGraphBuild)> Repairs { get; } = [];
        public CreateFeatureResult Result { get; init; } = new() { Success = true, ContextId = new WorkspaceFeatureContextId(99) };

        public Task<CreateFeatureResult> CreateFeatureAsync(
            int workspaceId, string featureName, WorkspaceFeatureBaseKindApplication baseKind, IProgress<OperationProgress>? progress = null,
            CancellationToken cancellationToken = default, bool? createCodeGraphIndex = null, bool watchCodeGraphBuild = true,
            bool selectAsWorkspaceContext = true, ParentPublicationConsent? parentPublicationConsent = null)
        {
            Creates.Add((createCodeGraphIndex, watchCodeGraphBuild, selectAsWorkspaceContext));
            Consents.Add(parentPublicationConsent);
            return Task.FromResult(Result);
        }

        public Task<CreateFeatureResult> CreateFeatureWithRepositoriesAsync(int w, string n, IReadOnlyCollection<int> r, IProgress<OperationProgress>? p = null, CancellationToken t = default, bool? i = null, bool b = true, bool s = true, ParentPublicationConsent? c = null) => throw new NotSupportedException();
        public Task<RemoveFeatureSummary> GetRemoveFeatureSummaryAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<RemoveFeaturePlan> AnalyzeRemoveFeatureAsync(WorkspaceFeatureContextId c, CancellationToken t = default, IProgress<OperationProgress>? p = null) => throw new NotSupportedException();
        public Task<OperationResult> RemoveFeatureAsync(WorkspaceFeatureContextId c, RemoveFeatureOptions o, IProgress<OperationProgress>? p = null, CancellationToken t = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkspaceFeatureContextInfo>> ListFeaturesAsync(int w, CancellationToken t = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, string?>> GetParentBranchNamesByRepositoryIdAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<bool> IsRemoveIncompleteAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<FeatureStatusSnapshot?> GetFeatureStatusAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<RepairFeatureResult> RepairFeatureAsync(WorkspaceFeatureContextId c, IProgress<OperationProgress>? p = null, CancellationToken t = default, bool watchCodeGraphBuild = true)
        {
            Repairs.Add((c.Value, watchCodeGraphBuild));
            return Task.FromResult(new RepairFeatureResult(true, null, []));
        }

        public Task<RepairFeatureResult?> GetRepairRefusalAsync(WorkspaceFeatureContextId c, CancellationToken t = default) => Task.FromResult<RepairFeatureResult?>(null);
        public Task<FeatureAdditionResult?> AnswerAdditionWithoutLockAsync(int w, WorkspaceFeatureContextId c, IReadOnlyCollection<int> r, CancellationToken t = default) => throw new NotSupportedException();
        public Task<FeatureAdditionResult> AddRepositoriesAsync(int w, WorkspaceFeatureContextId c, IReadOnlyCollection<int> r, bool b, IProgress<OperationProgress>? p = null, CancellationToken t = default) => throw new NotSupportedException();
        public Task<RollbackFeatureResult> RollbackFeatureAsync(WorkspaceFeatureContextId c, IProgress<OperationProgress>? p = null, CancellationToken t = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Create_feature_uses_the_New_Feature_CodeGraph_default_and_does_not_follow_the_index_build()
    {
        // Issue 6: the tool passed no CodeGraph choice, which was "no index", while New Feature indexes by default. It
        // now leaves the choice to the default rule (null) and offers no argument for it, so an agent gets what Create
        // with the dialog's defaults gives. The build is not followed, so the operation ends when the Feature is ready.
        var features = new RecordingFeatureOperations();
        await using var server = await McpTestServer.StartAsync(s => s.AddScoped<IWorkspaceFeatureOperations>(_ => features));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_feature_create", new { workspaceId, name = "login", waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal((null, false), (Assert.Single(features.Creates).CreateCodeGraphIndex, features.Creates[0].WatchCodeGraphBuild));
        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "gm_feature_create");
        Assert.DoesNotContain("codegraph", tool.ProtocolTool.InputSchema.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Repair_goes_through_the_facade_and_does_not_follow_the_index_build()
    {
        var features = new RecordingFeatureOperations();
        await using var server = await McpTestServer.StartAsync(s => s.AddScoped<IWorkspaceFeatureOperations>(_ => features));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        int contextId;
        await using (var db = await server.CreateDbAsync())
            contextId = (await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, workspaceId, "partial")).Value;
        server.Folders.Roots[contextId] = @"C:\features\partial";
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_feature_repair", new { workspaceId, contextId, waitMs = 15000 })).Payload;

        Assert.Equal("NoOp", receipt.GetProperty("outcome").GetString());
        Assert.Equal([(contextId, false)], features.Repairs);
    }

    [Fact]
    public async Task Create_feature_does_not_make_the_new_Feature_the_Workspace_selection()
    {
        // Decided 2026-12-17: only a Feature created in the UI becomes the Workspace's selected context. The tool used the
        // facade default, which selected the new Feature, so the next page a person opened showed the agent's Feature.
        var features = new RecordingFeatureOperations();
        await using var server = await McpTestServer.StartAsync(s => s.AddScoped<IWorkspaceFeatureOperations>(_ => features));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_feature_create", new { workspaceId, name = "login", waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.False(Assert.Single(features.Creates).SelectAsWorkspaceContext);
    }

    [Fact]
    public async Task Refresh_locks_the_workspace_passes_the_selection_and_reports_each_repository()
    {
        var sync = new RecordingSync();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceSyncOperations>(sync));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        Assert.Equal("EmptyScope", McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId, repositoryIds = Array.Empty<int>() }))
            .Payload.GetProperty("reason").GetString());
        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId, repositoryIds = new[] { 1, 2 }, waitMs = 15000 })).Payload;

        Assert.Equal([1, 2], Assert.Single(sync.Calls));
        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Equal(1, receipt.GetProperty("counts").GetProperty("failed").GetInt32());
        var view = await server.Services.GetRequiredService<Services.Operations.OperationJournal>().GetAsync(new OperationId(receipt.GetProperty("operationId").GetString()!));
        Assert.Null(view!.Scope.ContextId);
    }

    /// <summary>A clone that failed has its own status. It is a failure of the refresh as much as a failed fetch is.</summary>
    [Fact]
    public async Task Refresh_reports_a_repository_that_could_not_be_cloned_as_failed()
    {
        var sync = new RecordingSync { FailureStatus = RepoSyncStatus.NotCloned };
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceSyncOperations>(sync));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId, waitMs = 15000 })).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        var view = await server.Services.GetRequiredService<Services.Operations.OperationJournal>().GetAsync(new OperationId(receipt.GetProperty("operationId").GetString()!));
        Assert.Contains(view!.Targets, t => t is { Target: "repository 1", Status: OperationOutcomeStatus.Succeeded });
        Assert.Contains(view.Targets, t => t is { Target: "repository 2", Status: OperationOutcomeStatus.Failed, Message: "NotCloned" });
    }

    [Fact]
    public async Task Refresh_with_pull_reports_a_repository_the_Feature_does_not_have_as_skipped_and_does_not_pull_it()
    {
        var sync = new RecordingSync { FetchFailure = null, Skipped = 3 };
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceSyncOperations>(sync));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId, repositoryIds = new[] { 1, 3 }, pull = true, waitMs = 15000 })).Payload;

        Assert.Equal([1], Assert.Single(sync.Pulls).RepositoryIds);
        Assert.StartsWith("Refreshed 1 repositories; 0 failed. Skipped 1.", receipt.GetProperty("summary").GetString());
        var view = await server.Services.GetRequiredService<Services.Operations.OperationJournal>().GetAsync(new OperationId(receipt.GetProperty("operationId").GetString()!));
        Assert.Contains(view!.Targets, t => t is { Target: "repository 3", Status: OperationOutcomeStatus.Skipped, Message: "It is not in the Feature." });
    }

    /// <summary>
    /// Refresh with pull fetches once, then hands the pull to the one that the merge run and a Feature's removal use
    /// (<see cref="PullBehindTests"/> has what it does); a failed pull is named and nothing is pushed.
    /// </summary>
    [Fact]
    public async Task Refresh_with_pull_uses_the_shared_pull_and_reports_each_repository()
    {
        var sync = new RecordingSync
        {
            FetchFailure = null,
            PullAnswer = new PullBehindResult(
            [
                new(1, "alpha-repo0", PullBehindOutcome.Pulled, "Pulled 3 commits."),
                new(2, "alpha-repo1", PullBehindOutcome.Conflict, "Merge conflict in a.cs."),
                new(3, "alpha-repo2", PullBehindOutcome.Failed, "It is not known whether this repository was pulled.") { NotKnown = true },
            ]) { Warnings = ["A thing to know."] },
        };
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceSyncOperations>(sync));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId, pull = true, waitMs = 15000 })).Payload;

        Assert.Null(Assert.Single(sync.Calls));
        var request = Assert.Single(sync.Pulls);
        Assert.Equal((workspaceId, contextId), (request.WorkspaceId, request.ContextId.Value));
        Assert.Null(request.RepositoryIds);
        Assert.Empty(request.FetchErrors);
        // As the page's Pull: a repository the pulled Workspace definition lists is added.
        Assert.True(request.AddIncomingRepositories);
        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Contains("Merge conflict in a.cs.", receipt.GetProperty("targets").GetRawText());
        Assert.Contains("Unknown", receipt.GetProperty("targets").GetRawText());
        Assert.Contains("Pulled 1 of 3 that were behind; nothing was pushed. A thing to know.", receipt.GetProperty("summary").GetString());
    }

    /// <summary>A repository whose fetch or clone failed is not pulled: how far it is behind is not known.</summary>
    [Theory]
    [InlineData(RepoSyncStatus.Error)]
    [InlineData(RepoSyncStatus.NotCloned)]
    public async Task A_repository_that_could_not_be_fetched_is_not_pulled(RepoSyncStatus failure)
    {
        var sync = new RecordingSync { FetchFailure = 1, FailureStatus = failure, PullAnswer = new PullBehindResult([new(1, "alpha-repo0", PullBehindOutcome.FetchFailed, "Not pulled.")]) };
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceSyncOperations>(sync));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId, pull = true, waitMs = 15000 })).Payload;

        Assert.Equal([1], Assert.Single(sync.Pulls).FetchErrors.Keys);
        Assert.NotEqual("Succeeded", receipt.GetProperty("outcome").GetString());
        // The failed fetch is the result of the repository, and it was not behind as far as anybody knows.
        Assert.Contains("Nothing was behind.", receipt.GetProperty("summary").GetString());
        Assert.DoesNotContain("Not pulled.", receipt.GetProperty("targets").GetRawText());
    }

    [Fact]
    public async Task Refresh_without_a_Worker_starts_nothing()
    {
        var sync = new RecordingSync();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspaceSyncOperations>(sync));
        server.Worker.IsWorkerConnected = false;
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var refused = await Call(client, "gm_workspace_refresh", new { workspaceId });
        Assert.True(refused.IsError);
        Assert.Equal("WorkerUnavailable", McpResultReader.Read(refused).Payload.GetProperty("reason").GetString());
        Assert.Empty(sync.Calls);
    }

    [Fact]
    public void Create_feature_conditions_map_to_outcomes_an_agent_can_act_on()
    {
        Assert.Equal(OperationOutcomeStatus.Blocked, Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult
        {
            Condition = "BranchExists", BranchCollisions = [new CreateFeatureBranchCollision { RepositoryName = "alpha-repo0" }],
        }).Status);
        var needsRepair = Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult { Condition = "NeedsRepair", Error = "The disk is full.", ContextId = new WorkspaceFeatureContextId(99) });
        Assert.Equal((OperationOutcomeStatus.Partial, "repair"), (needsRepair.Status, needsRepair.Detail!.NextAction));
        Assert.Equal("The disk is full. Context 99. Call gm_feature_repair with this contextId.", needsRepair.Message);
        var notCreated = Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult { Condition = CreateFeatureResult.FeatureNotCreatedCondition, Error = "The Feature was not created." });
        Assert.Equal((OperationOutcomeStatus.Failed, "The Feature was not created."), (notCreated.Status, notCreated.Message));
        Assert.Equal(OperationOutcomeStatus.Cancelled, Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult { Condition = CreateFeatureResult.CancelledCondition }).Status);
        Assert.Equal(OperationOutcomeStatus.Succeeded, Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult { Success = true }).Status);
        var warned = Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult { Success = true, ContextId = new WorkspaceFeatureContextId(99), Warning = "The index was not built." });
        Assert.Equal((OperationOutcomeStatus.Partial, "Feature created. Context 99. Warning: The index was not built."), (warned.Status, warned.Message));
    }

    [Fact]
    public async Task Create_feature_publishes_parent_branches_without_asking_and_the_receipt_names_them()
    {
        var features = new RecordingFeatureOperations
        {
            Result = new CreateFeatureResult
            {
                Success = true,
                ContextId = new WorkspaceFeatureContextId(99),
                PublishedParentBranches = [new(1, "Core", "engineering", new string('a', 40)), new(2, "Site", "engineering", new string('b', 40))],
            },
        };
        await using var server = await McpTestServer.StartAsync(s => s.AddScoped<IWorkspaceFeatureOperations>(_ => features));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_feature_create", new { workspaceId, name = "login", waitMs = 15000 })).Payload;

        Assert.Same(ParentPublicationConsent.All, Assert.Single(features.Consents));
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Contains("Published parent branch engineering in Core, Site", receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public void Create_feature_names_a_parent_branch_that_was_on_the_remote_when_the_push_arrived()
    {
        var report = GrayMoon.App.Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult
        {
            Success = true,
            PublishedParentBranches = [new(1, "Core", "engineering", new string('a', 40))],
            ParentBranchesFoundOnRemote = [new(2, "Site", "engineering", new string('b', 40))],
        });

        Assert.Contains("Published parent branch engineering in Core.", report.Message);
        Assert.Contains("On GitHub now (published or already there): engineering in Site.", report.Message);
    }

    [Fact]
    public void A_permission_that_may_create_a_Feature_does_not_promise_that_nothing_reaches_GitHub()
    {
        const string truth = "Creating a Feature can publish the name of its parent branch on GitHub.";
        var limited = McpCapabilityPresets.All
            .Where(p => p.Capabilities.HasFlag(McpCapabilities.LocalMutation) && p.Description.Contains("Never", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(["Work in Features"], limited.Select(p => p.Label));
        Assert.All(limited, p => Assert.EndsWith(truth, p.Description));
    }

    [Theory]
    [InlineData("ParentHasUnpushedCommits", OperationOutcomeStatus.Blocked)]
    [InlineData("ParentPublicationRequired", OperationOutcomeStatus.Blocked)]
    [InlineData("ParentPublicationFailed", OperationOutcomeStatus.Failed)]
    public void Create_feature_reports_why_a_parent_branch_stopped_it(string condition, OperationOutcomeStatus expected)
    {
        var report = GrayMoon.App.Services.Mcp.Tools.FeatureCreateTool.ToReport(new CreateFeatureResult { Success = false, Condition = condition, Error = "engineering in Core (2 unpushed commits)" });

        Assert.Equal(expected, report.Status);
        Assert.Contains("engineering in Core (2 unpushed commits)", report.Message);
    }

    [Fact]
    public async Task Create_feature_says_that_it_can_publish_a_branch()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "gm_feature_create");

        Assert.DoesNotContain("Local only", tool.Description);
        Assert.Contains("published", tool.Description);
        Assert.True(tool.ProtocolTool.Annotations!.OpenWorldHint);
    }
}
