using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// <see cref="BranchActivityBridge"/> over the real services and the real database. The clock stands still: events are
/// collected for as long as a test wants.
/// </summary>
[Trait("Category", "Slow")]
public sealed class BranchActivityBridgeTests
{
    /// <summary>Only ends a wait that would never end. A busy computer can hold up a test for half a minute.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task The_first_update_says_everything_and_a_scan_that_found_nothing_new_says_nothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();

        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var first = await page.NextAsync();
        await fixture.ScanAsync(changed: 0);
        var clean = await page.NextAsync();
        await fixture.ScanAsync(changed: 0);
        await fixture.SettleAsync();

        Assert.True(first is { IsFirst: true, HistoryChanged: true, Status: { UncommittedFiles: null, Monitoring: BranchActivityMonitoring.Active } });
        Assert.Equal((fixture.Rig.Ctx.RepositoryId, "Missing", null, null), Facts(Assert.Single(first.Changed)));
        Assert.True(clean is { IsFirst: false, HistoryChanged: false, Status.UncommittedFiles: 0 });
        Assert.Equal(0, Assert.Single(clean.Changed).PendingCount);
        page.AssertNothingMore();
    }

    [Fact]
    public async Task Another_list_of_the_same_length_is_news_and_the_same_list_again_is_not()
    {
        await using var fixture = await Fixture.CreateAsync();
        var rig = fixture.Rig;
        await rig.StoreAsync(rig.Workspace, 10, Rig.Sha("one"), "a.cs");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, rig.Workspace);
        var first = Assert.Single((await page.NextAsync()).Changed);
        async Task<BranchActivityUpdate?> StoreAsync(long version, string head, string path, int? insertions = null, GitFileStamp? stamp = null)
        {
            await rig.StoreAsync(
                rig.Workspace, version, Rig.Sha(head), [new GitChangeEntry { Path = path, WorktreeChange = GitChangeKind.Modified, Stamp = stamp }], insertions: insertions);
            await fixture.SettleAsync();
            return page.TakeAll() is [var update] ? update : null;
        }

        var reads = fixture.Database.Reads;
        // Agents build all the time: each scan is one read and nothing else, also when only the lines were counted.
        Assert.Null(await StoreAsync(20, "one", "a.cs"));
        Assert.Null(await StoreAsync(30, "one", "a.cs", insertions: 7));
        Assert.Equal(2, fixture.Database.Reads - reads);
        var other = await StoreAsync(40, "one", "b.cs");
        var back = await StoreAsync(50, "one", "a.cs");
        var committed = await StoreAsync(60, "two", "a.cs");
        var stamped = await StoreAsync(70, "two", "a.cs", stamp: new GitFileStamp(100, 5));
        Assert.Null(await StoreAsync(80, "two", "a.cs", stamp: new GitFileStamp(100, 5)));
        var savedAgain = await StoreAsync(90, "two", "a.cs", stamp: new GitFileStamp(200, 5));

        Assert.Equal((BranchActivityPendingState.Known, 1, "10"), (first.PendingState, first.PendingCount, first.PendingVersion));
        foreach (var (update, version) in new[] { (other, "40"), (back, "50"), (committed, "60"), (stamped, "70"), (savedAgain, "90") })
        {
            Assert.True(update is { IsFirst: false, HistoryChanged: false });
            var status = Assert.Single(update.Changed);
            Assert.Equal((1, version), (status.PendingCount, status.PendingVersion));
        }
    }

    [Fact]
    public async Task The_status_and_the_list_have_the_same_version()
    {
        await using var server = await ActivityServer.StartAsync();
        var rig = server.Rig;
        using var bridge = ActivatorUtilities.CreateInstance<BranchActivityBridge>(rig.Ctx.Resolve<IServiceProvider>());
        var update = new TaskCompletionSource<BranchActivityUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.WorkspaceCheckout.Commits = [Rig.Commit("one")];
        await rig.OpenAsync(rig.Workspace);
        // One path that Git names twice.
        GitChangeEntry[] files = [new() { Path = "a.cs", IndexChange = GitChangeKind.Deleted }, new() { Path = "a.cs", WorktreeChange = GitChangeKind.Untracked, IsTracked = false }];
        await rig.StoreAsync(rig.Workspace, 10, Rig.Sha("one"), files);
        await rig.StoreAsync(rig.Workspace, 20, Rig.Sha("one"), files);

        using var subscription = bridge.Subscribe(work => work(), u =>
        {
            update.TrySetResult(u);
            return Task.CompletedTask;
        });
        bridge.Open(rig.Ctx.WorkspaceId, rig.Workspace);
        var status = Assert.Single((await update.Task.WaitAsync(Patience)).Changed);
        var list = await server.GetAsync<ActivityPendingFiles>($"pending/{rig.Ctx.RepositoryId}");

        Assert.Equal(("10", Rig.Sha("one")), (status.PendingVersion, status.TipSha));
        Assert.Equal((status.PendingVersion, status.Gap, status.TipSha, status.PendingState.ToString()), (list.Version, list.Gap, list.HeadSha, list.State));
        Assert.NotNull(list.Gap);
        Assert.Equal((1, 1, 1), (status.PendingCount, list.Count, list.Entries!.Count));
    }

    [Fact]
    public async Task Too_many_files_and_an_unknown_status_are_said_with_the_version_kept()
    {
        await using var fixture = await Fixture.CreateAsync();
        var rig = fixture.Rig;
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, rig.Workspace);
        var never = Assert.Single((await page.NextAsync()).Changed);

        await rig.StoreAsync(rig.Workspace, 10, Rig.Sha("one"), [.. Enumerable.Range(0, PendingFiles.MostPerRepository + 1).Select(i => $"{i}.cs")]);
        var many = Assert.Single((await page.NextAsync()).Changed);
        await rig.StoreAsync(rig.Workspace, 20, Rig.Sha("one"), "a.cs");
        var few = Assert.Single((await page.NextAsync()).Changed);
        using (rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, rig.Workspace.Value))
        {
            var paused = Assert.Single((await page.NextAsync()).Changed);
            Assert.Equal((BranchActivityPendingState.Unknown, null, few.PendingVersion), (paused.PendingState, paused.PendingCount, paused.PendingVersion));
        }

        Assert.Equal((BranchActivityPendingState.Unknown, null, null), (never.PendingState, never.PendingCount, never.PendingVersion));
        Assert.Equal((BranchActivityPendingState.TooMany, 1501), (many.PendingState, many.PendingCount));
        Assert.Equal((BranchActivityPendingState.Known, 1), (few.PendingState, few.PendingCount));
        Assert.Equal(few with { Gap = null }, Assert.Single((await page.NextAsync()).Changed));
    }

    [Fact]
    public async Task An_edit_and_a_commit_are_passed_on_as_what_they_are()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [Rig.Commit("one")];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        await fixture.ScanAsync(changed: 0);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();

        await fixture.ScanAsync(changed: 3);
        var edit = await page.NextAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [Rig.Commit("two", "one"), Rig.Commit("one")];
        await fixture.Bridge.RefreshAsync();
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();
        var commit = page.TakeAll();

        Assert.True(edit is { HistoryChanged: false, Status.UncommittedFiles: 3 });
        Assert.Equal((fixture.Rig.Ctx.RepositoryId, "Ready", "Complete", 3), Facts(Assert.Single(edit.Changed)));
        Assert.Contains(commit, u => u.HistoryChanged);
        Assert.Equal("Ready", Assert.Single(commit[^1].Status.Repositories).State);
    }

    [Fact]
    public async Task Everything_that_happens_in_a_moment_is_one_read_and_one_update()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.SettleAsync();
        var reads = fixture.Database.Reads;

        for (var i = 1; i <= 50; i++)
            await fixture.ScanAsync(changed: i);
        page.AssertNothingMore();
        await fixture.SettleAsync();

        Assert.Equal(50, Assert.Single(page.TakeAll()).Status.Repositories[0].PendingCount);
        Assert.Equal(1, fixture.Database.Reads - reads);
    }

    [Fact]
    public async Task Events_of_other_contexts_and_workspaces_are_not_even_read()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("other");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.SettleAsync();
        var reads = fixture.Database.Reads;
        var history = fixture.Rig.Ctx.Resolve<IBranchHistoryNotifier>();
        var changes = fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>();

        await fixture.ScanAsync(changed: 5, feature);
        changes.Publish(fixture.WorkspaceId + 1, fixture.Rig.Workspace.Value);
        changes.Publish(fixture.WorkspaceId + 1, IWorkspaceGitChangesNotifier.AllContexts);
        history.Publish(new BranchHistoryChange(fixture.WorkspaceId, feature.Value, 1, 1));
        history.Publish(new BranchHistoryChange(fixture.WorkspaceId + 1, fixture.Rig.Workspace.Value, 1, 1));
        fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, feature.Value).Dispose();
        Assert.False(fixture.Bridge.IsReading);
        Assert.Equal(reads, fixture.Database.Reads);
        page.AssertNothingMore();

        changes.Publish(fixture.WorkspaceId, IWorkspaceGitChangesNotifier.AllContexts);
        Assert.True(fixture.Bridge.IsReading);
    }

    [Fact]
    public async Task A_paused_context_and_a_worker_that_is_away_are_states()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ScanAsync(changed: 2);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();

        var lease = fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, fixture.Rig.Workspace.Value);
        var paused = await page.NextAsync();
        lease.Dispose();
        var resumed = await page.NextAsync();
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        fixture.Worker.OnWorkerConnected("c");
        var away = await page.NextAsync();
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        fixture.Worker.OnWorkerDisconnected("c");
        var back = await page.NextAsync();

        Assert.Equal(
            [BranchActivityMonitoring.Paused, BranchActivityMonitoring.Active, BranchActivityMonitoring.WorkerAway, BranchActivityMonitoring.Active],
            new[] { paused, resumed, away, back }.Select(u => u.Status.Monitoring));
        Assert.Equal([null, 2, null, 2], new[] { paused, resumed, away, back }.Select(u => u.Status.Repositories[0].PendingCount));
        Assert.Equal([null, 2, null, 2], new[] { paused, resumed, away, back }.Select(u => u.Status.UncommittedFiles));
        Assert.All([paused, resumed, away, back], u => Assert.False(u.HistoryChanged));
    }

    /// <summary>The map takes the first list after such a time for a beginning, and not for what somebody saved just now.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task While_the_Worker_is_away_no_repository_is_known_in_every_context(bool isFeature)
    {
        await using var fixture = await Fixture.CreateAsync();
        var context = isFeature ? await fixture.Rig.AddFeatureAsync("own") : fixture.Rig.Workspace;
        await fixture.ScanAsync(changed: 2, context);
        fixture.Worker.OnWorkerConnected("c");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, context);
        var before = await page.NextAsync();
        await fixture.SettleAsync();
        page.TakeAll();

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        fixture.Worker.OnWorkerDisconnected("c");
        var away = await page.NextAsync();
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        fixture.Worker.OnWorkerConnected("d");
        var back = await page.NextAsync();

        Assert.Equal(
            [BranchActivityPendingState.Known, BranchActivityPendingState.Unknown, BranchActivityPendingState.Known],
            new[] { before, away, back }.Select(u => Assert.Single(u.Status.Repositories).PendingState));
        Assert.Single(away.Changed);
        Assert.Single(back.Changed);
    }

    /// <summary>
    /// The updates are states and no log: an absence that was over before it was read, or a connection that came before the old one
    /// ended, is no state of its own. The gap tells it. It is open until a scan was stored, also one that found nothing new:
    /// what comes after that is from now.
    /// </summary>
    [Theory]
    [InlineData("short", false)]
    [InlineData("overlapping", false)]
    [InlineData("the newer one ends", false)]
    [InlineData("pause", false)]
    [InlineData("short", true)]
    [InlineData("overlapping", true)]
    [InlineData("pause", true)]
    public async Task A_time_when_nobody_listened_is_told_also_when_it_was_over_before_it_was_read(string what, bool isFeature)
    {
        await using var fixture = await Fixture.CreateAsync();
        var context = isFeature ? await fixture.Rig.AddFeatureAsync("own") : fixture.Rig.Workspace;
        fixture.Worker.OnWorkerConnected("old");
        await fixture.ScanAsync(changed: 2, context);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, context);
        var first = Assert.Single((await page.NextAsync()).Status.Repositories);
        await fixture.SettleAsync();
        page.TakeAll();
        Assert.StartsWith(context.Value + ":", first.Gap);

        if (what == "pause")
            fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, context.Value).Dispose();
        if (what is "overlapping" or "the newer one ends")
            fixture.Worker.OnWorkerConnected("new");
        if (what != "pause")
            fixture.Worker.OnWorkerDisconnected(what == "the newer one ends" ? "new" : "old");
        if (what == "short")
            fixture.Worker.OnWorkerConnected("new");
        var after = Assert.Single((await page.NextAsync()).Changed);
        Assert.Equal(first with { Gap = null }, after);
        await fixture.SettleAsync();
        page.AssertNothingMore();

        await fixture.ScanAsync(changed: 2, context);
        var scanned = Assert.Single((await page.NextAsync()).Changed);
        Assert.Equal(first with { Gap = scanned.Gap }, scanned);
        Assert.NotNull(scanned.Gap);
        Assert.NotEqual(first.Gap, scanned.Gap);

        await fixture.ScanAsync(changed: 5, context);
        var saved = Assert.Single((await page.NextAsync()).Changed);
        Assert.Equal((5, scanned.Gap), (saved.PendingCount, saved.Gap));
    }

    /// <summary>The same through the real handler of the snapshots: only the version of the scan is another one.</summary>
    [Fact]
    public async Task A_scan_that_found_nothing_new_ends_the_gap()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Worker.OnWorkerConnected("old");
        await fixture.Rig.StoreAsync(fixture.Rig.Workspace, 5, Rig.Sha("head"), "a.txt");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var first = Assert.Single((await page.NextAsync()).Status.Repositories);
        await fixture.SettleAsync();
        page.TakeAll();
        fixture.Worker.OnWorkerConnected("new");
        Assert.Null(Assert.Single((await page.NextAsync()).Changed).Gap);

        await fixture.Rig.StoreAsync(fixture.Rig.Workspace, 6, Rig.Sha("head"), "a.txt");

        var scanned = Assert.Single((await page.NextAsync()).Changed);
        Assert.Equal(first with { Gap = scanned.Gap }, scanned);
        Assert.True(scanned.Gap is not null && scanned.Gap != first.Gap);
        await fixture.SettleAsync();
        page.AssertNothingMore();
    }

    [Fact]
    public async Task A_pause_of_another_context_is_no_gap_here()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("own");
        await fixture.ScanAsync(changed: 2);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var before = Assert.Single((await page.NextAsync()).Status.Repositories).Gap;

        fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, feature.Value).Dispose();
        await fixture.ScanAsync(changed: 3);

        var saved = Assert.Single((await page.NextAsync()).Changed);
        Assert.Equal((3, before), (saved.PendingCount, saved.Gap));
        Assert.NotNull(before);
    }

    [Fact]
    public async Task A_feature_has_its_own_state_and_not_that_of_the_workspace()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("own");
        await fixture.ScanAsync(changed: 9);
        fixture.Rig.WorkspaceCheckout.Commits = [Rig.Commit("one")];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        var page = fixture.Subscribe();

        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        var update = await page.NextAsync();

        Assert.Equal((feature.Value, (int?)null), (update.Status.ContextId, update.Status.UncommittedFiles));
        Assert.Equal((fixture.Rig.Ctx.RepositoryId, "Missing", null, null), Facts(Assert.Single(update.Status.Repositories)));
    }

    [Fact]
    public async Task A_removed_context_and_one_of_another_workspace_have_no_repositories()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();

        fixture.Bridge.Open(fixture.WorkspaceId + 1, fixture.Rig.Workspace);
        var foreign = await page.NextAsync();
        var feature = await fixture.Rig.AddFeatureAsync("gone");
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        await page.NextAsync();
        await using (var db = await fixture.Rig.OpenDbAsync())
        {
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
        }

        fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.WorkspaceId, IWorkspaceGitChangesNotifier.AllContexts);
        var removed = await page.NextAsync();

        Assert.All([foreign, removed], u => Assert.True(u.Status is { Monitoring: BranchActivityMonitoring.ContextRemoved, Repositories.Count: 0 }));
    }

    [Fact]
    public async Task A_repository_that_left_the_feature_is_gone_and_the_map_is_loaded_again()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("smaller");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        await page.NextAsync();

        await using (var db = await fixture.Rig.OpenDbAsync())
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == feature.Value).ExecuteUpdateAsync(s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.Removed));
        fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.WorkspaceId, feature.Value);
        var update = await page.NextAsync();

        Assert.True(update is { HistoryChanged: true, Changed.Count: 0, Status: { Repositories.Count: 0, Monitoring: BranchActivityMonitoring.Active } });
    }

    [Fact]
    public async Task The_number_of_files_is_known_only_when_every_repository_was_scanned_without_an_error()
    {
        await using var fixture = await Fixture.CreateAsync();
        var second = await fixture.Rig.AddRepositoryAsync("second");
        await fixture.ScanAsync(changed: 0);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var counts = new List<int?> { (await page.NextAsync()).Status.UncommittedFiles };

        async Task SetSecondAsync(int changed, string? error)
        {
            await using (var db = await fixture.Rig.OpenDbAsync())
            {
                var row = await db.WorkspaceGitContextRepositoryStatuses.SingleOrDefaultAsync(s => s.WorkspaceRepositoryId == second.WorkspaceRepositoryId);
                if (row is null)
                    db.WorkspaceGitContextRepositoryStatuses.Add(row = new WorkspaceGitContextRepositoryStatus { WorkspaceFeatureContextId = fixture.Rig.Workspace.Value, WorkspaceRepositoryId = second.WorkspaceRepositoryId });
                (row.ChangedCount, row.PathCount, row.LastErrorCode) = (changed, changed, error);
                await db.SaveChangesAsync();
            }

            fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.WorkspaceId, fixture.Rig.Workspace.Value);
            counts.Add((await page.NextAsync()).Status.UncommittedFiles);
        }

        await SetSecondAsync(0, null);
        await SetSecondAsync(0, "failed");
        await SetSecondAsync(2, null);
        await SetSecondAsync(2, "failed"); // what it found once says nothing about now

        Assert.Equal([null, 0, null, 2, null], counts);
    }

    /// <summary>Without a checkout there is no working tree. That is known of one context, and only when the Worker said so.</summary>
    [Fact]
    public async Task A_repository_without_a_checkout_is_not_asked_about_changes()
    {
        await using var fixture = await Fixture.CreateAsync();
        var second = await fixture.Rig.AddRepositoryAsync("second");
        var feature = await fixture.Rig.AddFeatureAsync("next");
        await fixture.ScanAsync(changed: 0);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var counts = new List<int?> { (await page.NextAsync()).Status.UncommittedFiles };

        async Task SetAsync(WorkspaceFeatureContextId context, int workspaceRepositoryId, RepoSyncStatus status)
        {
            await using (var db = await fixture.Rig.OpenDbAsync())
            {
                var row = await db.WorkspaceRepositoryContextStates.SingleOrDefaultAsync(s => s.WorkspaceFeatureContextId == context.Value && s.WorkspaceRepositoryId == workspaceRepositoryId);
                if (row is null)
                    db.WorkspaceRepositoryContextStates.Add(row = new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = context.Value, WorkspaceRepositoryId = workspaceRepositoryId });
                row.SyncStatus = status;
                await db.SaveChangesAsync();
            }

            await fixture.Bridge.RefreshAsync();
            await fixture.SettleAsync();
            counts.Add((await fixture.Subscribe().NextAsync()).Status.UncommittedFiles);
        }

        await SetAsync(feature, second.WorkspaceRepositoryId, RepoSyncStatus.NotCloned); // not this context
        await SetAsync(fixture.Rig.Workspace, second.WorkspaceRepositoryId, RepoSyncStatus.Error); // there can be a checkout
        await SetAsync(fixture.Rig.Workspace, second.WorkspaceRepositoryId, RepoSyncStatus.NotCloned);
        Assert.Equal([null, null, null, 0], counts);

        // A person cloned it, and the scan knows of it before the next sync does.
        await using (var db = await fixture.Rig.OpenDbAsync())
        {
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus { WorkspaceFeatureContextId = fixture.Rig.Workspace.Value, WorkspaceRepositoryId = second.WorkspaceRepositoryId, ChangedCount = 1, PathCount = 1 });
            await db.SaveChangesAsync();
        }

        await SetAsync(fixture.Rig.Workspace, second.WorkspaceRepositoryId, RepoSyncStatus.NotCloned);
        Assert.Equal(1, counts[^1]);
    }

    [Fact]
    public async Task The_uncommitted_files_are_those_of_every_repository_with_a_checkout()
    {
        await using var fixture = await Fixture.CreateAsync();
        var rig = fixture.Rig;
        var second = await rig.AddRepositoryAsync("second");
        var third = await rig.AddRepositoryAsync("third");
        static GitChangeEntry[] Files(int count) => [.. Enumerable.Range(0, count).Select(i => new GitChangeEntry { Path = $"{i}.cs", WorktreeChange = GitChangeKind.Modified })];
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, rig.Workspace);
        await page.NextAsync();
        async Task<BranchActivityUpdate> StoreAsync(long version, int repositoryId, GitChangeEntry[] files)
        {
            await rig.StoreAsync(rig.Workspace, version, Rig.Sha("one"), files, repositoryId);
            await fixture.SettleAsync();
            return Assert.Single(page.TakeAll());
        }

        // A path that Git names twice is one file.
        Assert.Null((await StoreAsync(10, rig.Ctx.RepositoryId, [.. Files(2), new() { Path = "0.cs", IndexChange = GitChangeKind.Deleted }])).Status.UncommittedFiles);
        // The third one was never scanned, so the number is not known.
        Assert.Null((await StoreAsync(10, second.RepositoryId, Files(3))).Status.UncommittedFiles);

        await using (var db = await rig.OpenDbAsync())
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = rig.Workspace.Value, WorkspaceRepositoryId = third.WorkspaceRepositoryId, SyncStatus = RepoSyncStatus.NotCloned,
            });
            await db.SaveChangesAsync();
        }

        rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.WorkspaceId, rig.Workspace.Value);
        await fixture.SettleAsync();
        var without = Assert.Single(page.TakeAll());
        Assert.Equal((third.RepositoryId, BranchActivityPendingState.NoCheckout, null, null), Pending(without));
        Assert.Equal(5, without.Status.UncommittedFiles);

        // Cloned by a person: the scan knows of it before the next sync does. Then the folder is gone again.
        var cloned = await StoreAsync(10, third.RepositoryId, Files(4));
        Assert.Equal((third.RepositoryId, BranchActivityPendingState.Known, 4, "10"), Pending(cloned));
        Assert.Equal(9, cloned.Status.UncommittedFiles);
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceGitContextRepositoryStatuses.Where(s => s.WorkspaceRepositoryId == third.WorkspaceRepositoryId).ExecuteUpdateAsync(s => s.SetProperty(r => r.LastErrorCode, "RepositoryNotFound"));
        rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.WorkspaceId, rig.Workspace.Value);
        await fixture.SettleAsync();
        var gone = Assert.Single(page.TakeAll());
        Assert.Equal((third.RepositoryId, BranchActivityPendingState.NoCheckout, null, null), Pending(gone));
        Assert.Equal(5, gone.Status.UncommittedFiles);
        static (int, BranchActivityPendingState, int?, string?) Pending(BranchActivityUpdate update) =>
            Assert.Single(update.Changed) is var r ? (r.Id, r.PendingState, r.PendingCount, r.PendingVersion) : default;

        var tooMany = await StoreAsync(20, second.RepositoryId, Files(PendingFiles.MostPerRepository + 1));
        Assert.Equal((BranchActivityPendingState.TooMany, 2 + PendingFiles.MostPerRepository + 1), (Assert.Single(tooMany.Changed).PendingState, tooMany.Status.UncommittedFiles));

        using (rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, rig.Workspace.Value))
        {
            await fixture.SettleAsync();
            Assert.Null(page.TakeAll()[^1].Status.UncommittedFiles);
        }
    }

    private static BranchActivityUnknownRepository Unknown(
        BranchActivityStatus status, BranchActivityUnknownReason reason, string? error = null) =>
        new(status.Repositories[0].Id, "graymoon-api", reason, error);

    /// <summary>The defect: the stored 0 stayed, and it looked as if it were of now.</summary>
    [Fact]
    public async Task A_stored_zero_is_not_clean_after_a_failed_read_until_the_next_good_one()
    {
        await using var fixture = await Fixture.CreateAsync();
        var rig = fixture.Rig;
        await rig.StoreAsync(rig.Workspace, 10, Rig.Sha("one"));
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, rig.Workspace);
        var clean = (await page.NextAsync()).Status;
        await rig.FailAsync(rig.Workspace, 11, "GitError", "git failed");
        var failed = (await page.NextAsync()).Status;
        await rig.StoreAsync(rig.Workspace, 12, Rig.Sha("one"));
        var again = (await page.NextAsync()).Status;
        await rig.StoreAsync(rig.Workspace, 13, Rig.Sha("one"), "a.cs");
        var edited = (await page.NextAsync()).Status;

        Assert.Equal([(true, 0), (false, null), (true, 0), (false, 1)], new[] { clean, failed, again, edited }.Select(s => (s.IsClean, s.UncommittedFiles)));
        Assert.Equal([Unknown(failed, BranchActivityUnknownReason.ReadFailed, "git failed")], failed.UnknownRepositories);
        Assert.Equal((BranchActivityPendingState.Unknown, "10"), (failed.Repositories[0].PendingState, failed.Repositories[0].PendingVersion));
        Assert.All([clean, again, edited], s => Assert.Empty(s.UnknownRepositories));
    }

    [Fact]
    public async Task A_first_read_that_failed_gives_no_number_and_says_that_the_read_failed()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var before = (await page.NextAsync()).Status;
        await fixture.Rig.FailAsync(fixture.Rig.Workspace, 1, "NoAnswer");
        var failed = (await page.NextAsync()).Status;

        Assert.Equal([Unknown(before, BranchActivityUnknownReason.NotRead)], before.UnknownRepositories);
        Assert.Equal([Unknown(failed, BranchActivityUnknownReason.ReadFailed, "NoAnswer")], failed.UnknownRepositories);
        Assert.Equal((true, false, null, null), (failed.HasCheckout, failed.IsClean, failed.UncommittedFiles, failed.Repositories[0].PendingCount));
    }

    /// <summary>As after a start of the App: the row is from before it.</summary>
    [Fact]
    public async Task A_stored_zero_that_was_not_read_since_the_App_listens_is_not_clean()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Rig.OpenDbAsync())
        {
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = fixture.Rig.Workspace.Value, WorkspaceRepositoryId = fixture.Rig.Ctx.WorkspaceRepositoryId, SnapshotVersion = 10, ContentVersion = 10, PathCount = 0,
            });
            await db.SaveChangesAsync();
        }

        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var status = (await page.NextAsync()).Status;

        Assert.Equal((0, false), (status.UncommittedFiles, status.IsClean));
        Assert.Equal([Unknown(status, BranchActivityUnknownReason.NotRead)], status.UnknownRepositories);
    }

    [Fact]
    public async Task Nothing_is_clean_while_nobody_can_read()
    {
        await using var fixture = await Fixture.CreateAsync();
        var rig = fixture.Rig;
        await rig.StoreAsync(rig.Workspace, 10, Rig.Sha("one"));
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, rig.Workspace);
        Assert.True((await page.NextAsync()).Status.IsClean);

        BranchActivityStatus paused;
        using (rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, rig.Workspace.Value))
            paused = (await page.NextAsync()).Status;
        await page.NextAsync();
        rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        fixture.Worker.OnWorkerConnected("c");
        var away = (await page.NextAsync()).Status;

        Assert.Equal((false, false), (paused.IsClean, away.IsClean));
        Assert.Equal([Unknown(paused, BranchActivityUnknownReason.MonitoringPaused)], paused.UnknownRepositories);
        Assert.Equal([Unknown(away, BranchActivityUnknownReason.WorkerAway)], away.UnknownRepositories);
    }

    /// <summary>One missing folder means two things: never cloned, or cloned and gone.</summary>
    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, GitChangesScanErrorCodes.RepositoryNotFound, false)]
    [InlineData(true, GitChangesScanErrorCodes.NoAnswer, true)]
    [InlineData(false, GitChangesScanErrorCodes.RepositoryNotFound, true)]
    public async Task A_repository_has_no_checkout_only_when_the_last_sync_and_the_last_read_agree(bool isNotCloned, string? error, bool hasCheckout)
    {
        await using var fixture = await Fixture.CreateAsync();
        var rig = fixture.Rig;
        await rig.StoreAsync(rig.Workspace, 10, Rig.Sha("one"));
        var second = await rig.AddRepositoryAsync("second");
        await using (var db = await rig.OpenDbAsync())
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = rig.Workspace.Value, WorkspaceRepositoryId = second.WorkspaceRepositoryId, SyncStatus = isNotCloned ? RepoSyncStatus.NotCloned : RepoSyncStatus.InSync,
            });
            await db.SaveChangesAsync();
        }

        if (error is not null)
            await rig.FailAsync(rig.Workspace, 1, error, "why", second.RepositoryId);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, rig.Workspace);
        var status = (await page.NextAsync()).Status;

        // The first repository is clean, so the second one decides.
        Assert.Equal(!hasCheckout, status.IsClean);
        Assert.Equal(
            hasCheckout ? [new BranchActivityUnknownRepository(second.RepositoryId, "second", BranchActivityUnknownReason.ReadFailed, "why")] : [],
            status.UnknownRepositories);
        var files = await ActivatorUtilities.CreateInstance<PendingFilesReader>(rig.Ctx.Resolve<IServiceProvider>())
            .ReadAsync(fixture.WorkspaceId, rig.Workspace.Value, second.RepositoryId, CancellationToken.None);
        Assert.Equal(hasCheckout ? "Unknown" : null, files?.State);
    }

    /// <summary>The row of the error has no commit, and the history must not be read again for it.</summary>
    [Fact]
    public async Task A_first_read_that_failed_is_no_scan_for_the_stored_histories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Rig.FailAsync(fixture.Rig.Workspace, 1, "NoAnswer");

        Assert.Null(await fixture.Rig.Store.FindScanVersionAsync(
            new BranchHistoryKey(fixture.Rig.Workspace.Value, fixture.Rig.Ctx.WorkspaceRepositoryId), CancellationToken.None));
    }

    [Fact]
    public async Task Without_any_checkout_nothing_is_known()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Rig.OpenDbAsync())
        {
            foreach (var link in await db.WorkspaceRepositories.Select(l => l.WorkspaceRepositoryId).ToListAsync())
            {
                var row = await db.WorkspaceRepositoryContextStates.SingleOrDefaultAsync(s => s.WorkspaceFeatureContextId == fixture.Rig.Workspace.Value && s.WorkspaceRepositoryId == link);
                if (row is null)
                    db.WorkspaceRepositoryContextStates.Add(row = new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = fixture.Rig.Workspace.Value, WorkspaceRepositoryId = link });
                row.SyncStatus = RepoSyncStatus.NotCloned;
            }

            await db.SaveChangesAsync();
        }

        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);

        var status = (await page.NextAsync()).Status;
        Assert.Equal((null, false, false), (status.UncommittedFiles, status.HasCheckout, status.IsClean));
        Assert.Empty(status.UnknownRepositories);
    }

    // Races.

    /// <summary>The circuit ends on another thread while a page opens a context: in the middle of adding the handlers.</summary>
    [Fact]
    public async Task Disposal_while_a_context_is_opened_leaves_no_subscription()
    {
        await using var fixture = await Fixture.CreateAsync();
        var notifier = new NotifierWithHook();
        var bridge = ActivatorUtilities.CreateInstance<BranchActivityBridge>(fixture.Rig.Ctx.Resolve<IServiceProvider>(), notifier);
        var disposal = new Thread(bridge.Dispose);
        notifier.OnAdd = () =>
        {
            disposal.Start();
            // It either is through or waits until the opening is.
            while (disposal.ThreadState is not (ThreadState.Stopped or ThreadState.WaitSleepJoin))
                Thread.Yield();
        };

        bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        Assert.True(disposal.Join(Patience));

        Assert.Equal(0, notifier.Handlers);
        Assert.Equal(0, SubscriptionsIn(fixture.Rig));
    }

    [Fact]
    public async Task Nothing_of_the_old_context_arrives_after_the_switch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("next");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();

        // The update waits for the dispatcher, and on the dispatcher the person switches first.
        page.Hold();
        await fixture.ScanAsync(changed: 4);
        await fixture.AdvanceUntilAsync(() => page.Waiting > 0);
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        await page.ReleaseAsync();
        var next = await page.NextAsync();
        await fixture.SettleAsync();

        Assert.True(next.IsFirst);
        Assert.Equal(feature.Value, next.Status.ContextId);
        page.AssertNothingMore();
    }

    [Fact]
    public async Task A_read_that_is_under_way_during_the_switch_is_dropped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("next");
        var page = fixture.Subscribe();
        var read = fixture.Database.HoldNext();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await read.Started.WaitAsync(Patience);
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        var next = await page.NextAsync();
        read.Release();
        await fixture.SettleAsync();

        Assert.Equal(feature.Value, next.Status.ContextId);
        page.AssertNothingMore();
    }

    [Fact]
    public async Task Away_and_back_begins_from_the_start()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("next");
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await fixture.SettleAsync();

        var last = await page.NextAsync();
        if (last.Status.ContextId == feature.Value)
            last = await page.NextAsync();
        Assert.True(last.IsFirst);
        Assert.Equal(fixture.Rig.Workspace.Value, last.Status.ContextId);
        Assert.Equal(5, SubscriptionsIn(fixture.Rig));
    }

    [Fact]
    public async Task What_happens_during_a_read_is_read_again()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        page.Hold();
        await fixture.ScanAsync(changed: 1);
        await fixture.AdvanceUntilAsync(() => page.Waiting > 0); // read, and not delivered yet
        await fixture.ScanAsync(changed: 2);
        await page.ReleaseAsync();

        Assert.Equal(1, (await page.NextAsync()).Status.Repositories[0].PendingCount);
        Assert.Equal(2, (await page.NextAsync()).Status.Repositories[0].PendingCount);
    }

    [Fact]
    public async Task Disposal_while_an_update_waits_ends_everything_and_removes_every_subscription()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.Bridge.ShowActivityAsync();
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();
        page.TakeAll();
        page.Hold();
        await fixture.ScanAsync(changed: 1);
        await fixture.AdvanceUntilAsync(() => page.Waiting > 0);

        fixture.Bridge.Dispose();
        await page.ReleaseAsync();
        var reads = fixture.Database.Reads;
        await fixture.ScanAsync(changed: 2);
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        fixture.Bridge.Dispose();

        page.AssertNothingMore();
        Assert.Equal(reads, fixture.Database.Reads);
        Assert.Equal(0, SubscriptionsIn(fixture.Rig));
        // The renewal is gone too: nothing is left to run in the coming weeks.
        fixture.Cache.Calls.Clear();
        fixture.Rig.Clock.Advance(TimeSpan.FromDays(30));
        Assert.Empty(fixture.Cache.Calls);
    }

    [Fact]
    public async Task Closing_removes_every_subscription_and_opening_again_works()
    {
        await using var fixture = await Fixture.CreateAsync();
        Assert.Equal(0, SubscriptionsIn(fixture.Rig));
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        Assert.Equal(5, SubscriptionsIn(fixture.Rig));
        fixture.Bridge.Close();
        Assert.Equal(0, SubscriptionsIn(fixture.Rig));

        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);

        Assert.True((await page.NextAsync()).IsFirst);
    }

    [Fact]
    public async Task The_scope_of_the_circuit_disposes_it()
    {
        await using var rig = await Rig.CreateAsync();
        var scope = rig.Ctx.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<BranchActivityBridge>();
        Assert.Same(bridge, scope.ServiceProvider.GetRequiredService<BranchActivityBridge>());
        using (var other = rig.Ctx.CreateScope())
            Assert.NotSame(bridge, other.ServiceProvider.GetRequiredService<BranchActivityBridge>());
        bridge.Open(rig.Ctx.WorkspaceId, rig.Workspace);
        Assert.Equal(5, SubscriptionsIn(rig));

        scope.Dispose();

        Assert.Equal(0, SubscriptionsIn(rig));
    }

    /// <summary>The map waits for the first answer about every repository. These are answers without a commit, so nothing of the history itself changes.</summary>
    [Theory]
    [InlineData("the Worker cannot read it", "Failed", null)]
    [InlineData("a merge is in progress", "Deferred", "Deferred")]
    [InlineData("there is no checkout", "Stale", "Unavailable")]
    [InlineData("the monitoring is paused", "Stale", null)]
    public async Task A_first_read_that_ends_without_commits_is_news_for_the_map(string end, string state, string? coverage)
    {
        await using var fixture = await Fixture.CreateAsync();
        var held = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkout = fixture.Rig.WorkspaceCheckout;
        checkout.Override = (_, _) => held.Task;
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        var isPaused = end == "the monitoring is paused";
        using var lease = isPaused ? fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.WorkspaceId, fixture.Rig.Workspace.Value) : null;
        await fixture.Bridge.ShowActivityAsync();
        while (!isPaused && (await page.NextAsync()).Status.Repositories[0].State != "Loading")
        {
        }

        checkout.Coverage = coverage is null ? checkout.Coverage : Enum.Parse<GitHistoryCoverage>(coverage);
        held.SetResult(coverage is null ? new WorkerCommandResponse(false, null, "Worker command timed out.") : Rig.Success(checkout.Answer(new GitBranchHistoryRequest())));
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();

        var last = page.TakeAll().Last(u => u.HistoryChanged);
        Assert.Equal((state, coverage), (last.Status.Repositories[0].State, last.Status.Repositories[0].Coverage));
    }

    [Fact]
    public async Task A_repository_that_joins_while_Activity_is_shown_is_read_at_once()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.Bridge.ShowActivityAsync();
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();
        Assert.Empty(fixture.Cache.Refreshes);

        var joined = await fixture.Rig.AddRepositoryAsync("joined");
        fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.WorkspaceId, fixture.Rig.Workspace.Value);
        await fixture.AdvanceUntilAsync(() => fixture.Rig.Checkout("test-ws", "joined").Requests.Count == 1);
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();

        Assert.Equal((fixture.Rig.Workspace, joined.RepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)), Assert.Single(fixture.Cache.Refreshes));
        Assert.All(page.TakeAll()[^1].Status.Repositories, r => Assert.DoesNotContain(r.State, new[] { "Missing", "Loading" }));
    }

    [Fact]
    public async Task A_check_that_failed_is_a_state_until_one_works()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        Assert.False((await page.NextAsync()).Status.HasCheckFailed);

        fixture.Cache.Failure = new InvalidOperationException("The database failed.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Bridge.ShowActivityAsync());
        Assert.True((await page.NextAsync()).Status.HasCheckFailed);

        fixture.Cache.Failure = null;
        await fixture.Bridge.ShowActivityAsync();
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();
        Assert.False(page.TakeAll()[^1].Status.HasCheckFailed);
    }

    /// <summary>Two checks run together: showing Activity, the renewal, Refresh. What counts is the one that began last, not the one that ended last.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_late_end_of_an_older_check_does_not_replace_the_result_of_a_newer_one(bool isOlderFailed)
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Cache.Next = () => held.Task;
        var older = fixture.Bridge.ShowActivityAsync();
        fixture.Cache.Failure = isOlderFailed ? null : new InvalidOperationException("The database failed.");
        var newer = await Record.ExceptionAsync(() => fixture.Bridge.ShowActivityAsync());
        Assert.Equal(!isOlderFailed, newer is not null);
        fixture.Cache.Failure = null;
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();
        var updates = page.TakeAll();

        if (isOlderFailed)
            held.SetException(new InvalidOperationException("The database was busy for too long."));
        else
            held.SetResult();
        Assert.Equal(isOlderFailed, await Record.ExceptionAsync(() => older) is not null);
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();

        Assert.Equal(!isOlderFailed, updates.Concat(page.TakeAll()).Last().Status.HasCheckFailed);
    }

    /// <summary>Refresh only asks for reads then. That it worked does not say that the context counts as viewed.</summary>
    [Fact]
    public async Task Refresh_during_a_check_does_not_hide_that_the_check_failed()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Cache.Next = () => held.Task;
        var check = fixture.Bridge.ShowActivityAsync();

        await fixture.Bridge.RefreshAsync();
        held.SetException(new InvalidOperationException("The database was busy for too long."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();

        Assert.True(page.TakeAll()[^1].Status.HasCheckFailed);
    }

    /// <summary>Refresh alone does not count as looking at the context: the cleanup of the start would delete the row below the read, and no event would read it again.</summary>
    [Fact]
    public async Task Refresh_after_a_check_that_failed_does_that_check()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [At("one", 100)];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        await fixture.Rig.SetRowAsync(fixture.Rig.Workspace, row => (row.State, row.LastViewedAtUtc) = (BranchHistoryState.Missing, fixture.Rig.Clock.GetUtcNow().UtcDateTime.AddDays(-91)));
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        fixture.Cache.Failure = new InvalidOperationException("The database failed.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Bridge.ShowActivityAsync());
        fixture.Cache.Failure = null;

        var checkout = fixture.Rig.WorkspaceCheckout;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        checkout.Override = async (request, _) =>
        {
            await held.Task;
            return checkout.Answer(request);
        };
        var before = checkout.Requests.Count;
        await fixture.Bridge.RefreshAsync();
        await fixture.AdvanceUntilAsync(() => checkout.Requests.Count > before);
        await fixture.Rig.Store.DeleteUnusedAsync(CancellationToken.None);
        held.SetResult();
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();

        var status = page.TakeAll()[^1].Status;
        Assert.Equal((false, "Ready", null), (status.HasCheckFailed, status.Repositories[0].State, status.Repositories[0].Error));
    }

    // Subscribers.

    [Fact]
    public async Task What_a_handler_failed_on_comes_again_with_the_next_update()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [At("one", 100)];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        await fixture.ScanAsync(changed: 0);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.SettleAsync();

        page.Failure = new InvalidOperationException("The circuit was busy.");
        fixture.Rig.WorkspaceCheckout.Commits = [At("two", 200, "one"), At("one", 100)];
        await fixture.Bridge.RefreshAsync();
        await fixture.Rig.SettleAsync();
        await fixture.SettleAsync();
        Assert.Contains(page.TakeAll(), u => u.HistoryChanged);
        page.Failure = null;
        await fixture.ScanAsync(changed: 1);
        await fixture.SettleAsync();

        var update = Assert.Single(page.TakeAll());
        Assert.True(update is { HistoryChanged: true, IsFirst: false });
        Assert.Equal(1, Assert.Single(update.Changed).PendingCount);
        // Once it worked it is done.
        await fixture.ScanAsync(changed: 2);
        Assert.False((await page.NextAsync()).HistoryChanged);
    }

    /// <summary>It can have shown a part of what it failed on, so the way back is news for it as well.</summary>
    [Fact]
    public async Task After_a_failure_the_state_from_before_it_is_delivered_too()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ScanAsync(changed: 1);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.SettleAsync();

        page.Failure = new InvalidOperationException("The circuit was busy.");
        await fixture.ScanAsync(changed: 2);
        await page.NextAsync();
        await fixture.SettleAsync();
        page.Failure = null;
        await fixture.ScanAsync(changed: 1);
        await fixture.SettleAsync();

        Assert.Equal(1, Assert.Single(Assert.Single(page.TakeAll()).Changed).PendingCount);
    }

    [Fact]
    public async Task A_handler_that_never_returns_stops_only_its_own_updates()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("next");
        var never = new TaskCompletionSource();
        var stuck = fixture.Subscribe();
        stuck.Gate = never.Task;
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await stuck.NextAsync();
        await page.NextAsync();

        for (var i = 1; i <= 5; i++)
        {
            await fixture.ScanAsync(changed: i);
            Assert.Equal(i, (await page.NextAsync()).Status.Repositories[0].PendingCount);
        }

        stuck.AssertNothingMore();
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        Assert.Equal(feature.Value, (await page.NextAsync()).Status.ContextId);
        fixture.Bridge.Close();
        Assert.False(fixture.Bridge.IsReading);
        Assert.Equal(0, SubscriptionsIn(fixture.Rig));

        // It comes back at last: one update with the latest state, not a queue of those it missed.
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        stuck.Gate = Task.CompletedTask;
        never.SetResult();
        await fixture.SettleAsync();
        var last = Assert.Single(stuck.TakeAll());
        Assert.True(last.IsFirst);
        Assert.Equal(5, last.Status.Repositories[0].PendingCount);
    }

    [Fact]
    public async Task A_subscriber_that_fails_disturbs_nobody_and_gets_the_next_change()
    {
        await using var fixture = await Fixture.CreateAsync();
        var failing = fixture.Subscribe(fail: true);
        var gone = new Page(new ObjectDisposedException("circuit"), isDispatcherGone: true);
        fixture.Bridge.Subscribe(gone.InvokeAsync, gone.OnUpdateAsync);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await failing.NextAsync();

        await fixture.ScanAsync(changed: 1);

        Assert.Equal(1, (await page.NextAsync()).Status.Repositories[0].PendingCount);
        Assert.Equal(1, (await failing.NextAsync()).Status.Repositories[0].PendingCount);
    }

    [Fact]
    public async Task A_late_subscriber_gets_everything_and_a_removed_one_nothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ScanAsync(changed: 1);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();

        var late = fixture.Subscribe();
        var first = await late.NextAsync();
        page.Subscription!.Dispose();
        await fixture.ScanAsync(changed: 2);
        await late.NextAsync();
        await fixture.SettleAsync();

        Assert.True(first.IsFirst);
        Assert.Equal(1, first.Status.Repositories[0].PendingCount);
        page.AssertNothingMore();
    }

    [Fact]
    public async Task A_subscriber_that_leaves_while_its_update_waits_gets_nothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        page.Hold();
        await fixture.ScanAsync(changed: 1);
        await fixture.AdvanceUntilAsync(() => page.Waiting > 0);

        page.Subscription!.Dispose();
        await page.ReleaseAsync();
        await fixture.SettleAsync();

        page.AssertNothingMore();
    }

    [Fact]
    public async Task Nothing_is_read_while_nobody_listens()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await fixture.ScanAsync(changed: 1);
        await fixture.SettleAsync();
        Assert.Equal(0, fixture.Database.Reads);

        var first = fixture.Subscribe();
        var update = await first.NextAsync();
        Assert.True(update is { IsFirst: true, HistoryChanged: true });
        Assert.Equal(1, update.Status.Repositories[0].PendingCount);

        await fixture.SettleAsync();
        first.Subscription!.Dispose();
        var reads = fixture.Database.Reads;
        await fixture.ScanAsync(changed: 2);
        Assert.False(fixture.Bridge.IsReading);
        Assert.Equal(reads, fixture.Database.Reads);
        // The next one gets what happened meanwhile, and not first what was known before.
        Assert.Equal(2, (await fixture.Subscribe().NextAsync()).Status.Repositories[0].PendingCount);
    }

    [Fact]
    public async Task When_the_last_subscriber_leaves_during_a_read_there_is_no_other_one()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        var read = fixture.Database.HoldNext();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await read.Started.WaitAsync(Patience);
        await fixture.ScanAsync(changed: 1);
        page.Subscription!.Dispose();
        read.Release();
        await fixture.SettleAsync();

        Assert.Equal(1, fixture.Database.Reads);
        // The scan waits for the next one.
        Assert.Equal(1, (await fixture.Subscribe().NextAsync()).Status.Repositories[0].PendingCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_first_read_that_fails_is_told_and_tried_again_at_the_next_occasion(bool byRefresh)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ScanAsync(changed: 1);
        var page = fixture.Subscribe();
        for (var i = 0; i < 3; i++)
            fixture.Database.FailNext();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var failed = await page.NextAsync();
        await fixture.SettleAsync();
        var reads = fixture.Database.Reads;
        Assert.InRange(reads, 1, 2); // the connection of the Worker answers while the context is opened
        fixture.Rig.Clock.Advance(TimeSpan.FromHours(1));
        Assert.False(fixture.Bridge.IsReading);
        Assert.Equal(reads, fixture.Database.Reads);
        page.AssertNothingMore();
        fixture.Database.StopFailing();

        using var cancel = new CancellationTokenSource();
        var refresh = Task.CompletedTask;
        fixture.Cache.WaitForEver = true; // so it is not an event of the histories that reads again
        if (byRefresh)
            refresh = fixture.Bridge.RefreshAsync(null, cancel.Token);
        else
            await fixture.ScanAsync(changed: 1);
        var update = await page.NextAsync();

        cancel.Cancel();
        await Task.WhenAny(refresh);
        Assert.True(failed is { IsFirst: true, HistoryChanged: false, Status: { IsReadFailed: true, Repositories.Count: 0, UncommittedFiles: null } });
        Assert.True(update is { IsFirst: true, HistoryChanged: true, Status: { IsReadFailed: false, Repositories.Count: 1 } });
    }

    [Fact]
    public async Task A_read_that_fails_waits_for_the_next_event()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await fixture.SettleAsync();
        page.TakeAll();
        fixture.Database.FailNext();
        var reads = fixture.Database.Reads;
        await fixture.ScanAsync(changed: 1);
        await fixture.SettleAsync();
        Assert.Equal(1, fixture.Database.Reads - reads);
        // What was known stays, and the page can say that it may be old.
        Assert.True(Assert.Single(page.TakeAll()) is { IsFirst: false, HistoryChanged: false, Changed.Count: 0, Status: { IsReadFailed: true, Repositories.Count: 1 } });

        await fixture.ScanAsync(changed: 2);

        var update = await page.NextAsync();
        Assert.False(update.Status.IsReadFailed);
        Assert.Equal(2, update.Status.Repositories[0].PendingCount);
    }

    // The histories.

    [Fact]
    public async Task An_open_page_keeps_the_histories_watched_for_as_long_as_it_shows_activity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var context = fixture.Rig.Workspace;
        fixture.Bridge.Open(fixture.WorkspaceId, context);
        await fixture.SettleAsync();
        fixture.Rig.Clock.Advance(TimeSpan.FromDays(20));
        Assert.Empty(fixture.Cache.Calls); // Activity was not shown

        await fixture.Bridge.ShowActivityAsync([7]);
        await fixture.Bridge.ShowActivityAsync();
        Assert.Equal([(context, "7"), (context, "")], fixture.Cache.Calls);
        await fixture.SettleAsync();
        for (var day = 0; day < 15; day++)
            fixture.Rig.Clock.Advance(TimeSpan.FromDays(1));
        await fixture.AdvanceUntilAsync(() => fixture.Cache.Calls.Count >= 4);
        Assert.Equal(4, fixture.Cache.Calls.Count); // after 7 and 14 days

        fixture.Bridge.HideActivity();
        fixture.Rig.Clock.Advance(TimeSpan.FromDays(30));
        await fixture.SettleAsync();
        Assert.Equal(4, fixture.Cache.Calls.Count);
    }

    [Fact]
    public async Task While_activity_is_shown_the_watch_goes_along_to_the_next_context()
    {
        await using var fixture = await Fixture.CreateAsync();
        var feature = await fixture.Rig.AddFeatureAsync("next");
        await fixture.Bridge.ShowActivityAsync(); // before the first context is open
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await fixture.AdvanceUntilAsync(() => fixture.Cache.Calls.Count == 1);
        fixture.Bridge.Open(fixture.WorkspaceId, feature);
        await fixture.AdvanceUntilAsync(() => fixture.Cache.Calls.Count == 2);
        await fixture.SettleAsync();
        fixture.Rig.Clock.Advance(TimeSpan.FromDays(8));
        await fixture.AdvanceUntilAsync(() => fixture.Cache.Calls.Count == 3);

        Assert.Equal([fixture.Rig.Workspace, feature, feature], fixture.Cache.Calls.Select(c => c.Context));
        fixture.Bridge.HideActivity();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        fixture.Rig.Clock.Advance(TimeSpan.FromDays(30));
        await fixture.SettleAsync();
        Assert.Equal(3, fixture.Cache.Calls.Count);
    }

    [Fact]
    public async Task Asking_for_the_histories_ends_with_the_context()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        fixture.Cache.WaitForEver = true;
        var show = fixture.Bridge.ShowActivityAsync();
        Assert.False(show.IsCompleted);

        fixture.Bridge.Close();
        await show.WaitAsync(Patience);

        // A page that gives up by itself hears of it as usual.
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        using var cancel = new CancellationTokenSource();
        var second = fixture.Bridge.ShowActivityAsync(null, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Patience));
    }

    [Fact]
    public async Task Refresh_asks_for_the_open_context_only()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Bridge.RefreshAsync();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await fixture.Bridge.RefreshAsync([3, 4]);
        await fixture.Bridge.RefreshAsync();

        Assert.Equal([(fixture.Rig.Workspace, "3,4"), (fixture.Rig.Workspace, "all")], fixture.Cache.Refreshes);
    }

    /// <summary>The same question in the browser and in the database, for the same history.</summary>
    [Theory]
    [InlineData("two", 200L, 2)] // still there
    [InlineData("four", 400L, 0)] // the tip
    [InlineData("gone", 250L, 2)] // rewritten: what is later
    [InlineData("gone", 200L, 2)]
    [InlineData("gone", 50L, 4)]
    [InlineData("gone", 900L, 0)]
    [InlineData("gone", null, 0)] // rewritten, and nothing says when it was
    [InlineData("gone", long.MaxValue, 0)]
    [InlineData("gone", -5L, 0)]
    [InlineData("", null, 4)] // there were no commits then
    [InlineData(null, 100L, 0)] // never seen
    public async Task Unseen_commits_are_counted_as_the_map_counts_them(string? name, long? time, int expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [At("four", 400, "three"), At("three", 300, "two"), At("two", 200, "one"), At("one", 100)];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        var sha = name is null or "" ? name : Rig.Sha(name);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        Assert.Equal(0, (await page.NextAsync()).Status.UnseenCommits);

        fixture.Bridge.SetLastSeen(fixture.Rig.Workspace, sha is null ? [] : [new BranchActivityLastSeen(fixture.Rig.Ctx.RepositoryId, sha, time)]);
        await fixture.SettleAsync();

        Assert.Equal(expected, page.TakeAll().LastOrDefault()?.Status.UnseenCommits ?? 0);
        if (time is null or >= 0) // the browser stores nothing it did not read from the model
            Assert.Equal(expected, await CountInTheBrowserAsync(fixture, sha, time));
    }

    /// <summary>Commits without a date and clocks that were wrong. Oldest first; a commit counts as made no earlier than the one before it.</summary>
    [Theory]
    [InlineData(new long[] { 100, -1, 300, -1 }, 100L, 2)] // the second one has the time of the first
    [InlineData(new long[] { 100, -1, 300, -1 }, 299L, 2)]
    [InlineData(new long[] { 100, -1, 300, -1 }, 300L, 0)]
    [InlineData(new long[] { -1, -1, 300, 400 }, 50L, 2)] // nothing says when the first two were made
    [InlineData(new long[] { -1, -1, -1, -1 }, 50L, 0)]
    [InlineData(new long[] { 100, 900, 200, 300 }, 250L, 3)] // the second clock was ahead
    [InlineData(new long[] { 100, 900, 200, 300 }, 900L, 0)]
    [InlineData(new long[] { 500, 100, 200, 600 }, 450L, 4)]
    [InlineData(new long[] { 500, 100, 200, 600 }, 550L, 1)]
    public async Task Missing_and_wrong_times_count_the_same_in_both_places(long[] times, long lastSeen, int expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = times.Select((time, i) => At("c" + i, time, i == 0 ? [] : ["c" + (i - 1)])).Reverse().ToArray();
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        fixture.Bridge.SetLastSeen(fixture.Rig.Workspace, [new BranchActivityLastSeen(fixture.Rig.Ctx.RepositoryId, Rig.Sha("gone"), lastSeen)]);
        var page = fixture.Subscribe();
        await page.NextAsync();
        await fixture.SettleAsync();

        Assert.Equal(expected, await CountInTheBrowserAsync(fixture, Rig.Sha("gone"), lastSeen));
        Assert.Equal(expected, (await fixture.Subscribe().NextAsync()).Status.UnseenCommits);
    }

    [Fact]
    public async Task Repositories_that_all_went_on_are_counted_with_one_query()
    {
        var queries = new CommitQueries();
        await using var fixture = await Fixture.CreateAsync(options => options.AddInterceptors(queries));
        var seen = new List<BranchActivityLastSeen> { new(fixture.Rig.Ctx.RepositoryId, Rig.Sha("one"), 100) };
        fixture.Rig.WorkspaceCheckout.Commits = [At("two", 200, "one"), At("one", 100)];
        for (var i = 0; i < 4; i++)
        {
            var name = "more" + i;
            seen.Add(new((await fixture.Rig.AddRepositoryAsync(name)).RepositoryId, Rig.Sha("one"), 100));
            fixture.Rig.Checkout("test-ws", name).Commits = [At("three", 300, "two"), At("two", 200, "one"), At("one", 100)];
        }

        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        fixture.Bridge.SetLastSeen(fixture.Rig.Workspace, seen);
        queries.Clear();
        var update = await fixture.Subscribe().NextAsync();

        Assert.Equal(1 + 4 * 2, update.Status.UnseenCommits);
        Assert.Equal(1, queries.Count);
    }

    /// <summary>Not a number of its own: whether there is anything to show is in the rows that are read anyway.</summary>
    [Fact]
    public async Task Whether_there_are_commits_is_told_without_a_query_and_also_when_all_were_seen()
    {
        var queries = new CommitQueries();
        await using var fixture = await Fixture.CreateAsync(options => options.AddInterceptors(queries));
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        Assert.False((await fixture.Subscribe().NextAsync()).Status.HasCommits); // never read
        fixture.Rig.WorkspaceCheckout.Commits = [At("two", 200, "one"), At("one", 100)];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        fixture.Bridge.SetLastSeen(fixture.Rig.Workspace, [new BranchActivityLastSeen(fixture.Rig.Ctx.RepositoryId, Rig.Sha("two"), 200)]);
        await fixture.SettleAsync();
        queries.Clear();
        fixture.Bridge.Close();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);

        var status = (await fixture.Subscribe().NextAsync()).Status;

        Assert.True(status.HasCommits);
        Assert.Equal((0, 0), (status.UnseenCommits, queries.Count));
    }

    /// <summary>A page without the map asks. The reads are those of Activity, and nothing of Activity stays on for the page.</summary>
    [Fact]
    public async Task Histories_that_were_never_read_are_read_once_for_a_page_without_the_map()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [At("two", 200, "one"), At("one", 100)];
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        var page = fixture.Subscribe();
        await page.NextAsync();
        await fixture.SettleAsync();
        fixture.Bridge.ReadMissingHistories(fixture.Rig.Workspace);
        Assert.Empty(fixture.Cache.Refreshes); // no scan found the checkout yet

        await fixture.ScanAsync(0);
        await fixture.SettleAsync();
        fixture.Bridge.ReadMissingHistories(new WorkspaceFeatureContextId(fixture.Rig.Workspace.Value + 1));
        Assert.Empty(fixture.Cache.Refreshes);
        fixture.Bridge.ReadMissingHistories(fixture.Rig.Workspace);
        fixture.Bridge.ReadMissingHistories(fixture.Rig.Workspace);
        await fixture.AdvanceUntilAsync(() => page.TakeAll().Any(u => u.Status.HasCommits));

        fixture.Bridge.ReadMissingHistories(fixture.Rig.Workspace);
        Assert.Equal([(fixture.Rig.Workspace, fixture.Rig.Ctx.RepositoryId.ToString())], fixture.Cache.Refreshes);
        Assert.Empty(fixture.Cache.Calls);
    }

    [Fact]
    public async Task Last_seen_commits_of_another_context_are_ignored()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Rig.WorkspaceCheckout.Commits = [At("one", 100)];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        var page = fixture.Subscribe();
        fixture.Bridge.Open(fixture.WorkspaceId, fixture.Rig.Workspace);
        await page.NextAsync();
        await fixture.SettleAsync();

        fixture.Bridge.SetLastSeen(new WorkspaceFeatureContextId(fixture.Rig.Workspace.Value + 1), [new BranchActivityLastSeen(fixture.Rig.Ctx.RepositoryId, "", null)]);

        Assert.False(fixture.Bridge.IsReading);
        page.AssertNothingMore();
    }

    private static GitHistoryCommit At(string name, long time, params string[] parents)
    {
        var commit = Rig.Commit(name, parents);
        return new GitHistoryCommit
        {
            Sha = commit.Sha, Parents = commit.Parents, AuthorName = commit.AuthorName, AuthoredAt = commit.AuthoredAt,
            CommittedAt = time < 0 ? null : DateTimeOffset.FromUnixTimeSeconds(time), Subject = commit.Subject, Files = commit.Files,
        };
    }

    private static async Task<int> CountInTheBrowserAsync(Fixture fixture, string? sha, long? time)
    {
        using var scope = fixture.Rig.Ctx.CreateScope();
        var queries = scope.ServiceProvider.GetRequiredService<IWorkspaceBranchActivityQueries>();
        var manifest = (await queries.GetManifestAsync(fixture.WorkspaceId, fixture.Rig.Workspace)).Value!;
        Assert.Equal((1, 1), (manifest.PathPageCount, manifest.ChunkCount));
        var paths = (await queries.GetPathTableAsync(fixture.WorkspaceId, fixture.Rig.Workspace, manifest.ProjectionGeneration, 0)).Value!;
        var chunk = (await queries.GetEventChunkAsync(fixture.WorkspaceId, fixture.Rig.Workspace, manifest.ProjectionGeneration, 0)).Value!;
        var seen = sha is null ? [] : new[] { new { repositoryId = fixture.Rig.Ctx.RepositoryId, sha, time } };
        return (int)PlaybackScripts.Create()
            .Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-state.js")))
            .With("data", JsonSerializer.Serialize(new { manifest, pathPages = new[] { paths }, chunks = new[] { chunk } }, JsonSerializerOptions.Web))
            .With("seen", JsonSerializer.Serialize(seen))
            .Number("window.grayMoonActivity.state.unseenSteps({ lastSeen: seen }, gmModel(data)).length");
    }

    /// <summary>The handlers of bridges in the four singletons. Others listen there too.</summary>
    private static int SubscriptionsIn(Rig rig) =>
        new object[]
        {
            rig.Ctx.Resolve<IBranchHistoryNotifier>(), rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>(),
            rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>(), rig.Ctx.Resolve<WorkerConnectionTracker>(),
        }.Sum(source => source.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(f => typeof(Delegate).IsAssignableFrom(f.FieldType))
            .SelectMany(f => ((Delegate?)f.GetValue(source))?.GetInvocationList() ?? [])
            .Count(d => d.Target is BranchActivityBridge));

    private static (int, string, string?, int?) Facts(BranchActivityRepositoryStatus r) => (r.Id, r.State, r.Coverage, r.PendingCount);

    /// <summary>A component on its dispatcher: one thing at a time.</summary>
    private sealed class Page(Exception? failure = null, bool isDispatcherGone = false)
    {
        private readonly Channel<BranchActivityUpdate> _updates = Channel.CreateUnbounded<BranchActivityUpdate>();
        private readonly SemaphoreSlim _dispatcher = new(1);
        private int _waiting;

        public Fixture? Owner { get; init; }

        /// <summary>What the handler throws.</summary>
        public Exception? Failure { get; set; } = failure;

        /// <summary>What the handler waits for before it returns.</summary>
        public Task Gate { get; set; } = Task.CompletedTask;
        public IDisposable? Subscription { get; set; }
        public int Waiting => Volatile.Read(ref _waiting);

        public async Task InvokeAsync(Func<Task> work)
        {
            if (isDispatcherGone)
                throw Failure!;
            Interlocked.Increment(ref _waiting);
            await _dispatcher.WaitAsync();
            Interlocked.Decrement(ref _waiting);
            try
            {
                await work();
            }
            finally
            {
                _dispatcher.Release();
            }
        }

        public async Task OnUpdateAsync(BranchActivityUpdate update)
        {
            var gate = Gate;
            _updates.Writer.TryWrite(update);
            if (Failure is { } thrown)
                throw thrown;
            await gate;
        }

        /// <summary>Something else runs on the dispatcher.</summary>
        public void Hold() => Assert.True(_dispatcher.Wait(0));

        /// <summary>Lets everything that waits run, and returns after it.</summary>
        public async Task ReleaseAsync()
        {
            _dispatcher.Release();
            while (Waiting > 0)
                await Task.Yield();
            await _dispatcher.WaitAsync().WaitAsync(Patience);
            _dispatcher.Release();
        }

        public async Task<BranchActivityUpdate> NextAsync()
        {
            BranchActivityUpdate? update = null;
            await Owner!.AdvanceUntilAsync(() => _updates.Reader.TryRead(out update));
            return update!;
        }

        public List<BranchActivityUpdate> TakeAll()
        {
            var all = new List<BranchActivityUpdate>();
            while (_updates.Reader.TryRead(out var update))
                all.Add(update);
            return all;
        }

        public void AssertNothingMore() => Assert.Empty(TakeAll());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required Rig Rig { get; init; }
        public required CountingDatabase Database { get; init; }
        public required RecordingCache Cache { get; init; }
        public required BranchActivityBridge Bridge { get; init; }
        public int WorkspaceId => Rig.Ctx.WorkspaceId;
        public WorkerConnectionTracker Worker => Rig.Ctx.Resolve<WorkerConnectionTracker>();

        public static async Task<Fixture> CreateAsync(Action<DbContextOptionsBuilder>? configureDb = null)
        {
            var rig = await Rig.CreateAsync(configureDb: configureDb);
            var database = new CountingDatabase(rig.Ctx.Resolve<IDbContextFactory<AppDbContext>>());
            var cache = new RecordingCache(rig.Cache);
            return new Fixture
            {
                Rig = rig,
                Database = database,
                Cache = cache,
                Bridge = ActivatorUtilities.CreateInstance<BranchActivityBridge>(rig.Ctx.Resolve<IServiceProvider>(), (IDbContextFactory<AppDbContext>)database, (IBranchHistoryCache)cache),
            };
        }

        public Page Subscribe(bool fail = false)
        {
            var page = new Page(fail ? new InvalidOperationException("The page failed.") : null) { Owner = this };
            page.Subscription = Bridge.Subscribe(page.InvokeAsync, page.OnUpdateAsync);
            return page;
        }

        /// <summary>A scan with the number of paths, as the projection writes it.</summary>
        public async Task ScanAsync(int changed, WorkspaceFeatureContextId? context = null)
        {
            var contextId = context ?? Rig.Workspace;
            await Rig.ScanAsync(contextId, null, "feature/x", changedFiles: changed);
            await using (var db = await Rig.OpenDbAsync())
                await db.WorkspaceGitContextRepositoryStatuses.Where(s => s.WorkspaceFeatureContextId == contextId.Value).ExecuteUpdateAsync(s => s.SetProperty(r => r.PathCount, changed));
            Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(WorkspaceId, contextId.Value);
        }

        /// <summary>
        /// Lets the time to collect events pass, again and again, until something is so. The wait itself decides nothing. The limit counts turns too:
        /// time in which this process did not run is no answer.
        /// </summary>
        public async Task AdvanceUntilAsync(Func<bool> isSo)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
            for (var turns = 0; !isSo(); turns++)
            {
                Assert.True(turns < 1000 || DateTime.UtcNow < deadline, $"It did not happen. Reading: {Bridge.IsReading}, busy: {Bridge.IsBusy}, next timer: {Rig.Clock.NextTimerDelay}.");
                if (Bridge.IsReading && Rig.Clock.NextTimerDelay <= BranchActivityBridge.CollectTime)
                    Rig.Clock.Advance(BranchActivityBridge.CollectTime);
                await Task.Delay(1);
            }
        }

        public Task SettleAsync() => AdvanceUntilAsync(() => !Bridge.IsBusy);

        public async ValueTask DisposeAsync()
        {
            Bridge.Dispose();
            await Rig.DisposeAsync();
        }
    }

    private sealed class CountingDatabase(IDbContextFactory<AppDbContext> inner) : IDbContextFactory<AppDbContext>
    {
        private readonly ConcurrentQueue<Func<Task>> _next = new();
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);
        public AppDbContext CreateDbContext() => throw new NotSupportedException();

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            if (_next.TryDequeue(out var step))
                await step();
            return await inner.CreateDbContextAsync(CancellationToken.None);
        }

        public void StopFailing() => _next.Clear();

        public void FailNext() => _next.Enqueue(() => throw new InvalidOperationException("The database failed."));

        public (Task Started, Action Release) HoldNext()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _next.Enqueue(() =>
            {
                started.SetResult();
                return release.Task;
            });
            return (started.Task, release.SetResult);
        }
    }

    /// <summary>Something else can happen while a handler is added.</summary>
    private sealed class NotifierWithHook : IBranchHistoryNotifier
    {
        private Action<BranchHistoryChange>? _changed;

        public Action? OnAdd { get; set; }
        public int Handlers => _changed?.GetInvocationList().Length ?? 0;

        public event Action<BranchHistoryChange>? Changed
        {
            add
            {
                OnAdd?.Invoke();
                _changed += value;
            }
            remove => _changed -= value;
        }

        public void Publish(BranchHistoryChange change) => _changed?.Invoke(change);
    }

    /// <summary>Counts the queries on the commits.</summary>
    private sealed class CommitQueries : DbCommandInterceptor
    {
        // The services register the options twice, so each command comes twice.
        private readonly ConcurrentDictionary<DbCommand, byte> _commands = new(ReferenceEqualityComparer.Instance);

        public int Count => _commands.Count;
        public void Clear() => _commands.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && command.CommandText.Contains("\"WorkspaceGitContextCommits\""))
                _commands.TryAdd(command, 0);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RecordingCache(IBranchHistoryCache inner) : IBranchHistoryCache
    {
        public List<(WorkspaceFeatureContextId Context, string First)> Calls { get; } = [];
        public List<(WorkspaceFeatureContextId Context, string Repositories)> Refreshes { get; } = [];

        public bool WaitForEver { get; set; }
        public Exception? Failure { get; set; }

        /// <summary>What the next check does in place of its work.</summary>
        public Func<Task>? Next { get; set; }

        public bool HasUnstoredRead(BranchHistoryKey key) => inner.HasUnstoredRead(key);

        public event Action<int>? UnstoredReadsChanged
        {
            add => inner.UnstoredReadsChanged += value;
            remove => inner.UnstoredReadsChanged -= value;
        }

        public Task EnsureWatchedAsync(WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((contextId, string.Join(',', firstRepositoryIds ?? [])));
            if (Next is { } next)
            {
                Next = null;
                return next();
            }

            if (Failure is not null)
                return Task.FromException(Failure);
            return WaitForEver ? Task.Delay(Timeout.Infinite, cancellationToken) : inner.EnsureWatchedAsync(contextId, firstRepositoryIds, cancellationToken);
        }

        public Task RequestRefreshAsync(WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default)
        {
            Refreshes.Add((contextId, repositoryIds is null ? "all" : string.Join(',', repositoryIds)));
            return WaitForEver ? Task.Delay(Timeout.Infinite, cancellationToken) : inner.RequestRefreshAsync(contextId, repositoryIds, cancellationToken);
        }
    }
}
