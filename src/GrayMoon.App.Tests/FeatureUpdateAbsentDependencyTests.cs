using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Tests.Policy.Characterization;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.FeatureMembershipPathTests;

namespace GrayMoon.App.Tests;

/// <summary>R23: Update leaves what refers to a repository the Feature does not have as it is, and says which repositories those are.</summary>
public sealed class FeatureUpdateAbsentDependencyTests
{
    [Fact]
    public async Task Update_changes_no_reference_to_an_absent_repository_and_lists_it()
    {
        await using var ctx = await StartAsync();
        var (feature, absentId, absentLinkId) = await SeedAsync(ctx);

        var result = await UpdateAsync(ctx, feature);

        Assert.True(result.Success);
        var absent = Assert.Single(result.AbsentDependencies!);
        Assert.Equal((absentId, AbsentName), (absent.RepositoryId, absent.RepositoryName));
        Assert.Equal(["package reference", "version file"], absent.Kinds);
        Assert.Equal(["graymoon-api"], absent.Dependents);
        Assert.StartsWith("Not in this Feature.", absent.Message, StringComparison.Ordinal);
        Assert.Contains("gm_feature_add_repositories", absent.Message, StringComparison.Ordinal);
        Assert.Empty(result.Skipped);

        // Its package is in no change of a project file, and its token has no value, so the Worker keeps the line.
        Assert.All(ctx.WorkerBridge.Calls.Where(c => c.Command == "SyncRepositoryDependencies"),
            c => Assert.DoesNotContain(AbsentName, JsonSerializer.Serialize(c.Args), StringComparison.Ordinal));
        var tokens = JsonSerializer.SerializeToElement(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "UpdateFileVersions").Args).GetProperty("tokenValues");
        Assert.DoesNotContain(tokens.EnumerateObject(), t => t.Name.Contains(AbsentName, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tokens.EnumerateObject(), t => t.Name.Contains("graymoon-api", StringComparison.OrdinalIgnoreCase));
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.False(await db.WorkspaceFeatureRepositories.AnyAsync(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == absentLinkId));
    }

    /// <summary>A repository that is being added is named by the policy, with its own reason, and once.</summary>
    [Fact]
    public async Task A_dependency_that_is_a_member_or_is_being_added_is_not_listed_as_absent()
    {
        await using var ctx = await StartAsync();
        var (feature, _, absentLinkId) = await SeedAsync(ctx);

        await SetRowAsync(ctx, feature, absentLinkId, WorkspaceFeatureRepositoryState.Pending);
        var admitting = await UpdateAsync(ctx, feature);
        Assert.Null(admitting.AbsentDependencies);
        Assert.Equal([AbsentName], admitting.Skipped.Select(s => s.RepositoryName));

        await SetRowAsync(ctx, feature, absentLinkId, WorkspaceFeatureRepositoryState.Ready);
        Assert.Null((await UpdateAsync(ctx, feature)).AbsentDependencies);
        Assert.Null((await UpdateAsync(ctx, await ctx.GetSpecialContextIdAsync())).AbsentDependencies);
    }

    /// <summary>The scope of the project files is the choice of the caller; the version files of the other members are updated too.</summary>
    [Fact]
    public async Task Only_a_dependency_in_the_scope_of_the_update_is_listed()
    {
        await using var ctx = await StartAsync();
        var (feature, _, _) = await SeedAsync(ctx);

        Assert.Equal(["version file"], Assert.Single((await UpdateAsync(ctx, feature, chosen: [ctx.RepositoryId + 1000])).AbsentDependencies!).Kinds);
        Assert.Equal(["package reference", "version file"], Assert.Single((await UpdateAsync(ctx, feature, chosen: [ctx.RepositoryId])).AbsentDependencies!).Kinds);
    }

    /// <summary>An update that stops at any of its checks has left the same references alone as one that finishes.</summary>
    [Theory]
    [InlineData("project files")]
    [InlineData("commits")]
    [InlineData("commit of a level")]
    public async Task An_update_that_fails_still_lists_the_absent_repositories(string failure)
    {
        await using var ctx = await StartAsync();
        var (feature, absentId, _) = await SeedAsync(ctx);
        ctx.WorkerBridge.Respond(
            failure switch { "project files" => "RefreshRepositoryProjects", "commits" => GrayMoon.Abstractions.Worker.WorkerHubMethods.GetHeadCommits, _ => "StageAndCommit" },
            _ => new WorkerCommandResponse(false, null, "Access denied."));
        ctx.WorkerBridge.Respond("UpdateFileVersions", new { updatedCount = 1 });
        if (failure == "commits")
        {
            await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            await db.WorkspaceFileVersionConfigs.ExecuteUpdateAsync(s => s.SetProperty(c => c.VersionPattern, c => c.VersionPattern + "\nSHA={@graymoon-api:commit}"));
        }

        var result = await UpdateAsync(ctx, feature);

        Assert.False(result.Success);
        var absent = Assert.Single(result.AbsentDependencies!);
        Assert.Equal(absentId, absent.RepositoryId);
        Assert.Equal(["package reference", "version file"], absent.Kinds);
        // A level that the run was not to reach is not in its scope.
        Assert.Null((await UpdateAsync(ctx, feature, maxLevel: 0)).AbsentDependencies);
    }

    /// <summary>A Workspace that updates version files only.</summary>
    [Fact]
    public async Task An_update_of_version_files_only_lists_the_absent_repositories_that_a_version_file_names()
    {
        await using var ctx = await StartAsync(updatesProjects: false);
        var (feature, _, _) = await SeedAsync(ctx);

        Assert.Equal(["version file"], Assert.Single((await UpdateAsync(ctx, feature)).AbsentDependencies!).Kinds);
    }

    private static async Task<SyncStateTestContext> StartAsync(bool updatesProjects = true)
    {
        var ctx = await PolicyHarness.CreateAsync();
        if (updatesProjects)
            await ctx.UseDotNetDependencyProfileAsync();
        ctx.WorkerBridge.Respond("RefreshRepositoryProjects", data: null);
        return ctx;
    }

    /// <summary>
    /// The member uses the package of the absent repository in an old version, and its version file has a line for each of them.
    /// The projects of the Feature are those of the member, so only the main checkouts have the dependency.
    /// </summary>
    private static async Task<(WorkspaceFeatureContextId Feature, int AbsentId, int AbsentLinkId)> SeedAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var (feature, absentId, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        var special = await ctx.GetSpecialContextIdAsync();
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        WorkspaceProject Project(WorkspaceFeatureContextId context, int repositoryId, string name)
        {
            var project = new WorkspaceProject
            {
                WorkspaceId = ctx.WorkspaceId, WorkspaceFeatureContextId = context.Value, RepositoryId = repositoryId,
                ProjectName = name, PackageId = name, ProjectFilePath = $"{name}.csproj", TargetFramework = "net10.0",
            };
            db.WorkspaceProjects.Add(project);
            return project;
        }

        Project(feature, ctx.RepositoryId, "graymoon-api");
        var member = Project(special, ctx.RepositoryId, "graymoon-api");
        var absent = Project(special, absentId, AbsentName);
        var file = new WorkspaceFile { WorkspaceId = ctx.WorkspaceId, RepositoryId = ctx.RepositoryId, FilePath = "versions.env", FileName = "versions.env" };
        db.WorkspaceFiles.Add(file);
        await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = "partial", GitVersion = "2.0.0",
            DependencyLevel = 1, OutOfDateFileRepos = 1, OutOfDateFileLines = 1, SyncStatus = RepoSyncStatus.InSync,
        });
        await db.SaveChangesAsync();
        db.ProjectDependencies.Add(new ProjectDependency { DependentProjectId = member.ProjectId, ReferencedProjectId = absent.ProjectId, Version = "0.1.0" });
        db.WorkspaceFileVersionConfigs.Add(new WorkspaceFileVersionConfig { FileId = file.FileId, VersionPattern = $"API={{graymoon-api}}\nLIB={{{AbsentName}}}" });
        await db.SaveChangesAsync();
        return (feature, absentId, absentLinkId);
    }

    private static async Task<DependencyUpdateRunResult> UpdateAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId context, int[]? chosen = null, int? maxLevel = null)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceUpdateOperations>().UpdateAsync(
            ctx.WorkspaceId, context, CancellationToken.None, null, (_, _) => { }, (_, _) => { }, repoIdsToUpdate: chosen?.ToHashSet(), maxLevel: maxLevel);
    }
}
