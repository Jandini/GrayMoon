using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Manifest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Policy.Characterization.PolicyHarness;

namespace GrayMoon.App.Tests.Policy;

/// <summary>
/// Read only on this computer (graymoon.local.json) next to read only for the team (graymoon.json): which file each
/// action writes, which state wins, and that every repository that becomes read only here is checked first, whichever
/// file makes it so. The producer is a Source on <c>main</c>; the consumer is the Workspace repository.
/// </summary>
public sealed class WorkspaceLocalReferenceTests
{
    private const string Head = "1111111111111111111111111111111111111111";

    private static InspectWorktreeWorkerResponse Clean() => new()
    {
        Exists = true,
        Branch = "main",
        HeadSha = Head,
        IsDirty = false,
        HasUpstream = true,
        AheadOfUpstream = 0,
    };

    private static InspectWorktreeWorkerResponse Unpushed()
    {
        var response = Clean();
        response.AheadOfUpstream = 2;
        return response;
    }

    private sealed record Setup(
        SyncStateTestContext Ctx,
        WorkspaceReferenceOperationsTests.FakeManifest Manifest,
        LocalSettingsDisk Disk,
        Graph Graph,
        string ProducerUrl) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Ctx.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync(Func<InspectWorktreeWorkerResponse>? inspect = null)
    {
        var manifest = new WorkspaceReferenceOperationsTests.FakeManifest();
        var ctx = await Characterization.PolicyHarness.CreateAsync(services =>
        {
            services.AddScoped<IWorkspaceManifestService>(_ => manifest);
            services.AddScoped<WorkspaceLocalSettings>();
        });
        var graph = await SeedGraphAsync(ctx);
        await MutateLinkAsync(ctx, graph.ConsumerId, link => link.Role = WorkspaceRepositoryRole.Workspace);
        await MutateLinkAsync(ctx, graph.ProducerId, link =>
        {
            link.BranchName = "main";
            link.DefaultBranchName = "main";
        });
        var disk = new LocalSettingsDisk();
        disk.ServeOn(ctx.WorkerBridge);
        ctx.WorkerBridge.Respond("InspectWorktree", _ => new WorkerCommandResponse(true, (inspect ?? Clean)(), null));

        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var url = await db.Repositories.Where(r => r.RepositoryId == graph.ProducerId).Select(r => r.CloneUrl).SingleAsync();
        return new Setup(ctx, manifest, disk, graph, url);
    }

    private static async Task<T> RunAsync<T>(SyncStateTestContext ctx, Func<IServiceProvider, Task<T>> run)
    {
        await using var scope = ctx.CreateScope();
        return await run(scope.ServiceProvider);
    }

    private static Task<WorkspaceReferenceChangeResult> ReferenceAsync(Setup s, Func<IWorkspaceReferenceOperations, Task<WorkspaceReferenceChangeResult>> run) =>
        RunAsync(s.Ctx, provider => run(provider.GetRequiredService<IWorkspaceReferenceOperations>()));

    private static Task<WorkspaceLocalReconcileResult> ReconcileAsync(Setup s) =>
        RunAsync(s.Ctx, provider => provider.GetRequiredService<WorkspaceLocalSettings>().ReconcileAsync(s.Ctx.WorkspaceId));

    private static async Task<Workspace> ReadWorkspaceAsync(SyncStateTestContext ctx)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.Workspaces.AsNoTracking().SingleAsync(w => w.WorkspaceId == ctx.WorkspaceId);
    }

    /// <summary>The producer is read only for the team; this computer has made it writable.</summary>
    private static async Task LocallyUnlockedAsync(Setup s)
    {
        s.Disk.Content = WorkspaceLocalManifestFile.Serialize(WorkspaceLocalManifest.Empty.WithRepository(s.ProducerUrl, false, null));
        await MutateLinkAsync(s.Ctx, s.Graph.ProducerId, link =>
        {
            WorkspaceReferenceProjection.SetShared(link, true);
            WorkspaceReferenceProjection.SetLocal(link, false);
        });
    }

    [Fact]
    public async Task Locking_one_repository_writes_only_this_computers_file_with_the_head_and_never_the_shared_definition()
    {
        await using var s = await CreateAsync();

        var result = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, true));

        Assert.True(result.Success, result.Error);
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.True(link.IsReference);
        Assert.False(link.SharedIsReference);
        Assert.True(link.LocalIsReference);
        var entry = Assert.IsType<WorkspaceLocalRepository>(s.Disk.Manifest!.Repository(s.ProducerUrl));
        Assert.Equal(new WorkspaceLocalReferenceRevision("main", Head), entry.ReferenceRevision);
        Assert.Equal(0, s.Manifest.DefinitionWrites);
        Assert.Empty(s.Manifest.Revisions);
    }

    [Fact]
    public async Task Locking_on_this_computer_with_unpushed_commits_is_refused_and_no_file_is_written()
    {
        await using var s = await CreateAsync(Unpushed);

        var result = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, true));

        Assert.False(result.Success);
        Assert.NotEmpty(result.Blocks);
        Assert.Null(s.Disk.Content);
        Assert.False((await ReadLinkAsync(s.Ctx, s.Graph.ProducerId)).IsReference);
    }

    [Fact]
    public async Task Unlocking_a_repository_the_team_locked_keeps_the_shared_state_and_its_recorded_revision()
    {
        await using var s = await CreateAsync();
        await MutateLinkAsync(s.Ctx, s.Graph.ProducerId, link => WorkspaceReferenceProjection.SetShared(link, true));

        var result = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, false));

        Assert.True(result.Success, result.Error);
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.False(link.IsReference);
        Assert.True(link.SharedIsReference);
        Assert.False(s.Disk.Manifest!.Repository(s.ProducerUrl)!.Reference);
        // graymoon.json, with the team's branch and commit, is not written.
        Assert.Equal(0, s.Manifest.DefinitionWrites);
        Assert.Empty(s.Manifest.Revisions);
    }

    [Fact]
    public async Task Choosing_the_teams_value_removes_the_override_instead_of_repeating_it()
    {
        await using var s = await CreateAsync();
        await LocallyUnlockedAsync(s);

        var result = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, true));

        Assert.True(result.Success, result.Error);
        Assert.Null(s.Disk.Manifest!.Repository(s.ProducerUrl));
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.True(link.IsReference);
        Assert.Null(link.LocalIsReference);
    }

    [Fact]
    public async Task A_team_lock_writes_the_shared_state_and_a_local_unlock_still_wins()
    {
        await using var s = await CreateAsync();
        await LocallyUnlockedAsync(s);
        await MutateLinkAsync(s.Ctx, s.Graph.ProducerId, link => WorkspaceReferenceProjection.SetShared(link, false));
        var before = s.Disk.Content;

        var result = await ReferenceAsync(s, operations =>
            operations.SetAllAsync(s.Ctx.WorkspaceId, reference: true, alsoSetDefault: false, WorkspaceReferenceScope.Shared));

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.OverriddenRepositoryCount);
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.True(link.SharedIsReference);
        Assert.False(link.IsReference);
        Assert.Equal(1, s.Manifest.DefinitionWrites);
        Assert.Equal(before, s.Disk.Content);
        // Nothing became read only here, so nothing was checked.
        Assert.DoesNotContain(s.Ctx.WorkerBridge.Calls, call => call.Command == "InspectWorktree");
    }

    [Fact]
    public async Task Using_the_teams_settings_again_checks_the_repository_before_it_becomes_read_only()
    {
        await using var s = await CreateAsync(Unpushed);
        await LocallyUnlockedAsync(s);
        var before = s.Disk.Content;

        var refused = await ReferenceAsync(s, operations => operations.ResetLocalAsync(s.Ctx.WorkspaceId, null));

        Assert.False(refused.Success);
        Assert.Equal(before, s.Disk.Content);
        Assert.False((await ReadLinkAsync(s.Ctx, s.Graph.ProducerId)).IsReference);

        s.Ctx.WorkerBridge.Respond("InspectWorktree", _ => new WorkerCommandResponse(true, Clean(), null));
        var reset = await ReferenceAsync(s, operations => operations.ResetLocalAsync(s.Ctx.WorkspaceId, null));

        Assert.True(reset.Success, reset.Error);
        Assert.True(s.Disk.Manifest!.IsEmpty);
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.True(link.IsReference);
        Assert.Null(link.LocalIsReference);
    }

    [Fact]
    public async Task This_computers_default_for_new_repositories_is_stored_locally_and_the_teams_stays()
    {
        await using var s = await CreateAsync();

        var result = await ReferenceAsync(s, operations => operations.SetDefaultAsync(s.Ctx.WorkspaceId, true, WorkspaceReferenceScope.Local));

        Assert.True(result.Success, result.Error);
        var workspace = await ReadWorkspaceAsync(s.Ctx);
        Assert.True(workspace.ReferenceDefault);
        Assert.False(workspace.SharedReferenceDefault);
        Assert.True(workspace.LocalReferenceDefault);
        Assert.True(s.Disk.Manifest!.ReferenceDefault);
        Assert.Equal(0, s.Manifest.DefinitionWrites);
    }

    [Fact]
    public async Task A_hand_edit_that_locks_a_repository_with_unpushed_commits_stays_writable_and_is_reported_pending()
    {
        await using var s = await CreateAsync(Unpushed);
        s.Disk.Content = WorkspaceLocalManifestFile.Serialize(WorkspaceLocalManifest.Empty.WithRepository(s.ProducerUrl, true, null));

        var result = await ReconcileAsync(s);

        Assert.Contains("pending", result.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.False((await ReadLinkAsync(s.Ctx, s.Graph.ProducerId)).IsReference);
        Assert.Equal(result.Problem, (await ReadWorkspaceAsync(s.Ctx)).LocalSettingsProblem);
        // The file is the user's: it is not rewritten.
        Assert.True(s.Disk.Manifest!.Repository(s.ProducerUrl)!.Reference);

        s.Ctx.WorkerBridge.Respond("InspectWorktree", _ => new WorkerCommandResponse(true, Clean(), null));
        var again = await ReconcileAsync(s);

        Assert.Null(again.Problem);
        Assert.True((await ReadLinkAsync(s.Ctx, s.Graph.ProducerId)).IsReference);
        Assert.Null((await ReadWorkspaceAsync(s.Ctx)).LocalSettingsProblem);
    }

    [Fact]
    public async Task A_file_that_cannot_be_parsed_keeps_the_last_state_and_refuses_changes_without_rewriting_it()
    {
        await using var s = await CreateAsync();
        await LocallyUnlockedAsync(s);
        const string broken = "{ \"version\": 1, \"repositories\": [";
        s.Disk.Content = broken;

        var reconcile = await ReconcileAsync(s);
        var change = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, true));

        Assert.NotNull(reconcile.Problem);
        Assert.Equal(reconcile.Problem, (await ReadWorkspaceAsync(s.Ctx)).LocalSettingsProblem);
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.False(link.IsReference);
        Assert.False(link.LocalIsReference);
        Assert.False(change.Success);
        Assert.StartsWith("Nothing was changed.", change.Error, StringComparison.Ordinal);
        Assert.Equal(broken, s.Disk.Content);
        Assert.Equal(0, s.Disk.Writes);
    }

    [Fact]
    public async Task A_file_Git_tracks_is_never_written()
    {
        await using var s = await CreateAsync();
        s.Disk.Tracked = true;

        var result = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, true));

        Assert.False(result.Success);
        Assert.Contains("git rm --cached", result.Error, StringComparison.Ordinal);
        Assert.Null(s.Disk.Content);
        Assert.False((await ReadLinkAsync(s.Ctx, s.Graph.ProducerId)).IsReference);
    }

    [Fact]
    public async Task A_file_that_is_not_ignored_yet_is_ignored_locally_before_the_first_write()
    {
        await using var s = await CreateAsync();
        s.Disk.Ignored = false;

        var result = await RunAsync(s.Ctx, provider => provider.GetRequiredService<WorkspaceLocalSettings>()
            .UpdateAsync(s.Ctx.WorkspaceId, manifest => manifest with { Mcp = true }));

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, s.Disk.ExcludesAdded);
        Assert.True(s.Disk.Manifest!.Mcp);
    }

    [Fact]
    public async Task A_change_made_by_someone_else_while_writing_is_kept_and_this_one_is_applied_on_top()
    {
        await using var s = await CreateAsync();
        s.Disk.Content = WorkspaceLocalManifestFile.Serialize(WorkspaceLocalManifest.Empty with { CodeGraph = true });
        var raced = false;
        s.Disk.BeforeWrite = disk =>
        {
            if (raced)
                return;
            raced = true;
            disk.Content = WorkspaceLocalManifestFile.Serialize(disk.Manifest! with { Ai = [new("claude", "opus")] });
        };

        var result = await RunAsync(s.Ctx, provider => provider.GetRequiredService<WorkspaceLocalSettings>()
            .UpdateAsync(s.Ctx.WorkspaceId, manifest => manifest with { Mcp = false }));

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, s.Disk.Conflicts);
        var written = s.Disk.Manifest!;
        Assert.True(written.CodeGraph);
        Assert.False(written.Mcp);
        Assert.Equal("opus", Assert.Single(written.Ai!).Model);
    }

    [Fact]
    public async Task Without_a_Workspace_repository_the_database_keeps_the_state_and_no_file_is_touched()
    {
        await using var s = await CreateAsync();
        await MutateLinkAsync(s.Ctx, s.Graph.ConsumerId, link => link.Role = WorkspaceRepositoryRole.Source);

        var result = await ReferenceAsync(s, operations => operations.SetRepositoryAsync(s.Ctx.WorkspaceId, s.Graph.ProducerId, true));

        Assert.True(result.Success, result.Error);
        var link = await ReadLinkAsync(s.Ctx, s.Graph.ProducerId);
        Assert.True(link.IsReference);
        Assert.True(link.SharedIsReference);
        Assert.Null(link.LocalIsReference);
        Assert.DoesNotContain(s.Ctx.WorkerBridge.Calls, call => call.Command == WorkerHubMethods.PrepareLocalSettingsFile);
    }
}
