using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.BranchHistory.Rig;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>What one read asks, and what its answer does to the stored history.</summary>
public sealed class BranchHistoryReadTests
{
    private static async Task<Rig> OpenedAsync()
    {
        var rig = await CreateAsync();
        rig.WorkspaceCheckout.Commits = [Commit("b", "a"), Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);
        return rig;
    }

    [Fact]
    public async Task The_first_read_stores_the_commits_the_files_and_what_describes_them()
    {
        await using var rig = await OpenedAsync();

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Ready, GitHistoryCoverage.Complete, GitHistoryRangePolicy.ParentBranch, 1L), (row.State, row.Coverage, row.RangePolicy, row.Generation));
        Assert.Equal(("feature/x", Sha("b"), Sha("base"), 2, 2), (row.BranchName, row.TipSha, row.AnchorSha, row.SpineCount, row.CommitCount));
        Assert.Equal(("refs/remotes/origin/main", GitHistoryParentSource.DetectedDefault), (row.ParentRef, row.ParentSource));
        var commits = await rig.CommitsAsync(rig.Workspace);
        Assert.Equal([("a", 1, 1), ("b", 2, 2)], commits.Select(c => (c.Subject, c.Ordinal, c.SpineIndex!.Value)));
        Assert.Equal((Sha("base"), "Ada", new DateTime(2026, 12, 1, 9, 0, 0)), (commits[0].ParentShas, commits[0].AuthorName, commits[0].CommittedAtUtc!.Value));
        var file = Assert.Single(commits[0].Files);
        Assert.Equal((0, GitChangeKind.Added, "src/a.cs", "100644", Sha("blob src/a.cs")), (file.Seq, file.Kind, file.Path, file.NewMode, file.NewBlob));
        // Loading, then the history.
        Assert.Equal([0L, 1L], rig.Changes.Select(c => c.Generation));
        Assert.All(rig.Changes, c => Assert.Equal((rig.Ctx.WorkspaceId, rig.Workspace.Value, rig.Ctx.RepositoryId), (c.WorkspaceId, c.ContextId, c.RepositoryId)));
    }

    [Fact]
    public async Task Two_contexts_of_one_repository_keep_their_own_histories()
    {
        await using var rig = await OpenedAsync();
        var feature = await rig.AddFeatureAsync("feat");
        rig.Checkout("feat").Branch = "feat";
        rig.Checkout("feat").Commits = [Commit("f", "b"), Commit("b", "a")];
        await rig.OpenAsync(feature);

        // The same commit id is in both; a rewrite of one leaves the other alone.
        rig.Checkout("feat").Commits = [Commit("g", "a")];
        await rig.OpenAsync(feature);

        Assert.Equal(["g"], await rig.SubjectsAsync(feature));
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));
        Assert.All(await rig.CommitsAsync(rig.Workspace), c => Assert.Single(c.Files));
        Assert.Equal((2L, 1L), ((await rig.RowAsync(feature)).Generation, (await rig.RowAsync(rig.Workspace)).Generation));
    }

    // ---------------------------------------------------------------- nothing is lost

    public static TheoryData<string> BadAnswers => ["failed", "error answer", "timeout", "exception", "no history", "no commits", "unexplained none", "other key", "tip missing", "same commit twice", "unknown shape"];

    [Theory]
    [MemberData(nameof(BadAnswers))]
    public async Task A_read_that_fails_or_answers_with_nothing_leaves_the_stored_history_alone(string kind)
    {
        await using var rig = await OpenedAsync();
        var before = await rig.CommitsAsync(rig.Workspace);
        var checkout = rig.WorkspaceCheckout;
        checkout.Commits = [Commit("c", "b"), .. checkout.Commits];
        checkout.Override = (request, _) => kind switch
        {
            "failed" => Task.FromResult<object>(new { success = false, errorMessage = "Git said no." }),
            "error answer" => Task.FromResult<object>(new WorkerCommandResponse(false, null, "Git said no.")),
            // What the bridge gives its caller when the Worker says nothing for too long.
            "timeout" => Task.FromResult<object>(new WorkerCommandResponse(false, null, "Worker command timed out: no response or output for 90s.")),
            "exception" => Task.FromException<object>(new InvalidOperationException(@"C:\secret\path")),
            "no history" => Task.FromResult<object>(Success(null)),
            "no commits" => Task.FromResult<object>(checkout.Answer(request) with { Commits = [] }),
            "unexplained none" => Task.FromResult<object>(checkout.Answer(request) with { Commits = [], RangePolicy = GitHistoryRangePolicy.None }),
            "other key" => Task.FromResult<object>(checkout.Answer(request) with { Commits = [], NotModified = true }),
            "tip missing" => Task.FromResult<object>(checkout.Answer(request) with { Commits = [Commit("b", "a")] }),
            "same commit twice" => Task.FromResult<object>(checkout.Answer(request) with { Commits = [Commit("c", "b"), Commit("b", "a"), Commit("c", "b")] }),
            _ => Task.FromResult<object>(new { hello = 1 }),
        };

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Failed, 1L, Sha("b"), 2), (row.State, row.Generation, row.TipSha, row.CommitCount));
        Assert.False(string.IsNullOrWhiteSpace(row.LastError));
        Assert.DoesNotContain("secret", row.LastError);
        Assert.Equal(before.Select(c => (c.Id, c.Subject, c.Files.Single().Id)), (await rig.CommitsAsync(rig.Workspace)).Select(c => (c.Id, c.Subject, c.Files.Single().Id)));

        // The next read that works clears the failure.
        checkout.Override = null;
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Ready, null, 2L), (row.State, row.LastError, row.Generation));
        Assert.Equal(["a", "b", "c"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Fact]
    public async Task A_checkout_that_is_not_there_keeps_the_history_and_says_why()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Unavailable;
        rig.WorkspaceCheckout.Reason = "Branch Activity needs Git 2.31 or newer.";
        await rig.OpenAsync(rig.Workspace);

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Stale, GitHistoryCoverage.Unavailable, "Branch Activity needs Git 2.31 or newer.", 1L), (row.State, row.Coverage, row.Reason, row.Generation));
        Assert.Equal((GitHistoryRangePolicy.ParentBranch, Sha("b")), (row.RangePolicy, row.TipSha));
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Fact]
    public async Task One_repository_that_fails_does_not_touch_the_others()
    {
        await using var rig = await CreateAsync();
        await using (var db = await rig.OpenDbAsync())
        {
            var connectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync();
            var second = new Repository { ConnectorId = connectorId, RepositoryName = "second", OrgName = "acme", CloneUrl = "https://example/second.git" };
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = rig.Ctx.WorkspaceId, Repository = second });
            await db.SaveChangesAsync();
        }

        rig.WorkspaceCheckout.Override = (_, _) => Task.FromResult<object>(new WorkerCommandResponse(false, null, "Git said no."));
        rig.Checkout("test-ws", "second").Commits = [Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);

        await using var read = await rig.OpenDbAsync();
        Assert.Equal(
            [("graymoon-api", BranchHistoryState.Failed), ("second", BranchHistoryState.Ready)],
            (await read.WorkspaceGitContextBranchHistories.Select(h => new { h.WorkspaceRepository!.Repository!.RepositoryName, h.State }).ToListAsync()).Select(r => (r.RepositoryName, r.State)).Order());
    }

    // ---------------------------------------------------------------- a new answer

    [Fact]
    public async Task A_rewrite_keeps_the_rows_of_commits_that_stayed_and_deletes_the_others_with_their_files()
    {
        await using var rig = await CreateAsync();
        rig.WorkspaceCheckout.Commits = [Commit("d", "c"), Commit("c", "b"), Commit("b", "a"), Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);
        var before = (await rig.CommitsAsync(rig.Workspace)).ToDictionary(c => c.Subject);

        // "a" is in the parent now, "c" and "d" were rewritten.
        rig.WorkspaceCheckout.Commits = [Commit("e", "c2"), Commit("c2", "b"), Commit("b", "a")];
        rig.WorkspaceCheckout.Excluded = [Sha("a")];
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();

        var after = await rig.CommitsAsync(rig.Workspace);
        Assert.Equal([("b", 1, 1), ("c2", 2, 2), ("e", 3, 3)], after.Select(c => (c.Subject, c.Ordinal, c.SpineIndex!.Value)));
        Assert.Equal((before["b"].Id, before["b"].Files[0].Id), (after[0].Id, after[0].Files[0].Id));
        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((2L, Sha("a"), Sha("a"), 3, 3), (row.Generation, row.AnchorSha, row.ExcludedShas, row.SpineCount, row.CommitCount));
        await using var db = await rig.OpenDbAsync();
        Assert.Equal(3, await db.WorkspaceGitContextCommitFiles.CountAsync());
    }

    [Fact]
    public async Task An_explained_answer_without_commits_empties_the_history()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Head = Sha("b");
        rig.WorkspaceCheckout.Commits = [];
        rig.WorkspaceCheckout.Policy = GitHistoryRangePolicy.None;
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.InParent;
        rig.WorkspaceCheckout.Reason = "All commits of this branch are in main.";
        await rig.OpenAsync(rig.Workspace);

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Ready, GitHistoryCoverage.InParent, 2L, 0, Sha("b")), (row.State, row.Coverage, row.Generation, row.CommitCount, row.AnchorSha));
        await using var db = await rig.OpenDbAsync();
        Assert.Equal(0, await db.WorkspaceGitContextCommitFiles.CountAsync());
    }

    [Fact]
    public async Task The_same_range_changes_nothing_but_its_new_branch_name_and_reason_are_stored()
    {
        await using var rig = await OpenedAsync();
        var storedAt = rig.Clock.GetUtcNow().UtcDateTime;
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Changes.Clear();
        await rig.OpenAsync(rig.Workspace);

        var same = await rig.RowAsync(rig.Workspace);
        Assert.Equal((1L, storedAt), (same.Generation, same.RefreshedAtUtc));
        Assert.Equal(same.RangeKey, rig.WorkspaceCheckout.Requests[^1].KnownRangeKey);
        Assert.Empty(rig.Changes);

        rig.WorkspaceCheckout.Branch = "renamed";
        rig.WorkspaceCheckout.Reason = "The parent of this branch is not known.";
        await rig.OpenAsync(rig.Workspace);

        var renamed = await rig.RowAsync(rig.Workspace);
        Assert.Equal(("renamed", "The parent of this branch is not known.", 2L, 2, 2, Sha("base")), (renamed.BranchName, renamed.Reason, renamed.Generation, renamed.CommitCount, renamed.SpineCount, renamed.AnchorSha));
        Assert.Equal(rig.Clock.GetUtcNow().UtcDateTime, renamed.RefreshedAtUtc);
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));
        Assert.Equal(2L, Assert.Single(rig.Changes).Generation);
    }

    [Fact]
    public async Task A_deeper_fetch_gives_a_boundary_commit_its_parents_and_files()
    {
        await using var rig = await CreateAsync();
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Shallow;
        rig.WorkspaceCheckout.Boundary = [Sha("a")];
        rig.WorkspaceCheckout.Commits = [Commit("b", "a"), Commit("a") with { Files = [] }];
        await rig.OpenAsync(rig.Workspace);
        Assert.Equal(0, (await rig.CommitsAsync(rig.Workspace))[0].SpineIndex);

        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Complete;
        rig.WorkspaceCheckout.Boundary = [];
        rig.WorkspaceCheckout.Commits = [Commit("b", "a"), Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);

        var commit = (await rig.CommitsAsync(rig.Workspace))[0];
        Assert.Equal((Sha("base"), 1, 1, BranchHistoryCommitFlags.None), (commit.ParentShas, commit.SpineIndex, commit.FileCount, commit.Flags));
        Assert.Equal("src/a.cs", Assert.Single(commit.Files).Path);
    }

    // ---------------------------------------------------------------- pages

    [Fact]
    public async Task Pages_are_joined_also_inside_one_commit_and_stored_only_when_all_are_there()
    {
        await using var rig = await OpenedAsync();
        var big = Commit("big", "b") with { Files = Enumerable.Range(0, 5).Select(i => File($"f{i}")).ToList() };
        var checkout = rig.WorkspaceCheckout;
        checkout.Commits = [big, Commit("b", "a"), Commit("a", "base")];
        var failAt = 3;
        checkout.Override = (request, call) =>
        {
            if (call == failAt)
                return Task.FromResult<object>(new { success = false, errorMessage = "The history changed while it was read." });
            var whole = checkout.Answer(request.Continuation is null ? request : new GitBranchHistoryRequest());
            GitHistoryContinuation Next(int commits, int files) => new()
            {
                RangeKey = whole.RangeKey, RangePolicy = whole.RangePolicy, Coverage = whole.Coverage, HeadSha = whole.HeadSha!, ExcludedShas = [], SkipCommits = commits, SkipFiles = files,
            };
            GitBranchHistory Later(GitHistoryCommit[] commits, GitHistoryContinuation? next) => new()
            {
                RangeKey = whole.RangeKey, Coverage = whole.Coverage, RangePolicy = whole.RangePolicy, HeadSha = whole.HeadSha, Commits = commits, Next = next,
            };
            return Task.FromResult<object>((request.Continuation?.SkipCommits, request.Continuation?.SkipFiles) switch
            {
                (null, null) => whole with { Commits = [big with { Files = big.Files.Take(2).ToList(), FilesContinue = true }], Next = Next(0, 2) },
                (0, 2) => Later([big with { Files = big.Files.Skip(2).Take(2).ToList(), FilesContinue = true }], Next(0, 4)),
                (0, 4) => Later([big with { Files = big.Files.Skip(4).ToList() }, Commit("b", "a")], Next(2, 0)),
                _ => Later([Commit("a", "base")], null),
            });
        };

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal((BranchHistoryState.Failed, 1L), ((await rig.RowAsync(rig.Workspace)).State, (await rig.RowAsync(rig.Workspace)).Generation));
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));

        failAt = 0;
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        var commits = await rig.CommitsAsync(rig.Workspace);
        Assert.Equal(["a", "b", "big"], commits.Select(c => c.Subject));
        Assert.Equal(["f0", "f1", "f2", "f3", "f4"], commits[2].Files.Select(f => f.Path));
        Assert.Equal(5, commits[2].FileCount);
    }

    [Fact]
    public async Task Pages_that_do_not_go_forward_end_the_read()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        rig.WorkspaceCheckout.Override = (request, _) =>
        {
            var whole = rig.WorkspaceCheckout.Answer(new GitBranchHistoryRequest());
            return Task.FromResult<object>(whole with
            {
                Commits = [whole.Commits[request.Continuation is null ? 0 : 1]],
                Next = new GitHistoryContinuation { RangeKey = whole.RangeKey, RangePolicy = whole.RangePolicy, Coverage = whole.Coverage, HeadSha = whole.HeadSha!, ExcludedShas = [], SkipCommits = 1, SkipFiles = 0 },
            });
        };

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();

        Assert.Equal(BranchHistoryState.Failed, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));
    }

    // ---------------------------------------------------------------- what is asked

    [Fact]
    public async Task The_recorded_parent_of_a_Feature_is_sent_for_its_own_branch_only()
    {
        await using var rig = await CreateAsync();
        var feature = await rig.AddFeatureAsync("feat", parentBranch: "origin/epic", baseSha: Sha("start"));
        var checkout = rig.Checkout("feat");
        checkout.Branch = "feat";
        checkout.Commits = [Commit("f", "base")];
        await rig.ScanAsync(feature, Sha("f"), "feat");
        await rig.SettleAsync();
        await rig.OpenAsync(feature);
        var request = Assert.Single(checkout.Requests);
        Assert.Equal(("origin/epic", Sha("start"), false), (request.ParentBranch, request.RecordedBaseSha, request.IsPinned));
        Assert.Equal(Sha("start"), (await rig.RowAsync(feature)).RecordedBaseSha);

        // The stored branch says "feat", but another one is checked out by now: the answer for "feat" is not used.
        checkout.Requests.Clear();
        checkout.Branch = "spike";
        checkout.Commits = [Commit("s", "base")];
        await rig.OpenAsync(feature);
        Assert.Equal(["origin/epic", null], checkout.Requests.Select(r => r.ParentBranch));
        Assert.Null(checkout.Requests[1].RecordedBaseSha);
        var row = await rig.RowAsync(feature);
        Assert.Equal(("spike", GitHistoryParentSource.DetectedDefault, null), (row.BranchName, row.ParentSource, row.RecordedBaseSha));

        // Detached: only the start counts, because no branch says what the parent is.
        checkout.Requests.Clear();
        checkout.Branch = null;
        await rig.ScanAsync(feature, Sha("s"), null, isDetached: true);
        await rig.OpenAsync(feature);
        Assert.Equal((null, Sha("start"), false), (checkout.Requests[^1].ParentBranch, checkout.Requests[^1].RecordedBaseSha, checkout.Requests[^1].IsPinned));
    }

    [Theory]
    [InlineData("1.2.0", false)]
    [InlineData(null, true)]
    public async Task A_pinned_repository_is_asked_from_the_commit_it_was_pinned_at(string? tag, bool isSnapshot)
    {
        await using var rig = await CreateAsync();
        var feature = await rig.AddFeatureAsync("feat", parentBranch: null, baseSha: Sha("pin"), pinnedTag: tag, isSnapshot: isSnapshot);
        rig.Checkout("feat").Branch = null;
        rig.Checkout("feat").Policy = GitHistoryRangePolicy.PinnedBase;
        rig.Checkout("feat").Head = Sha("pin");
        rig.Checkout("feat").Excluded = [Sha("pin")];
        await rig.OpenAsync(feature);

        var request = Assert.Single(rig.Checkout("feat").Requests);
        Assert.Equal((null, Sha("pin"), true), (request.ParentBranch, request.RecordedBaseSha, request.IsPinned));
        var row = await rig.RowAsync(feature);
        Assert.Equal((BranchHistoryState.Ready, GitHistoryRangePolicy.PinnedBase, 0, Sha("pin")), (row.State, row.RangePolicy, row.CommitCount, row.AnchorSha));
    }

    [Fact]
    public async Task In_the_Workspace_the_baseline_of_the_checked_out_branch_is_sent()
    {
        await using var rig = await CreateAsync();
        await using (var scope = rig.Ctx.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
            await writer.RecordBranchBaselineAsync(rig.Workspace, rig.Ctx.WorkspaceRepositoryId, "feature/x", "develop", Sha("start"), null, DateTime.UtcNow);
            await writer.RecordBranchBaselineAsync(rig.Workspace, rig.Ctx.WorkspaceRepositoryId, "Feature/X", "wrong", Sha("wrong"), null, DateTime.UtcNow);
        }

        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);

        Assert.Equal(("develop", Sha("start")), (rig.WorkspaceCheckout.Requests[^1].ParentBranch, rig.WorkspaceCheckout.Requests[^1].RecordedBaseSha));
    }

    [Fact]
    public async Task The_anchor_of_the_default_branch_is_sent_back()
    {
        await using var rig = await CreateAsync();
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        rig.WorkspaceCheckout.Override = (request, _) => Task.FromResult<object>(
            rig.WorkspaceCheckout.Answer(request) with { RangePolicy = GitHistoryRangePolicy.RecentWindow, StickyAnchorSha = Sha("base") });
        await rig.OpenAsync(rig.Workspace);
        await rig.OpenAsync(rig.Workspace);

        Assert.Equal([null, Sha("base")], rig.WorkspaceCheckout.Requests.Select(r => r.StickyAnchorSha));
    }

    // ---------------------------------------------------------------- open

    [Fact]
    public async Task Two_tabs_that_open_the_same_context_create_one_row_and_a_removed_worktree_gets_none()
    {
        await using var rig = await CreateAsync();
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => rig.Cache.EnsureWatchedAsync(rig.Workspace))));
        await rig.SettleAsync();
        Assert.Equal(rig.Clock.GetUtcNow().UtcDateTime, (await rig.RowAsync(rig.Workspace)).LastViewedAtUtc);

        var feature = await rig.AddFeatureAsync("half-removed");
        await using var db = await rig.OpenDbAsync();
        await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.Removed));
        await rig.OpenAsync(feature);
        await rig.OpenAsync(new GrayMoon.Application.Features.WorkspaceFeatureContextId(987654));
        Assert.Equal(1, await db.WorkspaceGitContextBranchHistories.CountAsync());
    }

    [Fact]
    public async Task On_the_database_of_the_App_a_large_history_is_written_and_replaced_whole()
    {
        await using var file = await DatabaseFile.CreateAsync();
        int contextId, linkId;
        await using (var db = file.Open())
        {
            var link = new WorkspaceRepositoryLink
            {
                Workspace = new Workspace { Name = "ws" },
                Repository = new Repository { RepositoryName = "r", OrgName = "acme", CloneUrl = "https://example/r.git", Connector = new Connector { ConnectorName = "gh", ConnectorType = ConnectorType.GitHub, ApiBaseUrl = "https://api.github.com" } },
            };
            db.WorkspaceRepositories.Add(link);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = link.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            (contextId, linkId) = (context.WorkspaceFeatureContextId, link.WorkspaceRepositoryId);
        }

        // More commits than SQLite takes parameters in one statement of the App's chunks, several times.
        var first = Enumerable.Range(0, 1300).Select(i => Commit($"c{1300 - i}", $"c{1299 - i}")).ToArray();
        var second = Enumerable.Range(0, 1300).Select(i => i < 1200 ? Commit($"n{1300 - i}", i == 1199 ? "c100" : $"n{1299 - i}") : first[i]).ToArray();
        var store = file.Services.GetRequiredService<BranchHistoryStore>();
        await store.EnsureViewedAsync(contextId, CancellationToken.None);
        foreach (var commits in new[] { first, second })
        {
            var target = (await store.LoadTargetAsync(new BranchHistoryKey(contextId, linkId), CancellationToken.None))!;
            var history = new FakeCheckout { Commits = commits }.Answer(target.RequestFor("feature/x"));
            Assert.NotNull(await store.PublishAsync(target, new BranchHistoryAnswer(target.RequestFor("feature/x"), history, history.Commits), CancellationToken.None));
            await using var db = file.Open();
            Assert.Equal(
                commits.Reverse().Select(c => c.Sha),
                await db.WorkspaceGitContextCommits.OrderBy(c => c.SpineIndex).Select(c => c.Sha).ToListAsync());
            Assert.Equal(1300, await db.WorkspaceGitContextCommitFiles.CountAsync());
        }
    }
}
