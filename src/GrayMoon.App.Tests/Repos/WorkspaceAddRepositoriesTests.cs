using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// The additive facade (ADR D13): it adds Source links under the structural lock and never
/// removes or changes one, unlike a membership save.
/// </summary>
public sealed class WorkspaceAddRepositoriesTests
{
    [Fact]
    public async Task Adding_links_only_the_new_repository_and_leaves_every_existing_link_as_it_was()
    {
        await using var fixture = await OperationsFixture.CreateAsync();
        var workspace = await fixture.Seed.SeedWorkspaceWithRootRepositoryAsync();
        var newId = await AddCatalogRepositoryAsync(fixture, "Docs");
        var apiId = await IdAsync(fixture, "Api");
        await using (var db = new AppDbContext(fixture.Seed.Options))
        {
            var api = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspace.WorkspaceId && l.RepositoryId == apiId);
            api.BranchName = "feature/in-progress";
            await db.SaveChangesAsync();
        }

        // Api is named again and Web is not named at all: a save would drop Web, an add must not.
        var result = await fixture.Operations.AddRepositoriesAsync(workspace.WorkspaceId, [newId, apiId]);

        Assert.True(result.Success, result.Refusal);
        Assert.Equal([newId], result.Added);
        Assert.Equal([apiId], result.AlreadyMember);
        var links = await fixture.GetLinksAsync(workspace.WorkspaceId);
        Assert.Equal(4, links.Count);
        Assert.Equal("feature/in-progress", links.Single(l => l.RepositoryId == apiId).BranchName);
        var added = links.Single(l => l.RepositoryId == newId);
        Assert.Equal((WorkspaceRepositoryRole.Source, RepoSyncStatus.NeedsSync), (added.Role, added.SyncStatus));
        Assert.Empty(fixture.Bridge.Sent);
    }

    [Fact]
    public async Task An_unknown_id_or_the_Workspace_repository_adds_nothing()
    {
        await using var fixture = await OperationsFixture.CreateAsync();
        var workspace = await fixture.Seed.SeedWorkspaceWithRootRepositoryAsync();
        var newId = await AddCatalogRepositoryAsync(fixture, "Docs");
        var rootId = await IdAsync(fixture, "ws-root");

        var unknown = await fixture.Operations.AddRepositoriesAsync(workspace.WorkspaceId, [newId, 9999]);
        var root = await fixture.Operations.AddRepositoriesAsync(workspace.WorkspaceId, [newId, rootId]);

        Assert.Contains("9999", unknown.Refusal);
        Assert.Contains("Workspace repository", root.Refusal);
        Assert.Equal(3, (await fixture.GetLinksAsync(workspace.WorkspaceId)).Count);
    }

    [Fact]
    public async Task Adding_is_refused_while_Features_exist_or_another_operation_holds_the_workspace()
    {
        await using var fixture = await OperationsFixture.CreateAsync();
        var workspace = await fixture.Seed.SeedWorkspaceWithRootRepositoryAsync();
        var newId = await AddCatalogRepositoryAsync(fixture, "Docs");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(fixture.Lock.TryStartStructural(
            workspace.WorkspaceId, "sync", "/workspaces/1", "Syncing...", (_, _) => release.Task, out var running));

        var busy = await fixture.Operations.AddRepositoriesAsync(workspace.WorkspaceId, [newId]);
        release.SetResult();
        await running.WhenCompleted;
        await fixture.AddFeatureAsync(workspace.WorkspaceId);
        var withFeature = await fixture.Operations.AddRepositoriesAsync(workspace.WorkspaceId, [newId]);

        Assert.Contains(WorkspaceRepositoryOperations.StructuralBusyMessage, busy.Refusal);
        // A Feature can have only some of the repositories.
        Assert.DoesNotContain("every repository", withFeature.Refusal);
        Assert.Equal(GrayMoon.App.Repositories.WorkspaceRepository.MembershipBlockedWhileFeaturesExist, withFeature.Refusal);
        Assert.Equal(3, (await fixture.GetLinksAsync(workspace.WorkspaceId)).Count);
    }

    [Fact]
    public async Task Inside_an_admitted_structural_operation_the_add_joins_it_and_returns()
    {
        await using var fixture = await OperationsFixture.CreateAsync();
        var workspace = await fixture.Seed.SeedWorkspaceWithRootRepositoryAsync();
        var newId = await AddCatalogRepositoryAsync(fixture, "Docs");
        var coordinator = TestCoordinator.Over(fixture.Lock);
        var result = new TaskCompletionSource<Application.Workspaces.AddRepositoriesResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        // As an admitted structural operation runs it: the facade's own structural start must join, not be refused and not wait on itself.
        var admitted = coordinator.TryAdmit(
            new Application.Operations.OperationRequest(
                new Application.Operations.OperationDescriptor("repository.add", Application.Operations.OperationRisk.Local, Structural: true, "Adding repositories..."),
                Application.Operations.OperationScope.Structural(workspace.WorkspaceId),
                Application.Operations.OperationActor.Human),
            async (_, ct) =>
            {
                result.SetResult(await fixture.Operations.AddRepositoriesAsync(workspace.WorkspaceId, [newId], ct));
                return new Application.Operations.OperationOutcomeReport(Application.OperationOutcomeStatus.Succeeded, "Added.");
            });

        Assert.True(admitted.Admitted);
        var added = await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(added.Success, added.Refusal);
        Assert.Equal([newId], added.Added);
    }

    private static async Task<int> AddCatalogRepositoryAsync(OperationsFixture fixture, string name)
    {
        await using var db = new AppDbContext(fixture.Seed.Options);
        var connector = await db.Connectors.OrderBy(c => c.ConnectorId).FirstAsync();
        var repository = await fixture.Seed.AddRepositoryAsync(connector, name, $"https://github.com/acme/{name}.git");
        return repository.RepositoryId;
    }

    private static async Task<int> IdAsync(OperationsFixture fixture, string name)
    {
        await using var db = new AppDbContext(fixture.Seed.Options);
        return await db.Repositories.Where(r => r.RepositoryName == name).Select(r => r.RepositoryId).SingleAsync();
    }
}
