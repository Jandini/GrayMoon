using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Sync;

/// <summary>
/// Tests for the per-group replace semantics of <see cref="WorkspaceRepositoryStateWriter"/>: a group is
/// rewritten only when its probe marker says the worker actually looked, and a probed null really does clear
/// the column. The seeded row starts on <c>feature/x</c> with every badge column populated, so any accidental
/// write shows up as a changed value.
/// </summary>
public sealed class WorkspaceRepositoryStateWriterTests
{
    private static async Task<bool> ApplyAsync(
        SyncStateTestContext ctx,
        RepositoryStateSnapshot snapshot,
        RepositoryStateWriteOptions? options = null)
    {
        await using var scope = ctx.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
        return await writer.ApplyAsync(ctx.WorkspaceId, ctx.RepositoryId, snapshot, options);
    }

    [Fact]
    public async Task Snapshot_with_no_probe_markers_leaves_every_column_intact()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var before = await ctx.ReadLinkAsync();

        // What a worker that predates the snapshot contract effectively sends: a payload the App can
        // deserialize but that claims nothing. It must not be able to blank a single badge.
        var applied = await ApplyAsync(ctx, new RepositoryStateSnapshot());

        Assert.True(applied);
        var after = await ctx.ReadLinkAsync();
        Assert.Equal(before.GitVersion, after.GitVersion);
        Assert.Equal(before.BranchName, after.BranchName);
        Assert.Equal(before.CheckedOutTag, after.CheckedOutTag);
        Assert.Equal(before.DefaultBranchName, after.DefaultBranchName);
        Assert.Equal(before.OutgoingCommits, after.OutgoingCommits);
        Assert.Equal(before.IncomingCommits, after.IncomingCommits);
        Assert.Equal(before.DefaultBranchAheadCommits, after.DefaultBranchAheadCommits);
        Assert.Equal(before.DefaultBranchBehindCommits, after.DefaultBranchBehindCommits);
        Assert.Equal(before.BranchHasUpstream, after.BranchHasUpstream);
        Assert.Equal(before.Projects, after.Projects);
        Assert.Equal(before.RepositoryType, after.RepositoryType);
        Assert.Equal(before.SyncStatus, after.SyncStatus);
    }

    [Fact]
    public async Task Snapshot_with_no_probe_markers_does_not_touch_branch_rows_or_projects()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await using (var scope = ctx.CreateScope())
        {
            var branchWriter = scope.ServiceProvider.GetRequiredService<RepositoryBranchWriter>();
            await branchWriter.PersistAsync(ctx.WorkspaceRepositoryId, ["feature/x", "main"], ["origin/main"], "main", ["v1.0.0"]);
        }

        await ApplyAsync(ctx, new RepositoryStateSnapshot());

        var branches = await ctx.ReadBranchesAsync();
        Assert.Equal(4, branches.Count);
    }

    [Fact]
    public async Task Probed_commit_counts_replace_the_persisted_values_including_with_nulls()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        // A branch with no upstream genuinely has no outgoing or incoming count. The old conditional merge
        // kept the previous branch's numbers here, which is what left stale divergence badges on screen.
        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            OutgoingCommits = null,
            IncomingCommits = null,
            DefaultBranchAhead = 0,
            DefaultBranchBehind = 0,
            HasUpstream = false,
            CommitCountsProbed = true,
            UpstreamProbed = true,
        });

        var after = await ctx.ReadLinkAsync();
        Assert.Null(after.OutgoingCommits);
        Assert.Null(after.IncomingCommits);
        Assert.Equal(0, after.DefaultBranchAheadCommits);
        Assert.Equal(0, after.DefaultBranchBehindCommits);
        Assert.False(after.BranchHasUpstream);
    }

    [Fact]
    public async Task Probed_null_ahead_behind_keeps_the_previous_divergence()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        // Outgoing/incoming can arrive before the vs-default comparison finishes. Those two nulls are
        // "not ready", not "no divergence" - writing them would flash "-" on the ahead/behind badge.
        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            OutgoingCommits = 0,
            IncomingCommits = 0,
            DefaultBranchAhead = null,
            DefaultBranchBehind = null,
            CommitCountsProbed = true,
        });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal(0, after.OutgoingCommits);
        Assert.Equal(0, after.IncomingCommits);
        Assert.Equal(4, after.DefaultBranchAheadCommits);
        Assert.Equal(5, after.DefaultBranchBehindCommits);
    }

    [Fact]
    public async Task Unprobed_commit_counts_survive_a_branch_change()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        // A plain checkout reports the new branch but no counts. Blanking the badges to "-" for the seconds
        // until the hook catches up looks like a fault, so the previous values stay on screen until a flow
        // that actually probed them replaces them.
        await ApplyAsync(ctx, new RepositoryStateSnapshot { BranchName = "main", IdentityProbed = true });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal("main", after.BranchName);
        Assert.Equal(3, after.OutgoingCommits);
        Assert.Equal(2, after.IncomingCommits);
        Assert.Equal(4, after.DefaultBranchAheadCommits);
        Assert.Equal(5, after.DefaultBranchBehindCommits);
        Assert.True(after.BranchHasUpstream);
    }

    [Fact]
    public async Task Unprobed_commit_counts_survive_when_the_branch_is_unchanged()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            BranchName = "feature/x",
            GitVersion = "1.1.0",
            IdentityProbed = true,
            GitVersionProbed = true,
        });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal("1.1.0", after.GitVersion);
        Assert.Equal(3, after.OutgoingCommits);
        Assert.Equal(2, after.IncomingCommits);
        Assert.True(after.BranchHasUpstream);
    }

    [Fact]
    public async Task Tag_checkout_clears_the_branch_scoped_columns()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            CheckedOutTag = "v2.0.0",
            OutgoingCommits = 9,
            IncomingCommits = 9,
            HasUpstream = true,
            IdentityProbed = true,
            CommitCountsProbed = true,
            UpstreamProbed = true,
        });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal("v2.0.0", after.CheckedOutTag);
        Assert.Null(after.BranchName);
        // Counts reported alongside a tag are ignored: a detached HEAD has no branch to count against.
        Assert.Null(after.OutgoingCommits);
        Assert.Null(after.IncomingCommits);
        Assert.Null(after.BranchHasUpstream);
    }

    [Fact]
    public async Task Probed_empty_project_list_prunes_the_previous_branch_projects()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.UseDotNetDependencyProfileAsync();

        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            Projects =
            [
                new RepositorySyncProjectNotification { Name = "Api", ProjectType = (int)ProjectType.Service, ProjectPath = "src/Api/Api.csproj" }
            ],
            ProjectsProbed = true,
        });
        Assert.Single(await ctx.ReadProjectsAsync());
        Assert.Equal(ProjectType.Service, (await ctx.ReadLinkAsync()).RepositoryType);

        // The branch now checked out genuinely has no projects. An empty probed list is a real answer, so
        // the previous branch's projects and their dependency edges go away.
        await ApplyAsync(ctx, new RepositoryStateSnapshot { Projects = [], ProjectsProbed = true });

        Assert.Empty(await ctx.ReadProjectsAsync());
        var after = await ctx.ReadLinkAsync();
        Assert.Equal(0, after.Projects);
        Assert.Null(after.RepositoryType);
    }

    [Fact]
    public async Task Basic_workspace_persists_no_projects_even_when_the_snapshot_carries_them()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            Projects =
            [
                new RepositorySyncProjectNotification { Name = "Api", ProjectType = (int)ProjectType.Service, ProjectPath = "src/Api/Api.csproj" }
            ],
            ProjectsProbed = true,
        });

        Assert.Empty(await ctx.ReadProjectsAsync());
        Assert.NotEqual(ProjectType.Service, (await ctx.ReadLinkAsync()).RepositoryType);
    }

    [Fact]
    public async Task A_skipped_enrichment_group_leaves_the_persisted_version_and_projects_alone()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.UseDotNetDependencyProfileAsync();

        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            Projects =
            [
                new RepositorySyncProjectNotification { Name = "Api", ProjectType = (int)ProjectType.Service, ProjectPath = "src/Api/Api.csproj" }
            ],
            ProjectsProbed = true,
        });
        Assert.Single(await ctx.ReadProjectsAsync());

        // What a hook sync for a workspace that neither versions nor discovers projects reports: identity,
        // and both enrichment groups explicitly not probed. A skipped group is not an empty answer, so it
        // must not clear the version or prune a single project row.
        await ApplyAsync(ctx, new RepositoryStateSnapshot
        {
            BranchName = "main",
            GitVersion = null,
            Projects = null,
            IdentityProbed = true,
            GitVersionProbed = false,
            ProjectsProbed = false,
        });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal("main", after.BranchName);
        Assert.Equal("1.0.0", after.GitVersion);
        Assert.Equal(ProjectType.Service, after.RepositoryType);
        Assert.Single(await ctx.ReadProjectsAsync());
    }

    private static readonly RepositoryStateWriteOptions Derive = new() { SyncStatus = SyncStatusWrite.Derive };

    [Fact]
    public async Task Derived_sync_status_is_error_without_a_branch_or_tag()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = null, GitVersion = "1.0.0", GitVersionProbed = true, IdentityProbed = true },
            Derive);

        Assert.Equal(RepoSyncStatus.Error, (await ctx.ReadLinkAsync()).SyncStatus);
    }

    /// <summary>
    /// A repository whose GitVersion failed (an empty repository, a broken config) must not turn the
    /// Workspace red: the version is unresolved, the sync itself succeeded.
    /// </summary>
    [Fact]
    public async Task Failed_gitversion_does_not_make_the_repository_out_of_sync()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", GitVersion = null, GitVersionProbed = true, IdentityProbed = true },
            Derive);

        var link = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.InSync, link.SyncStatus);
        Assert.Null(link.GitVersion);
        Assert.Equal("main", link.BranchName);
        Assert.True(link.IsVersionUnresolved);
    }

    /// <summary>
    /// The first sync of a repository stores its state row. "In sync" on a row that is being inserted was replaced
    /// by the column default ("sync"), so the row said "sync" while the link said "in sync"; the next write that
    /// leaves the status alone (a branch made by Create Feature, a fetch) then copied "sync" onto the link, and the
    /// whole Workspace turned red until the next Sync (logs of 2026-11-27).
    /// </summary>
    [Fact]
    public async Task The_first_sync_stores_in_sync_and_a_later_write_that_leaves_the_status_keeps_it()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var specialContextId = (await ctx.GetSpecialContextIdAsync()).Value;
        // A repository that was never synced has no state row yet.
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceRepositoryContextStates
                .Where(s => s.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId)
                .ExecuteDeleteAsync();
        }

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", GitVersion = "1.0.0", GitVersionProbed = true, IdentityProbed = true, RemoteBranches = [] },
            Derive);

        Assert.Equal(RepoSyncStatus.InSync, (await ctx.ReadLinkAsync()).SyncStatus);
        Assert.Equal(RepoSyncStatus.InSync, await ReadStateSyncStatusAsync(ctx, specialContextId));

        // What a reference-transaction hook sends: nothing about the checkout, status left alone.
        await ApplyAsync(ctx, new RepositoryStateSnapshot(), new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.Leave });

        Assert.Equal(RepoSyncStatus.InSync, (await ctx.ReadLinkAsync()).SyncStatus);
        Assert.Equal(RepoSyncStatus.InSync, await ReadStateSyncStatusAsync(ctx, specialContextId));
    }

    /// <summary>
    /// Databases written before the fix hold state rows that say "sync" next to a link that says "in sync". A write
    /// that leaves the status alone must not copy that onto the link.
    /// </summary>
    [Fact]
    public async Task A_write_that_leaves_the_status_does_not_copy_the_rows_status_onto_the_link()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var specialContextId = (await ctx.GetSpecialContextIdAsync()).Value;
        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", GitVersion = "1.0.0", GitVersionProbed = true, IdentityProbed = true, RemoteBranches = [] },
            Derive);
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceRepositoryContextStates
                .Where(s => s.WorkspaceFeatureContextId == specialContextId && s.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.SyncStatus, RepoSyncStatus.NeedsSync));
        }

        await ApplyAsync(ctx, new RepositoryStateSnapshot(), new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.Leave });

        Assert.Equal(RepoSyncStatus.InSync, (await ctx.ReadLinkAsync()).SyncStatus);
    }

    private static async Task<RepoSyncStatus> ReadStateSyncStatusAsync(SyncStateTestContext ctx, int contextId)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId && s.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId)
            .Select(s => s.SyncStatus)
            .SingleAsync();
    }

    [Fact]
    public async Task Repository_on_an_empty_remote_is_in_sync_after_a_completed_sync()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.MutateLinkAsync(l => { l.DefaultBranchName = null; l.SyncStatus = RepoSyncStatus.NeedsSync; });

        // An empty hosted repository: it has a local commit but the remote has no refs, so no default branch.
        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot
            {
                BranchName = "main",
                GitVersion = "0.1.0+0.Branch.main.Sha.abc",
                GitVersionProbed = true,
                IdentityProbed = true,
                RemoteBranches = [],
            },
            Derive);

        var link = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.InSync, link.SyncStatus);
        Assert.False(link.IsVersionUnresolved);
    }

    [Fact]
    public async Task Repository_without_a_known_default_branch_still_needs_sync_when_the_remote_has_branches()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.MutateLinkAsync(l => l.DefaultBranchName = null);

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot
            {
                BranchName = "main",
                GitVersion = "1.0.0",
                GitVersionProbed = true,
                IdentityProbed = true,
                RemoteBranches = ["develop"],
            },
            Derive);

        Assert.Equal(RepoSyncStatus.NeedsSync, (await ctx.ReadLinkAsync()).SyncStatus);
    }

    /// <summary>
    /// A commit made in a terminal arrives through a hook, which reports nothing about the remote's branches. On a
    /// repository whose remote is empty it must not flip the Sync button back to red after a completed full sync.
    /// </summary>
    [Fact]
    public async Task A_hook_notification_keeps_an_empty_remote_repository_in_sync()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.MutateLinkAsync(l => l.DefaultBranchName = null);

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", GitVersion = "0.1.0", GitVersionProbed = true, IdentityProbed = true, RemoteBranches = [] },
            Derive);
        Assert.Equal(RepoSyncStatus.InSync, (await ctx.ReadLinkAsync()).SyncStatus);

        // The post-commit hook: new version, same branch, no word about the remote.
        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", GitVersion = "0.1.0+2", GitVersionProbed = true, IdentityProbed = true },
            Derive);

        var link = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.InSync, link.SyncStatus);
        Assert.Equal("0.1.0+2", link.GitVersion);
    }

    [Fact]
    public async Task Repository_without_a_known_default_branch_still_needs_sync_when_remote_branches_are_unknown()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.MutateLinkAsync(l => l.DefaultBranchName = null);
        // Not in sync yet: a status an earlier full sync established would be kept.
        await ctx.SetStoredSyncStatusAsync(RepoSyncStatus.NeedsSync);

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", GitVersion = "1.0.0", GitVersionProbed = true, IdentityProbed = true },
            Derive);

        Assert.Equal(RepoSyncStatus.NeedsSync, (await ctx.ReadLinkAsync()).SyncStatus);
    }

    [Fact]
    public async Task Sync_status_is_left_alone_by_default()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.MutateLinkAsync(l => l.SyncStatus = RepoSyncStatus.NeedsSync);

        await ApplyAsync(ctx, new RepositoryStateSnapshot { GitVersion = null, GitVersionProbed = true });

        Assert.Equal(RepoSyncStatus.NeedsSync, (await ctx.ReadLinkAsync()).SyncStatus);
    }

    [Fact]
    public async Task Moving_onto_the_default_branch_clears_the_persisted_pull_request()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await using (var scope = ctx.CreateScope())
        {
            var prRepository = scope.ServiceProvider.GetRequiredService<GrayMoon.App.Repositories.WorkspacePullRequestRepository>();
            await prRepository.UpsertAsync(ctx.WorkspaceRepositoryId, new PullRequestInfo
            {
                Number = 7,
                State = "open",
                HtmlUrl = "https://github.com/acme/graymoon-api/pull/7",
            });
        }
        Assert.NotNull(await ctx.ReadPullRequestAsync());

        // GitHub cannot have a pull request from the default branch to itself, so the row is cleared
        // directly rather than through a call that could fail and leave the merged badge on screen.
        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { BranchName = "main", IdentityProbed = true },
            new RepositoryStateWriteOptions { ReconcilePullRequest = true });

        var pr = await ctx.ReadPullRequestAsync();
        Assert.True(pr == null || pr.PullRequestNumber == null);
    }

    [Fact]
    public async Task Unlinked_repository_is_reported_rather_than_throwing()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await using var scope = ctx.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
        var applied = await writer.ApplyAsync(ctx.WorkspaceId, repositoryId: 99999, new RepositoryStateSnapshot());

        Assert.False(applied);
    }

    [Fact]
    public async Task Fatal_sync_failure_keeps_the_branch_and_is_not_in_sync()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot
            {
                ErrorMessage = "Git fetch failed.",
                FatalSyncFailure = true,
            },
            new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.Derive });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.Error, after.SyncStatus);
        Assert.Equal("feature/x", after.BranchName);
        Assert.Equal("1.0.0", after.GitVersion);
    }

    [Fact]
    public async Task Fatal_uncloned_sync_is_not_cloned_and_keeps_the_previous_identity()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot
            {
                ErrorMessage = "GitHub SSO authorization required.",
                FatalSyncFailure = true,
                NotCloned = true,
            },
            new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.Derive });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.NotCloned, after.SyncStatus);
        Assert.Equal("feature/x", after.BranchName);
        Assert.Equal("1.0.0", after.GitVersion);
    }

    [Fact]
    public async Task Hook_error_still_counts_as_in_sync()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot { ErrorMessage = "GitVersion could not determine a version." },
            new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.Derive, ErrorMessageForcesInSync = true });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.InSync, after.SyncStatus);
        Assert.Equal("feature/x", after.BranchName);
    }

    [Fact]
    public async Task Hook_flag_still_forces_in_sync_when_a_fatal_marker_is_also_set()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();

        await ApplyAsync(
            ctx,
            new RepositoryStateSnapshot
            {
                ErrorMessage = "nonblocking warning",
                FatalSyncFailure = true,
            },
            new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.Derive, ErrorMessageForcesInSync = true });

        var after = await ctx.ReadLinkAsync();
        Assert.Equal(RepoSyncStatus.InSync, after.SyncStatus);
    }
}
