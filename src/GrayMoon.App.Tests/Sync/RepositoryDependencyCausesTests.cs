using GrayMoon.App.Models;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Sync;

/// <summary>
/// What the Dependencies page shows about one repository pair, and the level each repository has, both for one context.
/// Fixture: repo-a depends on repo-b through one project, at 1.0.0 in the Workspace and 2.0.0-feature in the Feature.
/// </summary>
public sealed class RepositoryDependencyCausesTests
{
    private static Task<IReadOnlyList<RepositoryDependencyCause>> CausesAsync(ContextScopingTestContext ctx, AsyncServiceScope scope, int contextId, int dependent, int referenced)
        => ctx.Repo(scope).GetRepositoryDependencyCausesAsync(ctx.WorkspaceId, new WorkspaceFeatureContextId(contextId), dependent, referenced);

    [Fact]
    public async Task A_project_cause_comes_from_the_asked_context_only()
    {
        await using var ctx = await ContextScopingTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();

        var workspace = Assert.Single(await CausesAsync(ctx, scope, ctx.SpecialContextId, ctx.RepoAId, ctx.RepoBId));
        var feature = Assert.Single(await CausesAsync(ctx, scope, ctx.FeatureContextId, ctx.RepoAId, ctx.RepoBId));

        Assert.Equal(RepositoryDependencyCauseKind.Project, workspace.Kind);
        Assert.Equal("1.0.0", workspace.Version);
        Assert.Equal("2.0.0-feature", feature.Version);
    }

    [Fact]
    public async Task The_opposite_direction_has_no_cause()
    {
        await using var ctx = await ContextScopingTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();

        Assert.Empty(await CausesAsync(ctx, scope, ctx.SpecialContextId, ctx.RepoBId, ctx.RepoAId));
    }

    [Fact]
    public async Task Every_kind_of_cause_is_listed_and_tests_come_after_other_projects()
    {
        await using var ctx = await ContextScopingTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var db = ctx.Db(scope);
        WorkspaceProject Project(int repositoryId, string name, ProjectType type, bool generated = false) => new()
        {
            WorkspaceId = ctx.WorkspaceId,
            WorkspaceFeatureContextId = ctx.SpecialContextId,
            RepositoryId = repositoryId,
            ProjectName = name,
            PackageId = generated ? name : null,
            ProjectType = type,
            ProjectFilePath = generated ? string.Empty : $"src/{name}.csproj",
            TargetFramework = "net10.0",
            IsGenerated = generated,
        };
        var test = Project(ctx.RepoAId, "A.Tests", ProjectType.Test);
        var generated = Project(ctx.RepoBId, "B.Generated", ProjectType.Package, generated: true);
        db.WorkspaceProjects.AddRange(test, generated);
        var file = new WorkspaceFile { WorkspaceId = ctx.WorkspaceId, RepositoryId = ctx.RepoAId, FileName = "versions.env", FilePath = "deploy/versions.env" };
        db.WorkspaceFiles.Add(file);
        await db.SaveChangesAsync();
        db.ProjectDependencies.AddRange(
            new ProjectDependency { DependentProjectId = test.ProjectId, ReferencedProjectId = ctx.WorkspaceProjectBId, Version = "1.0.0" },
            new ProjectDependency { DependentProjectId = ctx.WorkspaceProjectAId, ReferencedProjectId = generated.ProjectId, Version = "3.0.0" });
        db.WorkspaceFileVersionConfigs.Add(new WorkspaceFileVersionConfig { FileId = file.FileId, VersionPattern = "B={repo-b}\nAGAIN={repo-b}" });
        db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency
        {
            DependentWorkspaceRepositoryId = ctx.WorkspaceRepositoryAId,
            ReferencedWorkspaceRepositoryId = ctx.WorkspaceRepositoryBId,
        });
        await db.SaveChangesAsync();

        var causes = await CausesAsync(ctx, scope, ctx.SpecialContextId, ctx.RepoAId, ctx.RepoBId);

        Assert.Equal(5, causes.Count);
        Assert.All(causes.Take(2), c => Assert.False(c.IsTest));
        Assert.Contains(causes.Take(2), c => c.Kind == RepositoryDependencyCauseKind.Project);
        Assert.Contains(causes.Take(2), c => c.Kind == RepositoryDependencyCauseKind.GeneratedPackage && c.ReferencedName == "B.Generated" && c.Version == "3.0.0");
        Assert.Equal("A.Tests", causes[2].DependentName);
        Assert.EndsWith("(test)", DependencyTypeUi.Describe(causes[2]));
        Assert.Equal("Version file deploy/versions.env", DependencyTypeUi.Describe(causes[3]));
        Assert.Equal("Custom dependency", DependencyTypeUi.Describe(causes[4]));
    }

    /// <summary>The level filter of the page read the shared link, so a Feature showed the Workspace's levels.</summary>
    [Fact]
    public async Task A_feature_graph_has_the_levels_of_its_own_context_and_never_the_workspaces()
    {
        await using var ctx = await ContextScopingTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var db = ctx.Db(scope);
        (await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceRepositoryId == ctx.WorkspaceRepositoryAId)).DependencyLevel = 2;
        (await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceRepositoryId == ctx.WorkspaceRepositoryBId)).DependencyLevel = 1;
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = ctx.FeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryAId,
            DependencyLevel = 7,
        });
        await db.SaveChangesAsync();

        async Task<Dictionary<int, int?>> LevelsAsync(int contextId)
            => (await ctx.Repo(scope).GetRepositoryDependencyGraphAsync(ctx.WorkspaceId, (WorkspaceFeatureContextId?)new WorkspaceFeatureContextId(contextId)))
                .Nodes.ToDictionary(n => n.RepositoryId, n => n.DependencyLevel);

        var workspace = await LevelsAsync(ctx.SpecialContextId);
        var feature = await LevelsAsync(ctx.FeatureContextId);

        Assert.Equal((2, 1), (workspace[ctx.RepoAId], workspace[ctx.RepoBId]));
        Assert.Equal(7, feature[ctx.RepoAId]);
        Assert.Null(feature[ctx.RepoBId]);
    }
}
