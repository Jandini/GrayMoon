using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Ai;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.App.Tests.Policy.Characterization;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static GrayMoon.App.Tests.FeatureMembershipPathTests;

namespace GrayMoon.App.Tests;

/// <summary>
/// The name route: the Worker makes a folder from the root of a Feature and the name of a repository. Each operation that
/// takes that route is called for a repository the Feature does not have, and no command may leave the App (R16).
/// </summary>
public sealed class FeatureMembershipCallSiteTests
{
    internal sealed record Asked(SyncStateTestContext Ctx, IServiceProvider Services, WorkspaceFeatureContextId Feature, int RepositoryId, int LinkId, string Name)
    {
        public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    }

    /// <summary>What an operation on one repository answers: its error text, or null when it has none to give.</summary>
    private static readonly Dictionary<string, Func<Asked, Task<string?>>> OneRepository = new()
    {
        ["sync"] = async a => (await a.Get<WorkspaceGitService>().SyncSingleRepositoryAsync(a.RepositoryId, a.Ctx.WorkspaceId, a.Feature)).ErrorMessage,
        ["return to default"] = async a =>
            (await a.Get<WorkspaceGitService>().ReturnToDefaultDirectAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, "feature/x", false, false, default)).ErrorMessage,
        ["push"] = async a => (await a.Get<WorkspacePushService>().PushSingleRepositoryWithUpstreamAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, "feature/x")).ErrorMessage,
        ["update branch"] = async a => (await a.Get<WorkspaceBranchUpdateHandler>().UpdateBranchFromDefaultAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, default)).ErrorMessage,
        ["commit sync"] = async a =>
        {
            string? said = null;
            await a.Get<WorkspaceCommitSyncHandler>().CommitSyncAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, default, null, (_, e) => said ??= e, e => said ??= e);
            return said;
        },
        ["branch refresh"] = async a => (await a.Get<IWorkspaceBranchOperations>().RefreshBranchesAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId)).ErrorText,
        ["checkout"] = async a => (await a.Get<IWorkspaceBranchOperations>().CheckoutAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, "partial", false)).ErrorText,
        ["set upstream"] = async a => (await a.Get<IWorkspaceBranchOperations>().SetUpstreamAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, "partial")).ErrorText,
        ["delete branch"] = async a => (await a.Get<IWorkspaceBranchOperations>().DeleteBranchAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, "old", false, false)).ErrorText,
        ["stage"] = async a => (await a.Get<IWorkspaceGitChangesOperations>().StageAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, GitChangeOperationScope.Repository, [], default)).ErrorMessage,
        ["unstage"] = async a => (await a.Get<IWorkspaceGitChangesOperations>().UnstageAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, GitChangeOperationScope.Repository, [], default)).ErrorMessage,
        ["discard"] = async a => (await a.Get<IWorkspaceGitChangesOperations>().DiscardAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, GitChangeOperationScope.Repository, [], default)).ErrorMessage,
        ["commit"] = async a => (await a.Get<IWorkspaceGitChangesOperations>().CommitAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId, "message", true, default)).ErrorMessage,
        ["historical file"] = async a => (await a.Get<GitRevisionWorkerClient>()
            .GetFileAsync(a.Feature, a.Name, new HistoricalSide(a.RepositoryId, new string('a', 40), "a.md", HistoricalSideKind.After), default)).Error,
        ["document difference"] = async a => (await new WorkspaceDocumentsOperations(
                a.Get<IWorkerBridge>(), a.Get<IWorkspaceContextPathResolver>(), a.Get<IDbContextFactory<AppDbContext>>(), a.Get<IGitChangesWorkerClient>(), null!, null!,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkspaceDocumentsOperations>.Instance)
            .GetDiffAsync(a.Feature, a.LinkId, "a.md", false, default)).ErrorMessage,
        ["AI evidence"] = async a => (await new WorkspaceAiGenerationOperations(
                a.Get<IWorkerBridge>(), a.Get<IDbContextFactory<AppDbContext>>(), a.Get<IWorkspaceContextPathResolver>(), null!, null!, null!, null!,
                Options.Create(new GitChangesOptions()), Options.Create(new AiGenerationOptions()), null!, null!, null!)
            .CollectEvidenceAsync(GitEvidenceKind.Commit, a.Ctx.WorkspaceId, a.Feature, GitCommitEvidenceMode.Staged,
                [new GitEvidenceRepositoryScope { RepositoryId = a.RepositoryId }], new GitEvidenceLimits(), default)).Failure?.Message,
        ["file search of the API"] = async a => (await new WorkspaceFileOperations(
                a.Get<WorkspaceRepository>(), null!, a.Get<IWorkerBridge>(), null!, null!, a.Get<IWorkspaceContextPathResolver>(), a.Get<IDbContextFactory<AppDbContext>>())
            .SearchAsync(a.Ctx.WorkspaceId, a.Feature, "*.md", a.Name, default)).Error,
        ["file search of the page"] = async a =>
        {
            try
            {
                await new WorkspaceFileSearchService(
                        a.Get<IWorkerBridge>(), a.Get<WorkspaceRepository>(), a.Get<IWorkspaceContextPathResolver>(), a.Get<IDbContextFactory<AppDbContext>>())
                    .SearchAsync(a.Ctx.WorkspaceId, a.Feature, "*.md", a.Name);
                return null;
            }
            catch (RepositoryNotInFeatureException refusal)
            {
                return refusal.Message;
            }
        },
    };

    /// <summary>These answer with "nothing" only; the reason is in the log.</summary>
    private static readonly Dictionary<string, Func<Asked, Task<bool>>> OneRepositoryWithoutText = new()
    {
        ["branches"] = a => a.Get<WorkspaceGitService>().RefreshBranchesForRepositoryAsync(a.RepositoryId, a.Ctx.WorkspaceId, a.Feature),
        ["projects"] = a => a.Get<WorkspaceGitService>().RefreshSingleRepositoryProjectsAsync(a.Ctx.WorkspaceId, a.Feature, a.RepositoryId),
        ["version pattern"] = async a =>
            (await a.Get<WorkspaceFileVersionService>().ValidatePatternAgainstFileAsync(a.Ctx.WorkspaceId, a.Feature, a.Name, "version.txt", "{x}")).Count > 0,
    };

    /// <summary>Operations on many repositories. They get the names and ids of all of them, as from a caller that did not filter.</summary>
    private static readonly Dictionary<string, Func<Asked, int[], Task>> ManyRepositories = new()
    {
        ["fetch"] = (a, ids) => a.Get<WorkspaceGitService>().QuickFetchAsync(a.Ctx.WorkspaceId, a.Feature, ids),
        ["projects"] = (a, ids) => a.Get<WorkspaceGitService>().RefreshWorkspaceProjectsAsync(a.Ctx.WorkspaceId, a.Feature, repositoryIds: ids.ToHashSet()),
        ["sync status"] = (a, _) => a.Get<WorkspaceGitService>().GetRepoSyncStatusAsync(a.Ctx.WorkspaceId, a.Feature),
        ["create branches"] = (a, ids) => a.Get<WorkspaceGitService>().CreateBranchesWithOutcomeAsync(a.Ctx.WorkspaceId, a.Feature, "partial", "main", repositoryIds: ids.ToHashSet()),
        ["commit files"] = (a, ids) => a.Get<WorkspaceGitService>().CommitFilePathsAsync(a.Ctx.WorkspaceId, a.Feature,
            [(ids[0], "graymoon-api", ["version.txt"]), (ids[1], AbsentName, ["version.txt"])]),
        ["restore"] = (a, _) => a.Get<WorkspaceGitService>().RestoreDependenciesAsync(a.Ctx.WorkspaceId, a.Feature,
            [("graymoon-api", ["a.csproj"]), (AbsentName, ["a.csproj"])], default),
        ["commit counts"] = (a, ids) => a.Get<WorkspaceGitService>().GetCommitCountsForReposAsync(a.Ctx.WorkspaceId, a.Feature, [(ids[0], "graymoon-api"), (ids[1], AbsentName)]),
        ["sync"] = (a, ids) => a.Get<WorkspaceGitService>().SyncAsync(a.Ctx.WorkspaceId, a.Feature, repositoryIds: ids),
        ["versions of merged pull requests"] = async (a, _) =>
        {
            await a.Get<WorkspaceGitService>().SyncAsync(a.Ctx.WorkspaceId, a.Feature);
            Assert.Contains(a.Ctx.WorkerBridge.Calls, c => c.Command == "GetGitVersionAtDefaultTip");
        },
        ["pull a level"] = (a, ids) => a.Get<WorkspaceCommitSyncHandler>()
            .CommitSyncLevelAsync(a.Ctx.WorkspaceId, a.Feature, ids, default, (_, _) => Task.CompletedTask, (_, _) => { }, _ => { }),
        ["pull one by one"] = async (a, ids) =>
        {
            var (answers, _) = await a.Get<WorkspaceCommitSyncHandler>().PullOneByOneWithoutPushAsync(a.Ctx.WorkspaceId, a.Feature, ids, _ => { }, default);
            Assert.Equal(AbsentMessage, answers.Single(x => x.RepositoryId == ids[1]).Error);
        },
        ["push"] = (a, ids) => a.Get<WorkspacePushService>().RunPushAsync(a.Ctx.WorkspaceId, a.Feature, ids.ToHashSet(), packageRegistriesAlreadySynced: true),
        ["push by level"] = (a, ids) => a.Get<WorkspacePushService>().RunPushReposInLevelOrderAsync(a.Ctx.WorkspaceId, a.Feature, ids.ToHashSet()),
        ["push at once"] = (a, ids) => a.Get<WorkspacePushService>().RunPushReposParallelAsync(a.Ctx.WorkspaceId, a.Feature, ids.ToHashSet()),
        ["push without dependencies"] = async (a, ids) =>
        {
            var push = a.Get<WorkspacePushService>();
            await push.RunPushReposParallelAsync(a.Ctx.WorkspaceId, a.Feature,
                await push.GetPushPayloadWithoutDependenciesAsync(a.Ctx.WorkspaceId, a.Feature.Value), ids.ToHashSet());
        },
        ["commit dependency updates"] = (a, ids) => a.Get<WorkspaceGitService>().CommitDependencyUpdatesAsync(a.Ctx.WorkspaceId, a.Feature,
            [Payload(ids[0], "graymoon-api"), Payload(ids[1], AbsentName)]),
        ["update dependencies"] = (a, _) => a.Get<WorkspaceGitService>().SyncDependenciesAsync(a.Ctx.WorkspaceId, a.Feature),
        ["update version files"] = (a, _) => a.Get<WorkspaceFileVersionService>().UpdateAllVersionsAsync(a.Ctx.WorkspaceId, a.Feature),
        ["check version files"] = (a, _) => a.Get<WorkspaceFileVersionService>().CheckAndPersistFileVersionStatusAsync(a.Ctx.WorkspaceId, a.Feature),
        ["commits that version files name"] = (a, _) => a.Get<WorkspaceFileVersionService>().ReadLiveCommitTokenHeadsAsync(a.Ctx.WorkspaceId, a.Feature),
        ["packages from version files"] = (a, _) => a.Get<WorkspaceFileVersionService>().SyncGeneratedPackageDependenciesAsync(a.Ctx.WorkspaceId, a.Feature),
        ["undo push"] = async (a, _) =>
        {
            await using var db = await a.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var links = await db.WorkspaceRepositories.AsNoTracking().Include(l => l.Repository).Where(l => l.WorkspaceId == a.Ctx.WorkspaceId).ToListAsync();
            await a.Get<WorkspaceUndoPushHandler>().RunUndoPushAsync(a.Ctx.WorkspaceId, a.Feature, links, true, null, default);
        },
    };

    private static SyncDependenciesRepoPayload Payload(int repositoryId, string name) =>
        new(repositoryId, name, 1, [new SyncDependenciesProjectUpdate("a.csproj", [("Pkg", "1.0.0", "2.0.0")])]);

    /// <summary>
    /// Both repositories have what the operations look for: a version file that names both, a project that uses the package of the
    /// other one in an old version, a merged pull request and a stored state. Only the row in the Feature is missing. A second
    /// project uses the package of its own repository in an old version: an update leaves a reference to an absent one alone.
    /// </summary>
    internal static async Task SeedWorkAsync(Asked a, int[] repositoryIds, int[] linkIds)
    {
        await using var db = await a.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        string[] names = ["graymoon-api", AbsentName];
        var projects = new List<WorkspaceProject>();
        for (var i = 0; i < names.Length; i++)
        {
            var file = new WorkspaceFile { WorkspaceId = a.Ctx.WorkspaceId, RepositoryId = repositoryIds[i], FilePath = "a.csproj", FileName = "a.csproj" };
            db.WorkspaceFiles.Add(file);
            await db.SaveChangesAsync();
            db.WorkspaceFileVersionConfigs.Add(new WorkspaceFileVersionConfig
            {
                FileId = file.FileId, VersionPattern = $"API={{@graymoon-api:commit}}\nLIB={{@{AbsentName}:commit}}",
            });
            projects.Add(new WorkspaceProject
            {
                WorkspaceId = a.Ctx.WorkspaceId, WorkspaceFeatureContextId = a.Feature.Value, RepositoryId = repositoryIds[i],
                ProjectName = names[i], PackageId = names[i], ProjectFilePath = "a.csproj", TargetFramework = "net10.0",
            });
            projects.Add(new WorkspaceProject
            {
                WorkspaceId = a.Ctx.WorkspaceId, WorkspaceFeatureContextId = a.Feature.Value, RepositoryId = repositoryIds[i],
                ProjectName = names[i] + ".Sample", PackageId = names[i] + ".Sample", ProjectFilePath = "sample.csproj", TargetFramework = "net10.0",
            });
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == a.Feature.Value && s.WorkspaceRepositoryId == linkIds[i]).ExecuteDeleteAsync();
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = a.Feature.Value, WorkspaceRepositoryId = linkIds[i], BranchName = "partial", HeadCommit = new string('a', 40), GitVersion = "2.0.0",
            });
            db.WorkspaceRepositoryContextPullRequests.Add(new WorkspaceRepositoryContextPullRequest
            {
                WorkspaceFeatureContextId = a.Feature.Value, WorkspaceRepositoryId = linkIds[i], PullRequestNumber = 1, State = "closed",
                MergedAt = DateTimeOffset.UtcNow, LastCheckedAt = DateTime.UtcNow,
            });
        }

        db.WorkspaceProjects.AddRange(projects);
        await db.SaveChangesAsync();
        db.ProjectDependencies.AddRange(
            new ProjectDependency { DependentProjectId = projects[0].ProjectId, ReferencedProjectId = projects[2].ProjectId, Version = "1.0.0" },
            new ProjectDependency { DependentProjectId = projects[2].ProjectId, ReferencedProjectId = projects[0].ProjectId, Version = "1.0.0" },
            new ProjectDependency { DependentProjectId = projects[1].ProjectId, ReferencedProjectId = projects[0].ProjectId, Version = "1.0.0" },
            new ProjectDependency { DependentProjectId = projects[3].ProjectId, ReferencedProjectId = projects[2].ProjectId, Version = "1.0.0" });
        await db.SaveChangesAsync();
    }

    public static TheoryData<string> OneRepositoryNames => [.. OneRepository.Keys];
    public static TheoryData<string> OneRepositoryWithoutTextNames => [.. OneRepositoryWithoutText.Keys];
    public static TheoryData<string> ManyRepositoriesNames => [.. ManyRepositories.Keys];

    [Theory]
    [MemberData(nameof(OneRepositoryNames))]
    public async Task An_operation_on_a_repository_the_Feature_does_not_have_says_so_and_sends_nothing(string operation)
    {
        await using var ctx = await CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentId, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        ctx.WorkerBridge.Calls.Clear();

        var said = await OneRepository[operation](new Asked(ctx, scope.ServiceProvider, feature, absentId, absentLinkId, AbsentName));

        Assert.Equal(AbsentMessage, said);
        Assert.Empty(ctx.WorkerBridge.Calls);

        // The same call for a member goes to the Worker, so nothing else has stopped the first one.
        await OneRepository[operation](new Asked(ctx, scope.ServiceProvider, feature, ctx.RepositoryId, ctx.WorkspaceRepositoryId, "graymoon-api"));
        Assert.NotEmpty(ctx.WorkerBridge.Calls);
    }

    /// <summary>A Feature makes no other branch in any of its repositories, so that rule answers first.</summary>
    [Fact]
    public async Task No_branch_is_created_in_a_repository_the_Feature_does_not_have()
    {
        await using var ctx = await CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentId, _) = await SeedPartialFeatureAsync(ctx, scope);
        ctx.WorkerBridge.Calls.Clear();

        var answer = await scope.ServiceProvider.GetRequiredService<IWorkspaceBranchOperations>().CreateBranchAsync(ctx.WorkspaceId, feature, absentId, "partial", "main");

        Assert.False(answer.IsSuccessStatus);
        Assert.Empty(ctx.WorkerBridge.Calls);
    }

    [Theory]
    [MemberData(nameof(OneRepositoryWithoutTextNames))]
    public async Task An_operation_that_gives_no_reason_does_nothing_for_a_repository_the_Feature_does_not_have(string operation)
    {
        await using var ctx = await CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentId, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        ctx.WorkerBridge.Calls.Clear();

        Assert.False(await OneRepositoryWithoutText[operation](new Asked(ctx, scope.ServiceProvider, feature, absentId, absentLinkId, AbsentName)));
        Assert.Empty(ctx.WorkerBridge.Calls);

        await OneRepositoryWithoutText[operation](new Asked(ctx, scope.ServiceProvider, feature, ctx.RepositoryId, ctx.WorkspaceRepositoryId, "graymoon-api"));
        Assert.NotEmpty(ctx.WorkerBridge.Calls);
    }

    [Theory]
    [MemberData(nameof(ManyRepositoriesNames))]
    public async Task An_operation_on_many_repositories_works_on_the_members_only(string operation)
    {
        await using var ctx = await CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentId, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        ctx.WorkerBridge.Calls.Clear();

        var asked = new Asked(ctx, scope.ServiceProvider, feature, absentId, absentLinkId, AbsentName);
        await SeedWorkAsync(asked, [ctx.RepositoryId, absentId], [ctx.WorkspaceRepositoryId, absentLinkId]);

        await ManyRepositories[operation](asked, [ctx.RepositoryId, absentId]);

        var sent = ctx.WorkerBridge.Calls.SelectMany(c => NamedRepositories(System.Text.Json.JsonSerializer.SerializeToElement(c.Args))).ToList();
        Assert.NotEmpty(sent);
        Assert.All(sent, name => Assert.Equal("graymoon-api", name));
    }

    /// <summary>The repositories a command works in: one name, a list of names, or files with a name each.</summary>
    private static IEnumerable<string?> NamedRepositories(System.Text.Json.JsonElement args)
    {
        if (args.TryGetProperty("repositoryName", out var one))
            yield return one.GetString();
        if (args.TryGetProperty("repositoryNames", out var many))
        {
            foreach (var name in many.EnumerateArray())
                yield return name.GetString();
        }

        if (args.TryGetProperty("files", out var files) && files.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var file in files.EnumerateArray().Where(f => f.ValueKind == System.Text.Json.JsonValueKind.Object))
                yield return file.GetProperty("repositoryName").GetString();
        }
    }

    /// <summary>These send no command themselves: they give the folders that are scanned, opened or shown.</summary>
    [Fact]
    public async Task Folders_for_a_scan_an_editor_and_the_documents_are_those_of_the_members()
    {
        await using var ctx = await CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, _) = await SeedPartialFeatureAsync(ctx, scope);
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var factory = ctx.Resolve<IDbContextFactory<AppDbContext>>();

        var targets = await GitChangesMonitorTargets.ResolveAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), resolver, ctx.WorkspaceId, feature, null, default);
        var launch = await new GrayMoon.App.Services.Features.WorkspaceNativeLaunchService(
            resolver, scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>(), factory).ResolveContextLaunchPathsAsync(feature);
        var overlay = await new WorkspaceDocumentsOperations(
                ctx.WorkerBridge, resolver, factory, scope.ServiceProvider.GetRequiredService<IGitChangesWorkerClient>(), null!, null!,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkspaceDocumentsOperations>.Instance)
            .GetGitOverlayAsync(ctx.WorkspaceId, feature, default);

        Assert.Equal([ctx.RepositoryId], targets.Select(t => t.RepositoryId));
        Assert.Contains("graymoon-api", System.Text.Json.JsonSerializer.Serialize(launch));
        Assert.DoesNotContain(AbsentName, System.Text.Json.JsonSerializer.Serialize(launch));
        Assert.Equal(["graymoon-api"], overlay.Repositories.Select(r => r.RepositoryName));
    }

    [Theory]
    [InlineData(WorkspaceFeatureRepositoryState.Ready, 1)]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, 0)]
    public async Task The_version_of_a_repository_that_leaves_the_Feature_is_not_calculated(WorkspaceFeatureRepositoryState state, int calculations)
    {
        await using var s = await EffectiveVersionScenario.CreateAsync();
        var feature = await s.AddFeatureAsync();
        await s.WithDbAsync(db => db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == s.ProducerLinkId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, state)));

        await s.ResolveAsync(feature);

        Assert.Equal(calculations, s.BranchPointCalls);
    }

    internal static async Task<SyncStateTestContext> CreateAsync()
    {
        var ctx = await PolicyHarness.CreateAsync(services => services.AddScoped<GitRevisionWorkerClient>());
        await ctx.UseDotNetDependencyProfileAsync();
        return ctx;
    }
}
