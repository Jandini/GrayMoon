using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>What an agent reads in a Feature about the repositories that are not in it.</summary>
public sealed class McpScopedFeatureTests
{
    private const int Core = 0;
    private const int Api = 1;
    private const int Web = 2;
    private const int Docs = 3;

    /// <summary>
    /// alpha has four repositories. In the main checkouts web uses the packages of api and core, and api that of core. The
    /// Feature has core and api. What it knows about web and docs is what the main checkouts say.
    /// </summary>
    private sealed record Seed(McpTestServer Server, int WorkspaceId, int ContextId, int FeatureId, int[] Ids, int[] LinkIds)
    {
        public async Task SetRowAsync(int repository, WorkspaceFeatureRepositoryState? state, string? lastError = null)
        {
            await using var db = await Server.CreateDbAsync();
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == FeatureId && r.WorkspaceRepositoryId == LinkIds[repository]).ExecuteDeleteAsync();
            if (state is not { } value)
                return;
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = FeatureId, WorkspaceRepositoryId = LinkIds[repository], WorktreePath = $@"C:\example\alpha\features\one\{repository}",
                State = value, LastError = lastError, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        public async Task<List<(int, WorkspaceFeatureRepositoryState)>> RowsAsync()
        {
            await using var db = await Server.CreateDbAsync();
            return [.. (await db.WorkspaceFeatureRepositories.AsNoTracking().OrderBy(r => r.WorkspaceRepositoryId).ToListAsync()).Select(r => (r.WorkspaceRepositoryId, r.State))];
        }

        public async Task<int> StoreProjectAsync(int contextId, int repository, string name, params int[] uses)
        {
            await using var db = await Server.CreateDbAsync();
            var project = new WorkspaceProject
            {
                WorkspaceId = WorkspaceId, WorkspaceFeatureContextId = contextId, RepositoryId = Ids[repository],
                ProjectName = name, PackageId = name, ProjectFilePath = $"{name}.csproj", TargetFramework = "net10.0",
            };
            project.RefreshIdentityKey();
            db.WorkspaceProjects.Add(project);
            await db.SaveChangesAsync();
            db.ProjectDependencies.AddRange(uses.Select(id => new ProjectDependency { DependentProjectId = project.ProjectId, ReferencedProjectId = id, Version = "1.0.0" }));
            await db.SaveChangesAsync();
            return project.ProjectId;
        }
    }

    private static async Task<Seed> SeedAsync(McpTestServer server)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 4);
        int featureId;
        int[] ids, linkIds;
        await using (var db = await server.CreateDbAsync())
        {
            var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
            (ids, linkIds) = ([.. links.Select(l => l.RepositoryId)], [.. links.Select(l => l.WorkspaceRepositoryId)]);
            var now = DateTime.UtcNow;
            var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            featureId = context.WorkspaceFeatureContextId;
            db.WorkspaceRepositoryContextStates.AddRange(new[] { Core, Api }.Select(i => new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = featureId, WorkspaceRepositoryId = linkIds[i], BranchName = "one", SyncStatus = RepoSyncStatus.InSync, DependencyLevel = i + 1,
            }));
            await db.SaveChangesAsync();
        }

        var seed = new Seed(server, workspaceId, contextId, featureId, ids, linkIds);
        foreach (var context in new[] { contextId, featureId })
        {
            var core = await seed.StoreProjectAsync(context, Core, "Core");
            var api = await seed.StoreProjectAsync(context, Api, "Api", core);
            if (context == contextId)
            {
                await seed.StoreProjectAsync(context, Web, "Web", core, api);
                await seed.StoreProjectAsync(context, Docs, "Docs");
            }
        }

        await seed.SetRowAsync(Core, WorkspaceFeatureRepositoryState.Ready);
        await seed.SetRowAsync(Api, WorkspaceFeatureRepositoryState.Ready);
        return seed;
    }

    private static async Task<(string Status, JsonElement Payload)> CallAsync(McpClient client, string tool, object arguments) =>
        McpResultReader.Read(await RawAsync(client, tool, arguments));

    private static Task<CallToolResult> RawAsync(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static List<(int, bool)> Marked(JsonElement repositories) =>
        [.. repositories.EnumerateArray().Select(r => (r.GetProperty("id").GetInt32(), r.GetProperty("member").GetBoolean()))];

    private static int[] Ids(JsonElement repositories) => [.. repositories.EnumerateArray().Select(r => r.GetProperty("id").GetInt32())];

    /// <summary>R22, R20, R21.</summary>
    [Fact]
    public async Task A_repository_that_depends_on_a_member_is_affected_also_when_the_Feature_does_not_have_it()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var rows = await seed.RowsAsync();

        var (status, payload) = await CallAsync(client, "gm_workspace_status",
            new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, view = "dependencies", repositoryIds = new[] { seed.Ids[Core] } });

        Assert.Equal("result=matches coverage=complete", status);
        var impact = Assert.Single(payload.GetProperty("impact").EnumerateArray());
        Assert.Equal([seed.Ids[Api], seed.Ids[Web]], Ids(impact.GetProperty("affected")).Order());
        Assert.True(impact.GetProperty("member").GetBoolean());
        Assert.Equal([(seed.Ids[Api], true), (seed.Ids[Web], false)], Marked(impact.GetProperty("affected")).Order());
        Assert.Equal("gm_feature_add_repositories", payload.GetProperty("addAbsentWith").GetString());
        Assert.Contains("main checkouts", payload.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Equal(rows, await seed.RowsAsync());
    }

    /// <summary>R22: a repository without a project in the main checkouts can depend on anything.</summary>
    [Fact]
    public async Task A_repository_whose_dependencies_are_not_known_is_named_and_the_answer_is_partial()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
            await db.WorkspaceProjects.Where(p => p.RepositoryId == seed.Ids[Docs]).ExecuteDeleteAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        foreach (var asked in new[] { null, new[] { seed.Ids[Core] } })
        {
            var (status, payload) = await DependenciesAsync(client, seed, asked);

            Assert.Equal("result=matches coverage=partial", status);
            Assert.Equal([seed.Ids[Docs]], Ids(payload.GetProperty("edgesUnknown")));
        }
    }

    /// <summary>A member that was not read in the main checkouts can use an absent repository there, and nobody knows it.</summary>
    [Fact]
    public async Task A_member_without_a_project_in_the_main_checkouts_is_named_and_the_answer_is_partial()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
        {
            await db.WorkspaceProjects.Where(p => p.RepositoryId == seed.Ids[Api] && p.WorkspaceFeatureContextId == seed.ContextId).ExecuteDeleteAsync();
            db.WorkspaceProjects.Add(new WorkspaceProject
            {
                WorkspaceId = seed.WorkspaceId, WorkspaceFeatureContextId = seed.ContextId, RepositoryId = seed.Ids[Api],
                ProjectName = "Made", PackageId = "Made", ProjectFilePath = "made", TargetFramework = "net10.0", IsGenerated = true,
            });
            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = await DependenciesAsync(client, seed, [seed.Ids[Core]]);

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal([seed.Ids[Api]], Ids(payload.GetProperty("edgesUnknown")));
    }

    /// <summary>A long list shows its first ones, says how many there are, and has the ids of the rest for repositoryIds.</summary>
    [Fact]
    public async Task Long_lists_are_cut_with_the_count_and_the_ids_of_the_rest()
    {
        const int Extra = 30;
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
        {
            var connectorId = await db.Repositories.Select(r => r.ConnectorId).FirstAsync();
            for (var i = 0; i < Extra; i++)
            {
                var repository = new Repository { ConnectorId = connectorId, RepositoryName = $"extra-{i:00}", OrgName = "acme", Visibility = "Public", CloneUrl = $"https://github.com/acme/extra-{i}.git" };
                db.Repositories.Add(repository);
                await db.SaveChangesAsync();
                var link = new WorkspaceRepositoryLink { WorkspaceId = seed.WorkspaceId, RepositoryId = repository.RepositoryId };
                db.WorkspaceRepositories.Add(link);
                await db.SaveChangesAsync();
                db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency { DependentWorkspaceRepositoryId = link.WorkspaceRepositoryId, ReferencedWorkspaceRepositoryId = seed.LinkIds[Core] });
            }

            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, status) = await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId });
        var rest = AssertCut(status, "absentRepositories", "absentCount", "absentMoreIds", Extra + 2);
        var (_, whole) = await DependenciesAsync(client, seed);
        AssertCut(whole, "absentRepositories", "absentCount", "absentMoreIds", Extra + 2);
        AssertCut(whole, "edgesUnknown", "edgesUnknownCount", "edgesUnknownMoreIds", Extra);
        var (_, asked) = await DependenciesAsync(client, seed, [seed.Ids[Core]]);
        AssertCut(asked.GetProperty("impact")[0], "affected", "affectedCount", "affectedMoreIds", Extra + 2);

        // The ids of the rest are what both views take.
        Assert.All([status, whole, asked], p => Assert.Contains("repositoryIds", p.GetProperty("moreNote").GetString(), StringComparison.Ordinal));
        var (_, named) = await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, repositoryIds = rest });
        Assert.Equal(rest, Ids(named.GetProperty("notInFeature")).Order());
        Assert.Equal(rest, (await DependenciesAsync(client, seed, rest)).Payload.GetProperty("impact").EnumerateArray().Select(i => i.GetProperty("repositoryId").GetInt32()));
        Assert.Equal(rest, rest.Distinct());

        static int[] AssertCut(JsonElement of, string list, string count, string more, int total)
        {
            var shown = Ids(of.GetProperty(list));
            var others = of.GetProperty(more).EnumerateArray().Select(i => i.GetInt32()).ToArray();
            Assert.Equal((20, total), (shown.Length, of.GetProperty(count).GetInt32()));
            Assert.Equal(total, shown.Concat(others).Distinct().Count());
            return [.. others.Order()];
        }
    }

    [Fact]
    public async Task A_package_that_is_ambiguous_only_in_the_main_checkouts_makes_the_answer_of_a_scoped_Feature_partial()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using (var db = await server.CreateDbAsync())
        {
            db.AmbiguousPackageReferences.Add(new AmbiguousPackageReference
            {
                PackageId = "Twice",
                DependentProjectId = await db.WorkspaceProjects.Where(p => p.WorkspaceFeatureContextId == seed.ContextId && p.ProjectName == "Api").Select(p => p.ProjectId).SingleAsync(),
            });
            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = await DependenciesAsync(client, seed);
        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal("Twice", Assert.Single(payload.GetProperty("ambiguousPackages").EnumerateArray()).GetString());

        await seed.SetRowAsync(Web, WorkspaceFeatureRepositoryState.Ready);
        await seed.SetRowAsync(Docs, WorkspaceFeatureRepositoryState.Ready);
        Assert.Equal("result=matches coverage=complete", (await DependenciesAsync(client, seed)).Status);
    }

    [Fact]
    public async Task The_dependencies_view_answers_for_an_absent_repository_and_its_levels_are_those_of_the_members()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        // A state row that a repository outside left does not make it one of a level.
        await using (var db = await server.CreateDbAsync())
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = seed.FeatureId, WorkspaceRepositoryId = seed.LinkIds[Web], DependencyLevel = 3 });
            // The order a person set: core after docs.
            db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency { DependentWorkspaceRepositoryId = seed.LinkIds[Core], ReferencedWorkspaceRepositoryId = seed.LinkIds[Docs] });
            await db.SaveChangesAsync();
        }

        await seed.SetRowAsync(Web, WorkspaceFeatureRepositoryState.NeedsRepair, "The folder is gone.");
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, payload) = await DependenciesAsync(client, seed, [seed.Ids[Web], seed.Ids[Core]]);

        var web = payload.GetProperty("impact")[0];
        Assert.Equal((false, "needs_repair"), (web.GetProperty("member").GetBoolean(), web.GetProperty("state").GetString()));
        Assert.Equal([(seed.Ids[Core], true), (seed.Ids[Api], true)], Marked(web.GetProperty("dependsOn")));
        Assert.Equal("project", Assert.Single(web.GetProperty("dependsOn")[0].GetProperty("kinds").EnumerateArray()).GetString());
        var docs = Assert.Single(payload.GetProperty("impact")[1].GetProperty("dependsOn").EnumerateArray());
        Assert.Equal((seed.Ids[Docs], false, "absent"), (docs.GetProperty("id").GetInt32(), docs.GetProperty("member").GetBoolean(), docs.GetProperty("state").GetString()));
        Assert.Equal("custom", Assert.Single(docs.GetProperty("kinds").EnumerateArray()).GetString());
        Assert.Equal([seed.Ids[Core], seed.Ids[Api]], payload.GetProperty("levels").EnumerateArray().SelectMany(l => l.GetProperty("repositoryIds").EnumerateArray()).Select(i => i.GetInt32()));

        // Without repositories the view still names each one that is no member.
        var (_, whole) = await DependenciesAsync(client, seed);
        Assert.Equal([seed.Ids[Docs]], Ids(whole.GetProperty("absentRepositories")));
        Assert.Equal([seed.Ids[Web]], Ids(whole.GetProperty("unfinishedRepositories")));

        Assert.Equal("RepositoryNotInContext", (await DependenciesAsync(client, seed, [seed.Ids[Web], 999])).Payload.GetProperty("reason").GetString());
    }

    /// <summary>R32, and design section 5.3 for the repositories that are not finished.</summary>
    [Fact]
    public async Task The_first_page_of_the_status_says_what_the_Feature_lacks_and_how_to_add_it()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, scoped) = await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, limit = 1 });
        Assert.Equal([(seed.Ids[Web], "alpha-repo2"), (seed.Ids[Docs], "alpha-repo3")],
            scoped.GetProperty("absentRepositories").EnumerateArray().Select(r => (r.GetProperty("id").GetInt32(), r.GetProperty("name").GetString()!)));
        Assert.Equal("gm_feature_add_repositories", scoped.GetProperty("addAbsentWith").GetString());
        Assert.Equal(2, scoped.GetProperty("absentCount").GetInt32());
        Assert.False(scoped.TryGetProperty("absentMoreIds", out _));
        Assert.False(scoped.TryGetProperty("unfinishedRepositories", out _));
        var (_, second) = await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, limit = 1, cursor = scoped.GetProperty("nextCursor").GetString() });
        AssertNothingLacks(second);

        await seed.SetRowAsync(Web, WorkspaceFeatureRepositoryState.Pending, "The disk is full.");
        await seed.SetRowAsync(Docs, WorkspaceFeatureRepositoryState.NeedsRepair, "The folder is gone.");
        var (_, unfinished) = await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId });
        Assert.False(unfinished.TryGetProperty("absentRepositories", out _));
        Assert.Equal(
            [(seed.Ids[Web], "admitting", "The disk is full.", "add_repositories"), (seed.Ids[Docs], "needs_repair", "The folder is gone.", "repair")],
            unfinished.GetProperty("unfinishedRepositories").EnumerateArray().Select(r => (
                r.GetProperty("id").GetInt32(), r.GetProperty("state").GetString()!, r.GetProperty("error").GetString()!, r.GetProperty("nextAction").GetString()!)));

        await seed.SetRowAsync(Web, WorkspaceFeatureRepositoryState.Ready);
        await seed.SetRowAsync(Docs, WorkspaceFeatureRepositoryState.Ready);
        AssertNothingLacks((await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId })).Payload);
        AssertNothingLacks((await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId })).Payload);

        var (_, full) = await DependenciesAsync(client, seed, [seed.Ids[Core]]);
        AssertNothingLacks(full);
        Assert.False(full.TryGetProperty("note", out _));
        Assert.False(full.GetProperty("impact")[0].TryGetProperty("member", out _));
    }

    private static void AssertNothingLacks(JsonElement payload)
    {
        foreach (var part in new[] { "absentRepositories", "absentCount", "absentMoreIds", "addAbsentWith", "unfinishedRepositories", "moreNote" })
            Assert.False(payload.TryGetProperty(part, out _), part);
    }

    [Theory]
    [InlineData(null, "absent", "RepositoryNotInFeature", "add_repositories", "gm_feature_add_repositories")]
    [InlineData(WorkspaceFeatureRepositoryState.Pending, "admitting", "FeatureRepositoryAdmitting", "add_repositories", "gm_feature_add_repositories")]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair, "needs_repair", "FeatureRepositoryNeedsRepair", "repair", "gm_feature_repair")]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, "leaving", "FeatureRepositoryLeaving", "ask_user", "remove the Feature again")]
    public async Task A_named_repository_that_is_no_member_is_answered_with_its_state_and_the_next_action(
        WorkspaceFeatureRepositoryState? row, string state, string code, string nextAction, string how)
    {
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<GrayMoon.App.Services.Ci.IWorkspaceCiProviderResolver>(new FakeCi()));
        var seed = await SeedAsync(server);
        await seed.SetRowAsync(Web, row);
        await using (var db = await server.CreateDbAsync())
            await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, GrayMoon.Abstractions.Workspaces.WorkspaceType.DotNetDependency));
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));
        var one = new[] { seed.Ids[Web] };
        var ids = new[] { seed.Ids[Core], seed.Ids[Web], 999 };

        var (_, status) = await StatusAsync(client, new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, repositoryIds = ids });
        Assert.Equal([seed.Ids[Core]], Ids(status.GetProperty("repositories")));
        Assert.Equal([999], status.GetProperty("notFound").EnumerateArray().Select(i => i.GetInt32()));
        AssertAnswer(Assert.Single(status.GetProperty("notInFeature").EnumerateArray()));

        var scope = new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId };
        List<(string Tool, object Arguments)> calls =
        [
            ("gm_workspace_status", new { scope.workspaceId, scope.contextId, view = "files", repositoryIds = one }),
            ("gm_workspace_status", new { scope.workspaceId, scope.contextId, view = "evidence", repositoryIds = one }),
            ("gm_ci", new { scope.workspaceId, scope.contextId, repositoryIds = one }),
        ];
        // A change is refused for the whole Feature while one of its repositories needs repair.
        if (row != WorkspaceFeatureRepositoryState.NeedsRepair)
        {
            calls.Add(("gm_changes_commit", new { scope.workspaceId, scope.contextId, message = "x", repositories = new[] { new { repositoryId = one[0] } } }));
            calls.Add(("gm_pull_request_create", new { scope.workspaceId, scope.contextId, title = "x", repositoryIds = one }));
            calls.Add(("gm_publish", new { scope.workspaceId, scope.contextId, mode = "push", repositoryIds = one }));
            calls.Add(("gm_publish", new { scope.workspaceId, scope.contextId, mode = "update", repositoryIds = one }));
        }

        foreach (var (tool, arguments) in calls)
        {
            var result = await RawAsync(client, tool, arguments);
            var (line, payload) = McpResultReader.Read(result);
            Assert.True(result.IsError, $"{tool}: {line}");
            Assert.Equal($"refused reason={code} nextAction={nextAction}", line);
            Assert.Contains(how, payload.GetProperty("message").GetString(), StringComparison.Ordinal);
            AssertAnswer(Assert.Single(payload.GetProperty("details").GetProperty("repositories").EnumerateArray()));
        }

        void AssertAnswer(JsonElement answer)
        {
            Assert.Equal((one[0], "alpha-repo2", state, nextAction),
                (answer.GetProperty("id").GetInt32(), answer.GetProperty("name").GetString(), answer.GetProperty("state").GetString(), answer.GetProperty("nextAction").GetString()));
            Assert.Contains(how, answer.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.False(answer.TryGetProperty("reason", out _));
        }
    }

    private static Task<(string Status, JsonElement Payload)> StatusAsync(McpClient client, object arguments) => CallAsync(client, "gm_workspace_status", arguments);

    private static Task<(string Status, JsonElement Payload)> DependenciesAsync(McpClient client, Seed seed, int[]? repositoryIds = null) =>
        repositoryIds is null
            ? CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, view = "dependencies" })
            : CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureId, view = "dependencies", repositoryIds });
}
