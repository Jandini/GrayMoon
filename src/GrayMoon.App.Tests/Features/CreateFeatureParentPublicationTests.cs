using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// A pull request of a Feature goes to the branch the Feature was created from. When that branch is only on this
/// computer, Create Feature publishes its name first: all repositories are checked before the first push, and nothing is
/// published without consent. graymoon-api is on develop, graymoon-ui on release/3.0.
/// </summary>
public sealed class CreateFeatureParentPublicationTests
{
    private const string Api = "graymoon-api";
    private const string Ui = "graymoon-ui";
    private const string ApiSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string UiSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task Parents_on_the_remote_ask_the_worker_nothing_and_create_as_before()
    {
        await using var fx = await Fixture.StartAsync(tracked: [Api, Ui]);

        var result = await fx.CreateAsync(consent: null);

        Assert.True(result.Success, result.Error);
        Assert.Empty(fx.Sent);
        Assert.Empty(result.PublishedParentBranches);
    }

    [Fact]
    public async Task A_repository_without_origin_has_nothing_to_publish()
    {
        await using var fx = await Fixture.StartAsync(tracked: [Ui], withoutOrigin: [Api]);

        var result = await fx.CreateAsync(consent: null);

        Assert.True(result.Success, result.Error);
        Assert.Empty(fx.Sent);
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("archived")]
    public async Task A_repository_that_must_not_be_pushed_is_never_asked_for(string kind)
    {
        await using var fx = await Fixture.StartAsync(tracked: [Ui]);
        await fx.Context.MutateLinkAsync(l => l.IsReference = kind == "reference");
        if (kind == "archived")
        {
            await using var db = await fx.DbAsync();
            await db.Repositories.Where(r => r.RepositoryName == Api).ExecuteUpdateAsync(s => s.SetProperty(r => r.Archived, true));
        }

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.True(result.Success, result.Error);
        Assert.Empty(fx.Sent);
    }

    [Fact]
    public async Task Without_consent_it_lists_what_has_to_be_published_and_changes_nothing()
    {
        await using var fx = await Fixture.StartAsync();

        var result = await fx.CreateAsync(consent: null);

        Assert.False(result.Success);
        Assert.Equal("ParentPublicationRequired", result.Condition);
        Assert.Equal(
            [(Api, "develop", ApiSha), (Ui, "release/3.0", UiSha)],
            result.ParentPublications.OrderBy(p => p.RepositoryName).Select(p => (p.RepositoryName, p.BranchName, p.CommitSha)));
        Assert.Contains("develop in graymoon-api; release/3.0 in graymoon-ui", result.Error);
        await fx.AssertNothingHappenedAsync();
    }

    [Fact]
    public async Task With_consent_it_publishes_before_the_first_worktree_and_stores_the_remote_branches()
    {
        await using var fx = await Fixture.StartAsync();

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.True(result.Success, result.Error);
        Assert.Equal([Api, Ui], result.PublishedParentBranches.Select(p => p.RepositoryName));
        Assert.Equal([(Api, false), (Api, true), (Ui, false), (Ui, true)], fx.Sent.Select(s => (s.Repository, s.Publish)).Order());
        // Every check is over before the first push, and every push before the first worktree.
        Assert.Equal([false, false, true, true], fx.Sent.Select(s => s.Publish));
        var commands = fx.Context.WorkerBridge.Calls.Select(c => c.Command).ToList();
        Assert.True(commands.LastIndexOf(WorkerHubMethods.PublishBranchName) < commands.IndexOf(WorkerHubMethods.CreateGitWorktree));
        Assert.Equal(
            (Api, "develop", ApiSha),
            fx.Sent.Where(s => s.Publish && s.Repository == Api).Select(s => (s.Repository, s.Branch, s.Sha)).Single());
        // What gm_pull_request_create decides ParentBranchNotPublished from.
        Assert.Equal([(Api, "origin/develop"), (Ui, "origin/release/3.0")], await fx.RemoteRowsAsync());
    }

    [Fact]
    public async Task Only_the_repository_that_needs_it_is_checked_and_published()
    {
        await using var fx = await Fixture.StartAsync(tracked: [Api]);

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.True(result.Success, result.Error);
        Assert.Equal([(Ui, false), (Ui, true)], fx.Sent.Select(s => (s.Repository, s.Publish)));
    }

    [Fact]
    public async Task A_branch_that_is_on_the_remote_after_all_needs_no_consent_and_its_row_is_stored()
    {
        await using var fx = await Fixture.StartAsync(tracked: [Ui]);
        fx.Answer = (_, _) => Verdict(PublishBranchNameVerdicts.AlreadyOnRemote);

        var result = await fx.CreateAsync(consent: null);

        Assert.True(result.Success, result.Error);
        Assert.Empty(result.PublishedParentBranches);
        Assert.Equal([(Api, "origin/develop")], await fx.RemoteRowsAsync());
    }

    /// <summary>
    /// The rows follow the local refs. A clone that fetches the branch keeps its row; a clone whose fetch refspec leaves
    /// it out has no such ref, and loses the row: a known limit,
    /// docs/todo/defects/narrow-refspec-parent-row-lost-on-sync.md.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_next_sync_keeps_the_remote_row_only_when_the_clone_has_the_remote_tracking_ref(bool cloneFetchesParent)
    {
        await using var fx = await Fixture.StartAsync(tracked: [Ui]);
        fx.Answer = (_, _) => Verdict(PublishBranchNameVerdicts.AlreadyOnRemote);
        var result = await fx.CreateAsync(consent: null);
        Assert.True(result.Success, result.Error);
        Assert.Contains((Api, "origin/develop"), await fx.RemoteRowsAsync());
        fx.Context.WorkerBridge.Respond("SyncRepository", new
        {
            success = true,
            version = "1.0.0",
            branch = "develop",
            commit = ApiSha,
            defaultBranch = "main",
            localBranches = new[] { "develop", "main" },
            remoteBranches = cloneFetchesParent ? new[] { "main", "develop" } : ["main"],
            tags = Array.Empty<string>(),
            projects = Array.Empty<object>(),
        });

        await using (var scope = fx.Context.CreateScope())
            await scope.ServiceProvider.GetRequiredService<GrayMoon.App.Services.Git.WorkspaceGitService>()
                .SyncAsync(fx.Context.WorkspaceId, await fx.Context.GetSpecialContextIdAsync(), repositoryIds: [fx.Context.RepositoryId]);

        var rows = await fx.RemoteRowsAsync();
        Assert.Contains((Api, "origin/main"), rows);
        Assert.Equal(cloneFetchesParent, rows.Contains((Api, "origin/develop")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unpushed_commits_in_one_repository_publish_nothing_anywhere(bool consent)
    {
        await using var fx = await Fixture.StartAsync();
        fx.Answer = (repository, _) => repository == Ui
            ? Verdict(PublishBranchNameVerdicts.UnpushedCommits, unpushed: 3)
            : Verdict(PublishBranchNameVerdicts.NeedsPublication);

        var result = await fx.CreateAsync(consent ? ParentPublicationConsent.All : null);

        Assert.Equal((false, "ParentHasUnpushedCommits"), (result.Success, result.Condition));
        Assert.Contains("release/3.0 in graymoon-ui (3 unpushed commits)", result.Error);
        Assert.DoesNotContain(Api, result.Error);
        await fx.AssertNothingHappenedAsync();
    }

    [Theory]
    [InlineData(PublishBranchNameVerdicts.Failed)]
    [InlineData(PublishBranchNameVerdicts.Moved)]
    [InlineData(null)]
    public async Task A_check_that_fails_in_one_repository_publishes_nothing_anywhere(string? verdict)
    {
        await using var fx = await Fixture.StartAsync();
        fx.Answer = (repository, _) => repository != Ui
            ? Verdict(PublishBranchNameVerdicts.NeedsPublication)
            : verdict is null
                ? new WorkerCommandResponse(false, null, "The Worker timed out.")
                : Verdict(verdict, error: "the reason git gave");

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.Equal((false, "ParentPublicationFailed"), (result.Success, result.Condition));
        Assert.Contains(verdict is null ? "release/3.0 in graymoon-ui (The Worker timed out)" : "release/3.0 in graymoon-ui (the reason git gave)", result.Error);
        Assert.Contains("nothing was published", result.Error);
        await fx.AssertNothingHappenedAsync();
    }

    [Fact]
    public async Task A_push_that_fails_stops_create_and_says_what_was_published_and_what_was_not()
    {
        await using var fx = await Fixture.StartAsync();
        fx.Answer = (repository, publish) => !publish
            ? Verdict(PublishBranchNameVerdicts.NeedsPublication)
            : repository == Api
                ? Verdict(PublishBranchNameVerdicts.Published)
                : Verdict(PublishBranchNameVerdicts.RemoteChanged, error: "it appeared on the remote");

        // The failure comes last, so that the other push is certain to have been made.
        fx.BeforePublish = repository => repository == Ui ? fx.Finished(Api) : Task.CompletedTask;
        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.Equal((false, "ParentPublicationFailed"), (result.Success, result.Condition));
        Assert.Contains("Not published: release/3.0 in graymoon-ui (it appeared on the remote).", result.Error);
        Assert.Contains("Published on the remote and not taken back: develop in graymoon-api.", result.Error);
        Assert.Equal([Api], result.PublishedParentBranches.Select(p => p.RepositoryName));
        Assert.Equal([Ui], result.ParentProblems.Select(p => p.RepositoryName));
        // It is on the remote, so the row is true whatever became of the Feature.
        Assert.Equal([(Api, "origin/develop")], await fx.RemoteRowsAsync());
        await fx.AssertNoFeatureAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_push_that_finds_the_branch_at_that_commit_is_reported_as_on_the_remote(bool otherFails)
    {
        // The first attempt made the branch and its answer was lost; the retry finds it there.
        await using var fx = await Fixture.StartAsync();
        fx.Answer = (repository, publish) => !publish
            ? Verdict(PublishBranchNameVerdicts.NeedsPublication)
            : repository == Api
                ? Verdict(PublishBranchNameVerdicts.AlreadyOnRemote)
                : otherFails ? Verdict(PublishBranchNameVerdicts.Failed, error: "declined") : Verdict(PublishBranchNameVerdicts.Published);
        fx.BeforePublish = repository => repository == Ui ? fx.Finished(Api) : Task.CompletedTask;

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.Equal(!otherFails, result.Success);
        Assert.Equal([Api], result.ParentBranchesFoundOnRemote.Select(p => p.RepositoryName));
        Assert.DoesNotContain(result.PublishedParentBranches, p => p.RepositoryName == Api);
        if (otherFails)
            Assert.Contains("On the remote now (published or already there) and not taken back: develop in graymoon-api.", result.Error);
        Assert.Contains((Api, "origin/develop"), await fx.RemoteRowsAsync());
    }

    [Fact]
    public async Task An_origin_that_was_removed_after_the_check_is_named_as_the_reason()
    {
        await using var fx = await Fixture.StartAsync(tracked: [Ui]);
        fx.Answer = (_, publish) => Verdict(publish ? PublishBranchNameVerdicts.NoRemote : PublishBranchNameVerdicts.NeedsPublication);

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.Equal("ParentPublicationFailed", result.Condition);
        Assert.Contains("Not published: develop in graymoon-api (the repository has no origin any more).", result.Error);
        await fx.AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task A_push_without_an_answer_is_reported_as_not_known()
    {
        await using var fx = await Fixture.StartAsync(tracked: [Ui]);
        fx.Answer = (_, publish) => publish
            ? new WorkerCommandResponse(false, null, "The Worker disconnected during the push.")
            : Verdict(PublishBranchNameVerdicts.NeedsPublication);

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.Equal("ParentPublicationFailed", result.Condition);
        Assert.Contains("may be on the remote: develop in graymoon-api", result.Error);
        Assert.Contains("No answer: develop in graymoon-api (The Worker disconnected during the push).", result.Error);
        Assert.DoesNotContain("Not published", result.Error);
        Assert.Empty(await fx.RemoteRowsAsync());
        await fx.AssertNoFeatureAsync();
    }

    [Fact]
    public async Task An_abort_between_two_pushes_says_what_is_on_the_remote()
    {
        await using var fx = await Fixture.StartAsync();
        using var abort = new CancellationTokenSource();
        fx.BeforePublish = async repository =>
        {
            if (repository != Ui)
                return;
            await fx.Finished(Api);
            await abort.CancelAsync();
            throw new OperationCanceledException(abort.Token);
        };

        var result = await fx.CreateAsync(ParentPublicationConsent.All, abort.Token);

        Assert.Equal((false, CreateFeatureResult.CancelledCondition), (result.Success, result.Condition));
        Assert.Contains("Published on the remote and not taken back: develop in graymoon-api.", result.Error);
        Assert.Contains("may be on the remote: release/3.0 in graymoon-ui", result.Error);
        Assert.Equal([(Api, "origin/develop")], await fx.RemoteRowsAsync());
        await fx.AssertNoFeatureAsync();
    }

    [Fact]
    public async Task Reviewed_covers_what_was_shown()
    {
        await using var fx = await Fixture.StartAsync();
        var shown = (await fx.CreateAsync(consent: null)).ParentPublications;

        var result = await fx.CreateAsync(ParentPublicationConsent.Reviewed(shown));

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.PublishedParentBranches.Count);
    }

    [Fact]
    public async Task Reviewed_does_not_cover_a_repository_that_was_not_shown()
    {
        await using var fx = await Fixture.StartAsync();
        var shown = (await fx.CreateAsync(consent: null)).ParentPublications;

        var result = await fx.CreateAsync(ParentPublicationConsent.Reviewed([.. shown.Where(p => p.RepositoryName == Api)]));

        Assert.Equal((false, "ParentPublicationRequired"), (result.Success, result.Condition));
        Assert.Equal(2, result.ParentPublications.Count);
        await fx.AssertNothingHappenedAsync();
    }

    [Fact]
    public void Reviewed_does_not_cover_another_commit_or_branch()
    {
        var shown = new ParentBranchPublication(1, Api, "develop", ApiSha);
        var consent = ParentPublicationConsent.Reviewed([shown]);

        Assert.True(consent.Covers(shown with { }));
        Assert.False(consent.Covers(shown with { CommitSha = UiSha }));
        Assert.False(consent.Covers(shown with { BranchName = "main" }));
        Assert.True(ParentPublicationConsent.All.Covers(shown));
    }

    [Fact]
    public async Task A_refusal_create_already_had_comes_before_anything_is_published()
    {
        await using var fx = await Fixture.StartAsync(collision: true);

        var result = await fx.CreateAsync(ParentPublicationConsent.All);

        Assert.Equal("BranchExists", result.Condition);
        await fx.AssertNothingHappenedAsync();
        Assert.Empty(fx.Sent);
    }

    private static WorkerCommandResponse Verdict(string verdict, int? unpushed = null, string? error = null) =>
        new(error is null, new { success = error is null && unpushed is null, verdict, unpushedCommits = unpushed, errorMessage = error }, error);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<(string Repository, string Branch, string Sha, bool Publish)> _sent = [];
        private readonly Dictionary<string, TaskCompletionSource> _finished = new() { [Api] = new(TaskCreationOptions.RunContinuationsAsynchronously), [Ui] = new(TaskCreationOptions.RunContinuationsAsynchronously) };

        public required SyncStateTestContext Context { get; init; }

        /// <summary>The Worker's answer per repository; by default every branch needs publication and every push works.</summary>
        public Func<string, bool, WorkerCommandResponse> Answer { get; set; } =
            (_, publish) => Verdict(publish ? PublishBranchNameVerdicts.Published : PublishBranchNameVerdicts.NeedsPublication);

        public Func<string, Task> BeforePublish { get; set; } = _ => Task.CompletedTask;

        public IReadOnlyList<(string Repository, string Branch, string Sha, bool Publish)> Sent
        {
            get { lock (_sent) return [.. _sent]; }
        }

        public Task Finished(string repository) => _finished[repository].Task.WaitAsync(TimeSpan.FromSeconds(30));

        public static async Task<Fixture> StartAsync(string[]? tracked = null, string[]? withoutOrigin = null, bool collision = false)
        {
            var ctx = await SyncStateTestContext.CreateAsync();
            var fixture = new Fixture { Context = ctx };
            await using (var db = await fixture.DbAsync())
            {
                var ui = new Repository
                {
                    ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(),
                    RepositoryName = Ui,
                    OrgName = "acme",
                    Visibility = "Public",
                    CloneUrl = "https://github.com/acme/graymoon-ui.git",
                };
                db.Repositories.Add(ui);
                await db.SaveChangesAsync();
                db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink
                {
                    WorkspaceId = ctx.WorkspaceId,
                    RepositoryId = ui.RepositoryId,
                    GitVersion = "1.0.0",
                    BranchName = "release/3.0",
                    DefaultBranchName = "main",
                    SyncStatus = RepoSyncStatus.InSync,
                    RepositoryType = ProjectType.Library,
                });
                await db.SaveChangesAsync();
            }

            string[] all = [Api, Ui];
            ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
            {
                commits = new Dictionary<string, string> { [Api] = ApiSha, [Ui] = UiSha },
                branches = new Dictionary<string, string> { [Api] = "develop", [Ui] = "release/3.0" },
                branchCollisions = collision ? new Dictionary<string, string[]> { [Ui] = ["feat-parent"] } : [],
                hasOrigin = all.ToDictionary(r => r, r => withoutOrigin?.Contains(r) != true),
                branchTrackedOnOrigin = all.ToDictionary(r => r, r => tracked?.Contains(r) == true),
            });
            ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, worktreePath = @"C:\wt" });
            ctx.WorkerBridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, new { success = true });
            ctx.WorkerBridge.Respond("CheckFileVersions", new { success = true, files = Array.Empty<object>() });
            ctx.WorkerBridge.RespondAsync(WorkerHubMethods.PublishBranchName, async (args, _) =>
            {
                var request = JsonSerializer.SerializeToElement(args);
                var repository = request.GetProperty("repositoryName").GetString()!;
                var publish = request.GetProperty("publish").GetBoolean();
                lock (fixture._sent)
                    fixture._sent.Add((repository, request.GetProperty("branchName").GetString()!, request.GetProperty("expectedSha").GetString()!, publish));
                if (publish)
                    await fixture.BeforePublish(repository);
                var answer = fixture.Answer(repository, publish);
                if (publish)
                    fixture._finished[repository].TrySetResult();
                return answer;
            });
            await ctx.StoreHeadSnapshotAsCurrentStateAsync();
            return fixture;
        }

        public Task<AppDbContext> DbAsync() => Context.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

        public async Task<CreateFeatureResult> CreateAsync(ParentPublicationConsent? consent, CancellationToken cancellationToken = default)
        {
            await using var scope = Context.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().CreateFeatureAsync(
                Context.WorkspaceId, "feat-parent", WorkspaceFeatureBaseKindApplication.CurrentWorkspace,
                cancellationToken: cancellationToken, parentPublicationConsent: consent);
        }

        public async Task<IReadOnlyList<(string, string)>> RemoteRowsAsync()
        {
            await using var db = await DbAsync();
            var rows = await db.RepositoryBranches.AsNoTracking().Where(b => b.IsRemote)
                .Select(b => new { b.WorkspaceRepository!.Repository!.RepositoryName, b.BranchName }).ToListAsync();
            return [.. rows.Select(r => (r.RepositoryName, r.BranchName)).Order()];
        }

        public async Task AssertNoFeatureAsync()
        {
            await using var db = await DbAsync();
            Assert.Empty(await db.WorkspaceFeatures.ToListAsync());
            Assert.DoesNotContain(Context.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);
        }

        public async Task AssertNothingCreatedAsync()
        {
            Assert.Empty(await RemoteRowsAsync());
            await AssertNoFeatureAsync();
        }

        public async Task AssertNothingHappenedAsync()
        {
            Assert.DoesNotContain(Sent, s => s.Publish);
            Assert.Empty(await RemoteRowsAsync());
            await AssertNoFeatureAsync();
        }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }
}
