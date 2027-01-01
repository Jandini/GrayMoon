using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Features;

/// <summary>The state row and the projects of a repository that is added: they are stored before it is a member, and a failure leaves it out.</summary>
public sealed partial class FeatureAdditionTests
{
    private const string ProjectScan = "RefreshRepositoryProjects";

    [Fact]
    public async Task A_repository_becomes_a_member_only_after_its_state_and_projects_are_stored()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        var duringScan = new List<(string, WorkspaceFeatureRepositoryState?, bool HasState, bool Paused, bool Barrier)>();
        fx.OnScan = async name => duringScan.Add((name, (await fx.RowAsync(Absent))?.State, await fx.StateAsync(Absent) is not null,
            fx.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().IsPaused(fx.ContextId.Value),
            fx.Ctx.Resolve<GrayMoon.App.Services.Features.FeatureFinalizationCoordinator>().IsFinalizing(fx.ContextId.Value)));

        var result = await fx.AddAsync([Absent]);

        Assert.True(result.Success, result.Repositories.SingleOrDefault()?.Message);
        Assert.False(result.IsRecomputeOwed);
        Assert.Equal(
            [(Absent, WorkspaceFeatureRepositoryState.Pending, false, true, true), (Member, WorkspaceFeatureRepositoryState.Pending, false, true, true)],
            duringScan.OrderBy(s => s.Item1, StringComparer.Ordinal));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Absent));
        Assert.All(fx.Sent(ProjectScan), a => Assert.Equal(
            (StorageRoot, Feature), (Text(a, "workspaceRoot"), Text(a, "workspaceName"))));
        Assert.Equal(1, (await fx.StateAsync(Absent))!.Projects);
        Assert.Equal(["Absent.Lib"], await fx.ProjectNamesAsync(Absent));
    }

    /// <summary>Each value of the main checkout differs from what a new worktree has, so a copied one shows.</summary>
    [Theory]
    [InlineData("branch")]
    [InlineData("tag")]
    [InlineData("read only")]
    public async Task The_state_of_a_new_member_is_that_of_its_worktree_and_not_of_the_main_checkout(string kind)
    {
        await using var fx = await Fixture.StartAsync();
        await using (var db = await fx.DbAsync())
        {
            await db.WorkspaceRepositories.Where(l => l.Repository!.RepositoryName == Absent).ExecuteUpdateAsync(s => s
                .SetProperty(l => l.IsReference, kind == "read only").SetProperty(l => l.HasNewerTag, true).SetProperty(l => l.GitVersion, "9.9.9")
                .SetProperty(l => l.OutgoingCommits, 5).SetProperty(l => l.IncomingCommits, 6).SetProperty(l => l.BranchHasUpstream, true)
                .SetProperty(l => l.DependencyLevel, 4).SetProperty(l => l.OutOfDateFileLines, 7).SetProperty(l => l.Projects, 8)
                .SetProperty(l => l.SyncStatus, RepoSyncStatus.Error));
        }
        fx.Parent = _ => kind == "branch"
            ? new { success = true, baseCommit = Sha, parentBranch = "main", parentOnOrigin = true }
            : new { success = true, baseCommit = Sha, detached = true, tag = kind == "tag" ? "v1" : null, sourceBranch = kind == "tag" ? null : "main" };
        var link = JsonSerializer.Serialize(await fx.LinkAsync(Absent));

        Assert.True((await fx.AddAsync([Absent])).Success);

        var state = (await fx.StateAsync(Absent))!;
        int? count = kind == "branch" ? 0 : null;
        Assert.Equal(
            (kind == "branch" ? Feature : null, kind == "tag" ? "v1" : null, Sha, kind == "tag" ? true : (bool?)null),
            (state.BranchName, state.CheckedOutTag, state.HeadCommit, state.HasNewerTag));
        Assert.Equal((null, true, RepoSyncStatus.InSync), (state.GitVersion, state.GitVersionPending, state.SyncStatus));
        Assert.Equal(
            (count, null, count, count, kind == "branch" ? false : (bool?)null),
            (state.OutgoingCommits, state.IncomingCommits, state.DefaultBranchBehindCommits, state.DefaultBranchAheadCommits, state.BranchHasUpstream));
        Assert.Equal(
            (null, null, null, null, null),
            (state.OutOfDateFileLines, state.OutOfDateFileRepos, state.TotalFileConfigRepos, state.TotalFileLines, state.Projects));
        Assert.Null(state.DependencyLevel);
        Assert.Equal(link, JsonSerializer.Serialize(await fx.LinkAsync(Absent)));
    }

    /// <summary>A repository without a known default branch still needs a sync, and so does the Feature that has it.</summary>
    [Theory]
    [InlineData("main", true)]
    [InlineData(null, false)]
    public async Task The_Feature_is_in_sync_when_each_member_is(string? defaultBranch, bool isInSync)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetMemberStateAsync();
        await using (var db = await fx.DbAsync())
        {
            await db.WorkspaceRepositoryContextStates.ExecuteUpdateAsync(s => s.SetProperty(r => r.SyncStatus, RepoSyncStatus.InSync));
            await db.WorkspaceRepositories.Where(l => l.Repository!.RepositoryName == Absent).ExecuteUpdateAsync(s => s.SetProperty(l => l.DefaultBranchName, defaultBranch));
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == fx.ContextId.Value).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsInSync, !isInSync));
        }

        Assert.True((await fx.AddAsync([Absent])).Success);

        await using var read = await fx.DbAsync();
        Assert.Equal(isInSync, (await read.WorkspaceFeatureContexts.SingleAsync(c => c.WorkspaceFeatureContextId == fx.ContextId.Value)).IsInSync);
    }

    [Fact]
    public async Task An_addition_changes_only_the_projects_and_the_graph_of_a_member()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetMemberStateAsync();
        var rowBefore = await fx.FeatureRowJsonAsync(Member);
        var before = (await fx.StateAsync(Member))!;
        fx.Projects[Member] = [Project("Member.App"), Project("Member.Tests")];

        Assert.True((await fx.AddAsync([Absent])).Success);

        var after = (await fx.StateAsync(Member))!;
        Assert.Equal(2, after.Projects);
        Assert.Equal(rowBefore, await fx.FeatureRowJsonAsync(Member));
        foreach (var s in new[] { before, after })
        {
            s.Projects = null;
            s.RepositoryType = null;
            s.DependencyLevel = null;
            s.Dependencies = null;
            s.UnmatchedDeps = null;
        }
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
    }

    /// <summary>The edge was not stored while the producer was absent, and a reference made inside the Feature is on no main checkout.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_member_that_references_the_new_repository_is_above_it(bool isReferencedBeforeTheFeature)
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        if (isReferencedBeforeTheFeature)
        {
            var special = await fx.SpecialContextIdAsync();
            await fx.StoreProjectsAsync(special, (Member, "Member.App"), (Absent, "Absent.Lib"));
            await fx.StoreEdgeAsync(special, "Member.App", "Absent.Lib");
        }
        fx.Projects[Member] = [Project("Member.App", "Absent.Lib")];

        Assert.True((await fx.AddAsync([Absent])).Success);

        Assert.Equal([("Member.App", "Absent.Lib")], await fx.EdgesAsync());
        Assert.True((await fx.StateAsync(Member))!.DependencyLevel > (await fx.StateAsync(Absent))!.DependencyLevel);
        Assert.Equal((1, 0), ((await fx.StateAsync(Member))!.Dependencies, (await fx.StateAsync(Absent))!.Dependencies ?? 0));
    }

    [Fact]
    public async Task A_new_repository_that_references_a_member_and_another_new_one_is_above_both()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        fx.Projects[Absent] = [Project("Absent.Lib", "Member.App", "Other.Lib")];

        Assert.True((await fx.AddAsync([Absent, Other])).Success);

        Assert.Equal([("Absent.Lib", "Member.App"), ("Absent.Lib", "Other.Lib")], await fx.EdgesAsync());
        Assert.True((await fx.StateAsync(Absent))!.DependencyLevel > (await fx.StateAsync(Other))!.DependencyLevel);
    }

    public static TheoryData<string, bool> Failures()
    {
        var data = new TheoryData<string, bool>();
        foreach (var failure in new[] { "scan of the new one", "no answer about its projects", "scan of a member", "store", "state row" })
        {
            data.Add(failure, false);
            data.Add(failure, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task What_cannot_be_read_or_stored_leaves_the_repository_out_until_the_same_call_or_Repair_finishes_it(string failure, bool isRepair)
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetMemberStateAsync();
        await fx.StoreProjectsAsync(fx.ContextId.Value, (Member, "Member.Kept"));
        fx.Projects[Member] = [Project("Member.App", "Absent.Lib")];
        const string trigger = "CREATE TRIGGER fails BEFORE INSERT ON {0} BEGIN SELECT RAISE(ABORT, 'The disk is full.'); END";
        switch (failure)
        {
            case "store": await fx.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, trigger, "ProjectDependencies")); break;
            case "state row": await fx.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, trigger, "WorkspaceRepositoryContextStates")); break;
            case "no answer about its projects": fx.Scan = _ => new WorkerCommandResponse(true, new { projects = (object[]?)null }, null); break;
            default:
                var works = fx.Scan;
                fx.Scan = name => name == (failure == "scan of a member" ? Member : Absent) ? new WorkerCommandResponse(false, null, "Access denied.") : works(name);
                break;
        }

        var failed = Assert.Single((await fx.AddAsync([Absent])).Repositories);

        // The same call fails again until a person has made the member readable.
        Assert.Equal(
            failure == "scan of a member"
                ? (FeatureAdditionStatus.Failed, "MemberNotReadable", "AskUser")
                : (FeatureAdditionStatus.Failed, "ProjectionFailed", "RetrySameCall"),
            (failed.Status, failed.Reason, failed.NextAction));
        Assert.Contains(failure switch { "scan of a member" => Member, "store" or "state row" => "The disk is full.", _ => Absent }, failed.Message, StringComparison.Ordinal);
        Assert.Equal(failure == "store", await fx.StateAsync(Absent) is not null);
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, failed.Message), await fx.RowAsync(Absent));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
        Assert.Empty(await fx.ProjectNamesAsync(Absent));
        Assert.Equal(["Member.Kept"], await fx.ProjectNamesAsync(Member));
        Assert.Empty(await fx.EdgesAsync());

        // What the Checkout sync of the worktree stored meanwhile is newer than the seed, and stays.
        await using (var db = await fx.DbAsync())
        {
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceRepository!.Repository!.RepositoryName == Absent)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.GitVersion, "1.2.3").SetProperty(r => r.GitVersionPending, false).SetProperty(r => r.HeadCommit, "moved"));
        }
        await fx.SqlAsync("DROP TRIGGER IF EXISTS fails");
        fx.ScanTheProjects();
        if (isRepair)
        {
            var repaired = await fx.RepairAsync();
            Assert.True(repaired.Success, repaired.Error);
            Assert.Empty(repaired.StillAdmitting);
        }
        else
        {
            Assert.True((await fx.AddAsync([Absent])).Success);
        }

        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Absent));
        Assert.Equal([("Member.App", "Absent.Lib")], await fx.EdgesAsync());
        if (failure == "store")
            Assert.Equal(("1.2.3", "moved"), ((await fx.StateAsync(Absent))!.GitVersion, (await fx.StateAsync(Absent))!.HeadCommit));
    }

    [Fact]
    public async Task One_new_repository_that_cannot_be_read_does_not_keep_the_other_out()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        var works = fx.Scan;
        fx.Scan = name => name == Absent ? new WorkerCommandResponse(false, null, "Access denied.") : works(name);

        var result = await fx.AddAsync([Absent, Other]);

        Assert.Equal([FeatureAdditionStatus.Failed, FeatureAdditionStatus.Succeeded], result.Repositories.Select(r => r.Status));
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, $"The projects of '{Absent}' could not be read. Access denied."), await fx.RowAsync(Absent));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Other));
        Assert.Equal(["Other.Lib"], await fx.ProjectNamesAsync(Other));
    }

    [Fact]
    public async Task When_only_the_levels_cannot_be_written_the_repository_is_a_member_and_the_recompute_is_owed()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SqlAsync("CREATE TRIGGER fails BEFORE UPDATE OF DependencyLevel ON WorkspaceRepositoryContextStates BEGIN SELECT RAISE(ABORT, 'The disk is full.'); END");

        var result = await fx.AddAsync([Absent]);

        Assert.True(result.Success);
        Assert.True(result.IsRecomputeOwed);
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Absent));
        Assert.True(fx.Ctx.Resolve<SyncRecomputeCoalescer>().TakeOwed($"{fx.Ctx.WorkspaceId}:{fx.ContextId.Value}"));
    }

    [Fact]
    public async Task An_abort_during_the_scan_keeps_the_intent_with_the_reason()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        using var abort = new CancellationTokenSource();
        fx.Scan = _ =>
        {
            abort.Cancel();
            throw new OperationCanceledException(abort.Token);
        };

        var stopped = Assert.Single((await fx.AddAsync([Absent], abort.Token)).Repositories);

        Assert.Equal((FeatureAdditionStatus.Failed, "RetrySameCall"), (stopped.Status, stopped.NextAction));
        Assert.Contains("stopped", stopped.Message, StringComparison.Ordinal);
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, stopped.Message), await fx.RowAsync(Absent));
    }

    /// <summary>Its worktree is there again, but nothing says what is in it: the Feature is not whole.</summary>
    [Fact]
    public async Task A_member_whose_projects_cannot_be_read_in_Repair_still_needs_repair()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        fx.Scan = name => name == Other ? new WorkerCommandResponse(false, null, "Access denied.") : new WorkerCommandResponse(true, new { projects = fx.Projects[name] }, null);

        var failed = await fx.RepairAsync();

        Assert.False(failed.Success);
        Assert.Contains("Access denied.", failed.Error, StringComparison.Ordinal);
        Assert.Equal(FeatureRepositoryOperationOutcome.Failed, failed.Repositories.Single(r => r.RepositoryName == Other).Outcome);
        Assert.Equal((WorkspaceFeatureRepositoryState.NeedsRepair, failed.Error), await fx.RowAsync(Other));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, (await fx.FeatureAsync()).LifecycleState);

        fx.ScanTheProjects();
        var paused = false;
        fx.OnScan = _ =>
        {
            paused = fx.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().IsPaused(fx.ContextId.Value);
            return Task.CompletedTask;
        };
        var repaired = await fx.RepairAsync();

        Assert.True(repaired.Success, repaired.Error);
        // The scan at the end of the pause takes the members: it must see this one.
        Assert.True(paused);
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Other));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
        Assert.Equal(["Other.Lib"], await fx.ProjectNamesAsync(Other));
    }

    [Fact]
    public async Task Repair_of_a_whole_Feature_reads_no_projects_and_writes_no_state()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetMemberStateAsync();
        var before = JsonSerializer.Serialize(await fx.StateAsync(Member));

        Assert.True((await fx.RepairAsync()).Success);

        Assert.Empty(fx.Sent(ProjectScan));
        Assert.Equal(before, JsonSerializer.Serialize(await fx.StateAsync(Member)));
        Assert.Null(await fx.StateAsync(Absent));
    }

    /// <summary>What a creation left that failed after its worktrees: a member without a state row, or a Feature without its edges.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_reads_the_projects_when_a_member_has_no_state_or_the_Feature_needs_repair(bool hasState)
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.Ready);
        if (hasState)
        {
            await fx.SetMemberStateAsync();
            await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        }
        fx.Projects[Member] = [Project("Member.App", "Other.Lib")];

        var repaired = await fx.RepairAsync();

        Assert.True(repaired.Success, repaired.Error);
        Assert.Equal([("Member.App", "Other.Lib")], await fx.EdgesAsync());
        Assert.Equal(hasState ? "4.5.6" : null, (await fx.StateAsync(Member))!.GitVersion);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
    }

    /// <summary>A person can have committed in it since: its base commit and "nothing to push" would be guesses.</summary>
    [Theory]
    [InlineData("a member without a state")]
    [InlineData("a member whose worktree is made again")]
    [InlineData("a new one whose worktree was there")]
    public async Task What_this_call_did_not_create_is_unknown_until_it_is_read(string what)
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetMemberStateAsync();
        await fx.SetRowAsync(Other, what switch
        {
            "a member without a state" => WorkspaceFeatureRepositoryState.Ready,
            "a member whose worktree is made again" => WorkspaceFeatureRepositoryState.NeedsRepair,
            _ => WorkspaceFeatureRepositoryState.Pending,
        });
        fx.WorktreeExisted = what == "a new one whose worktree was there";

        var repaired = await fx.RepairAsync();

        Assert.True(repaired.Success, repaired.Error);
        Assert.Empty(repaired.StillAdmitting);
        var state = (await fx.StateAsync(Other))!;
        Assert.Equal((null, null, null, true, RepoSyncStatus.NeedsSync), (state.BranchName, state.HeadCommit, state.GitVersion, state.GitVersionPending, state.SyncStatus));
        Assert.Equal((null, null, null, null), (state.OutgoingCommits, state.DefaultBranchBehindCommits, state.DefaultBranchAheadCommits, state.BranchHasUpstream));
        Assert.Equal(1, state.Projects);
        Assert.Equal([(fx.ContextId.Value, (await fx.LinkAsync(Other)).RepositoryId)], fx.Ctx.Resolve<RecordingStateReconciler>().Requests);
    }

    [Fact]
    public async Task What_this_call_created_is_known_and_not_read_again()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetMemberStateAsync();

        Assert.True((await fx.AddAsync([Absent])).Success);

        Assert.Equal((Feature, Sha, 0), ((await fx.StateAsync(Absent))!.BranchName, (await fx.StateAsync(Absent))!.HeadCommit, (await fx.StateAsync(Absent))!.OutgoingCommits));
        Assert.Empty(fx.Ctx.Resolve<RecordingStateReconciler>().Requests);
    }

    /// <summary>Its worktree is complete and its row is Ready, so nothing of the Feature is lost.</summary>
    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.Ready)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair)]
    public async Task A_member_that_cannot_be_read_is_reported_and_leaves_the_lifecycle_as_it_was(WorkspaceFeatureLifecycleState lifecycle)
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetLifecycleAsync(lifecycle);
        var before = JsonSerializer.Serialize((await fx.FeatureAsync()) is { } f ? new { f.LifecycleState, f.LastError } : null);
        fx.Scan = _ => new WorkerCommandResponse(false, null, "Access denied.");

        var result = await fx.RepairAsync();

        Assert.False(result.Success);
        Assert.Contains(Member, result.Error, StringComparison.Ordinal);
        Assert.Contains("Access denied.", result.Error, StringComparison.Ordinal);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, (await fx.RowAsync(Member))!.Value.State);
        Assert.Equal(before, JsonSerializer.Serialize((await fx.FeatureAsync()) is { } a ? new { a.LifecycleState, a.LastError } : null));
    }

    /// <summary>The Worker parses that many files of one repository at once, so the two limits multiply.</summary>
    [Theory]
    [InlineData(1, 2, 2)]
    [InlineData(2, 3, 1)]
    public async Task The_scans_together_stay_within_the_parallel_limit(int added, int atOnce, int filesEach)
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        var running = 0;
        var most = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.OnScan = async _ =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            if (now == atOnce)
                all.SetResult();
            await all.Task;
            Interlocked.Decrement(ref running);
        };

        Assert.True((await fx.AddAsync(added == 1 ? [Absent] : [Absent, Other])).Success);

        // The limit of the test context is 4.
        Assert.Equal(atOnce, most);
        Assert.All(fx.Sent(ProjectScan), a => Assert.Equal(filesEach, a.GetProperty("maxParallelOperations").GetInt32()));

        static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
            {
            }
        }
    }

    [Fact]
    public async Task A_creation_stores_no_state_and_no_projects_for_a_chosen_repository_that_failed()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.RespondToHeadsAsync([Member, Other], collisions: []);
        await fx.StoreProjectsAsync(await fx.SpecialContextIdAsync(), (Member, "Member.App"), (Absent, "Absent.Lib"), (Other, "Other.Lib"));
        fx.Worktree = path => path.EndsWith(Other, StringComparison.Ordinal) ? "The disk is full." : null;

        var created = (await fx.CreateAsync("scoped", [Member, Other])).ContextId!.Value;

        await using var db = await fx.DbAsync();
        Assert.Equal([Member], await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == created.Value)
            .Select(s => s.WorkspaceRepository!.Repository!.RepositoryName).ToListAsync());
        Assert.Equal(["Member.App"], await db.WorkspaceProjects.Where(p => p.WorkspaceFeatureContextId == created.Value).Select(p => p.ProjectName).ToListAsync());
    }

    /// <summary>The Checkout sync of a worktree can store projects while its repository is still being added.</summary>
    [Fact]
    public async Task The_Projects_page_lists_the_projects_of_members_only()
    {
        await using var fx = await Fixture.StartWithProjectsAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        await fx.StoreProjectsAsync(fx.ContextId.Value, (Member, "Member.App"), (Absent, "Absent.Lib"));
        var query = new WorkspaceProjectListQueryService(fx.Ctx.Resolve<IDbContextFactory<AppDbContext>>());

        var page = await query.GetPageAsync(new WorkspaceProjectListRequest(fx.Ctx.WorkspaceId, null, 50, null, fx.ContextId.Value));

        Assert.Equal(["Member.App"], page.Items.Select(p => p.ProjectName));
        Assert.Equal(1, await query.CountAsync(new WorkspaceProjectListFilter(fx.Ctx.WorkspaceId, null, fx.ContextId.Value)));
    }

    /// <summary>A package project with the references it has, as the Worker reports it.</summary>
    private static object Project(string name, params string[] references) => new
    {
        name,
        projectType = (int)ProjectType.Package,
        projectPath = $"{name}/{name}.csproj",
        targetFramework = "net10.0",
        packageId = name,
        packageReferences = references.Select(r => new { name = r, version = "1.0.0" }).ToArray(),
    };

    private sealed partial class Fixture
    {
        /// <summary>What <see cref="ScanTheProjects"/> answers per repository name.</summary>
        public Dictionary<string, object[]> Projects { get; } = new(StringComparer.Ordinal)
        {
            [Member] = [Project("Member.App")],
            [Absent] = [Project("Absent.Lib")],
            [Other] = [Project("Other.Lib")],
        };

        /// <summary>Runs while the scan of a repository is asked for.</summary>
        public Func<string, Task>? OnScan { get; set; }

        /// <summary>As <see cref="StartAsync"/>, in a Workspace that finds .NET projects.</summary>
        public static async Task<Fixture> StartWithProjectsAsync()
        {
            var fixture = await StartAsync();
            await fixture.Ctx.UseDotNetDependencyProfileAsync();
            fixture.ScanTheProjects();
            fixture.Ctx.WorkerBridge.RespondAsync(ProjectScan, async (args, _) =>
            {
                var name = Text(JsonSerializer.SerializeToElement(args), "repositoryName")!;
                if (fixture.OnScan is { } onScan)
                    await onScan(name);
                return fixture.Scan(name);
            });
            return fixture;
        }

        public void ScanTheProjects() => Scan = name => new WorkerCommandResponse(true, new { projects = Projects[name] }, null);

        public async Task SqlAsync(string sql)
        {
            await using var db = await DbAsync();
            await db.Database.ExecuteSqlRawAsync(sql);
        }

        public async Task<WorkspaceRepositoryContextState?> StateAsync(string name)
        {
            await using var db = await DbAsync();
            return await db.WorkspaceRepositoryContextStates.AsNoTracking().SingleOrDefaultAsync(
                s => s.WorkspaceFeatureContextId == ContextId.Value && s.WorkspaceRepository!.Repository!.RepositoryName == name);
        }

        /// <summary>Gives the member a state of its own, which differs from the main checkout and from a new worktree.</summary>
        public async Task SetMemberStateAsync()
        {
            var link = await LinkAsync(Member);
            await using var db = await DbAsync();
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = ContextId.Value,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                BranchName = "renamed",
                HeadCommit = new string('c', 40),
                GitVersion = "4.5.6",
                GitVersionPending = false,
                OutgoingCommits = 3,
                IncomingCommits = 2,
                DefaultBranchBehindCommits = 5,
                DefaultBranchAheadCommits = 6,
                BranchHasUpstream = true,
                OutOfDateFileLines = 9,
                SyncStatus = RepoSyncStatus.NeedsSync,
            });
            await db.SaveChangesAsync();
        }

        public async Task<string> FeatureRowJsonAsync(string name)
        {
            await using var db = await DbAsync();
            return JsonSerializer.Serialize(await db.WorkspaceFeatureRepositories.AsNoTracking()
                .SingleAsync(r => r.WorkspaceFeatureContextId == ContextId.Value && r.WorkspaceRepository!.Repository!.RepositoryName == name));
        }

        public async Task<int> SpecialContextIdAsync()
        {
            await using var db = await DbAsync();
            return await db.WorkspaceFeatureContexts.Where(c => c.Kind == WorkspaceFeatureContextKind.Workspace).Select(c => c.WorkspaceFeatureContextId).SingleAsync();
        }

        public async Task StoreProjectsAsync(int contextId, params (string Repository, string Name)[] projects)
        {
            await using var db = await DbAsync();
            foreach (var (repository, name) in projects)
            {
                var project = new WorkspaceProject
                {
                    WorkspaceId = Ctx.WorkspaceId,
                    WorkspaceFeatureContextId = contextId,
                    RepositoryId = await db.Repositories.Where(r => r.RepositoryName == repository).Select(r => r.RepositoryId).SingleAsync(),
                    ProjectName = name,
                    ProjectType = ProjectType.Package,
                    ProjectFilePath = $"{name}/{name}.csproj",
                    TargetFramework = "net10.0",
                    PackageId = name,
                };
                project.RefreshIdentityKey();
                db.WorkspaceProjects.Add(project);
            }
            await db.SaveChangesAsync();
        }

        public async Task StoreEdgeAsync(int contextId, string dependent, string referenced)
        {
            await using var db = await DbAsync();
            var ids = await db.WorkspaceProjects.Where(p => p.WorkspaceFeatureContextId == contextId).ToDictionaryAsync(p => p.ProjectName, p => p.ProjectId);
            db.ProjectDependencies.Add(new ProjectDependency { DependentProjectId = ids[dependent], ReferencedProjectId = ids[referenced], Version = "1.0.0" });
            await db.SaveChangesAsync();
        }

        public async Task<List<string>> ProjectNamesAsync(string repository)
        {
            await using var db = await DbAsync();
            return await db.WorkspaceProjects.Where(p => p.WorkspaceFeatureContextId == ContextId.Value && p.Repository!.RepositoryName == repository)
                .Select(p => p.ProjectName).OrderBy(n => n).ToListAsync();
        }

        /// <summary>The edges of the Feature.</summary>
        public async Task<List<(string, string)>> EdgesAsync()
        {
            await using var db = await DbAsync();
            return [.. (await db.ProjectDependencies.Where(d => d.DependentProject!.WorkspaceFeatureContextId == ContextId.Value)
                .Select(d => new { From = d.DependentProject!.ProjectName, To = d.ReferencedProject!.ProjectName }).ToListAsync())
                .Select(e => (e.From, e.To)).Order()];
        }
    }
}
