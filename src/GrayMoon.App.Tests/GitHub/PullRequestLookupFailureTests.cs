using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// GitHub that did not answer is not GitHub that has no pull request: the refresh says Failed and the stored row stays.
/// Only a list GitHub really answered, without a pull request in it, clears it.
/// </summary>
public sealed class PullRequestLookupFailureTests
{
    private const string Branch = "feature/x";
    private const string OwnPulls = "/repos/acme/graymoon-api/pulls";
    private const string ParentPulls = "/repos/upstream/graymoon-api/pulls";
    private static readonly DateTimeOffset MergedAt = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, bool> FailuresAndStates
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var failure in new[] { "500", "401", "403", "404", "timeout", "malformed", "null", "empty" })
            {
                data.Add(failure, true);
                data.Add(failure, false);
            }

            // Retried three times with a backoff, so once is enough.
            data.Add("network", true);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(FailuresAndStates))]
    public async Task A_failed_lookup_keeps_the_stored_rows_and_is_reported_as_failed(string failure, bool merged)
    {
        var gitHub = new FakeGitHub { Answer = _ => Failure(failure) };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged);
        var contextId = await SeedFeatureRowAsync(ctx, 7, merged);

        var workspace = await RefreshWorkspaceAsync(ctx);
        var context = failure == "network" ? PullRequestRefreshOutcome.Failed : await RefreshContextAsync(ctx, contextId);

        Assert.Equal(PullRequestRefreshOutcome.Failed, workspace);
        Assert.Equal(PullRequestRefreshOutcome.Failed, context);
        var row = await ctx.ReadPullRequestAsync();
        Assert.Equal((7, merged ? "closed" : "open", merged), (row!.PullRequestNumber, row.State, row.MergedAt != null));
        var contextRow = await ReadContextRowAsync(ctx, contextId);
        Assert.NotNull(contextRow);
        Assert.Equal((7, merged ? "closed" : "open", merged), (contextRow.PullRequestNumber, contextRow.State, contextRow.MergedAt != null));
    }

    [Fact]
    public async Task A_list_that_is_really_empty_still_clears_the_rows()
    {
        // The number the row held does not exist there either (404 after a list that answered): there is no pull request.
        var gitHub = new FakeGitHub { Answer = path => path == OwnPulls ? Json("[]") : Status(HttpStatusCode.NotFound) };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: false);
        var contextId = await SeedFeatureRowAsync(ctx, 7, merged: false);

        Assert.Equal(PullRequestRefreshOutcome.Refreshed, await RefreshWorkspaceAsync(ctx));
        Assert.Equal(PullRequestRefreshOutcome.Refreshed, await RefreshContextAsync(ctx, contextId));

        Assert.Null((await ctx.ReadPullRequestAsync())!.PullRequestNumber);
        Assert.Null(await ReadContextRowAsync(ctx, contextId));
    }

    [Fact]
    public async Task A_failed_read_by_number_after_an_empty_list_keeps_the_row()
    {
        // GitHub deleted the head branch, so only the read by number still finds the merged pull request.
        var gitHub = new FakeGitHub { Answer = path => path == OwnPulls ? Json("[]") : Status(HttpStatusCode.InternalServerError) };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);

        Assert.Equal(PullRequestRefreshOutcome.Failed, await RefreshWorkspaceAsync(ctx));

        Assert.Equal(7, (await ctx.ReadPullRequestAsync())!.PullRequestNumber);
    }

    [Fact]
    public async Task An_answer_that_cannot_be_read_is_not_asked_about_with_its_ETag_again()
    {
        var malformed = Failure("malformed");
        malformed.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"broken\"");
        var gitHub = new FakeGitHub { Answer = _ => malformed };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: false);
        await RefreshWorkspaceAsync(ctx);

        gitHub.Answer = _ => Json(Pulls(8, merged: false));

        Assert.Equal(PullRequestRefreshOutcome.Refreshed, await RefreshWorkspaceAsync(ctx));
        Assert.Equal(0, gitHub.Conditional);
    }

    [Fact]
    public async Task A_cancelled_lookup_is_cancelled_and_neither_failed_nor_none()
    {
        using var cts = new CancellationTokenSource();
        var gitHub = new FakeGitHub
        {
            Answer = _ =>
            {
                cts.Cancel();
                throw new TaskCanceledException("cancelled", null, cts.Token);
            },
        };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);
        var contextId = await SeedFeatureRowAsync(ctx, 7, merged: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RefreshWorkspaceAsync(ctx, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RefreshContextAsync(ctx, contextId, cts.Token));

        Assert.Equal(7, (await ctx.ReadPullRequestAsync())!.PullRequestNumber);
        Assert.Equal(7, (await ReadContextRowAsync(ctx, contextId))!.PullRequestNumber);
    }

    [Fact]
    public async Task The_page_poll_does_not_ask_a_failing_GitHub_again_on_every_tick()
    {
        var gitHub = new FakeGitHub { Answer = _ => Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: false);
        var contextId = await SeedFeatureRowAsync(ctx, 7, merged: false);
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        for (var tick = 0; tick < 3; tick++)
        {
            var workspace = await service.RefreshPullRequestsAsync(ctx.WorkspaceId, [ctx.RepositoryId], backgroundPoll: true);
            var context = await service.RefreshContextPullRequestsAsync(
                ctx.WorkspaceId, contextId.Value, new Dictionary<int, string?> { [ctx.RepositoryId] = Branch }, backgroundPoll: true);
            Assert.Equal(PullRequestRefreshOutcome.Failed, workspace[ctx.RepositoryId]);
            Assert.Equal(PullRequestRefreshOutcome.Failed, context[ctx.RepositoryId]);
        }

        Assert.Single(gitHub.Requests);
        Assert.Equal(7, (await ReadContextRowAsync(ctx, contextId))!.PullRequestNumber);
    }

    [Fact]
    public async Task An_unreadable_upstream_keeps_its_stored_pull_request_and_does_not_hide_the_forks_own()
    {
        var gitHub = new FakeGitHub { Answer = path => path == OwnPulls ? Json(Pulls(8, merged: false)) : Failure("403") };
        await using var ctx = await CreateAsync(gitHub);
        await MakeForkAsync(ctx);
        var contextId = await SeedFeatureRowAsync(ctx, null, merged: false, parentNumber: 20);
        await SeedWorkspaceRowAsync(ctx, null, merged: false, parentNumber: 20);
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        // The second refresh is answered by the short cache, which must not lose the stored one either.
        for (var i = 0; i < 2; i++)
        {
            await service.RefreshPullRequestsAsync(ctx.WorkspaceId, [ctx.RepositoryId], force: i == 0);
            await service.RefreshContextPullRequestsAsync(
                ctx.WorkspaceId, contextId.Value, new Dictionary<int, string?> { [ctx.RepositoryId] = Branch });
        }

        var row = await ctx.ReadPullRequestAsync();
        Assert.Equal((8, 20), (row!.PullRequestNumber, row.ParentPullRequestNumber));
        var contextRow = await ReadContextRowAsync(ctx, contextId);
        Assert.Equal((8, 20), (contextRow!.PullRequestNumber, contextRow.ParentPullRequestNumber));
    }

    [Fact]
    public async Task An_unreadable_upstream_keeps_the_context_row_when_the_fork_has_no_pull_request()
    {
        var gitHub = new FakeGitHub { Answer = path => path == OwnPulls ? Json("[]") : Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await MakeForkAsync(ctx);
        var contextId = await SeedFeatureRowAsync(ctx, 8, merged: false, parentNumber: 20);

        await RefreshContextAsync(ctx, contextId);

        var row = await ReadContextRowAsync(ctx, contextId);
        Assert.NotNull(row);
        Assert.Equal((null, 20), (row.PullRequestNumber, row.ParentPullRequestNumber));
        Assert.Contains(ParentPulls, gitHub.Requests);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_failed_lookup_after_a_branch_change_does_not_keep_the_other_branchs_pull_request(bool feature, bool onlyUpstreamFails)
    {
        var gitHub = new FakeGitHub { Answer = path => onlyUpstreamFails && path == OwnPulls ? Json("[]") : Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await MakeForkAsync(ctx);
        int? own = onlyUpstreamFails ? null : 7;
        await SeedWorkspaceRowAsync(ctx, own, merged: true, parentNumber: 20);
        var featureId = await SeedFeatureRowAsync(ctx, own, merged: true, parentNumber: 20);
        var contextId = feature ? featureId : await ctx.GetSpecialContextIdAsync();

        async Task WriteAsync(string branch)
        {
            await using var scope = ctx.CreateScope();
            await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>().ApplyAsync(
                contextId, ctx.WorkspaceId, ctx.RepositoryId,
                new RepositoryStateSnapshot { BranchName = branch, IdentityProbed = true },
                new RepositoryStateWriteOptions { ReconcilePullRequest = true });
        }

        async Task<(int?, int?)> NumbersAsync()
        {
            if (!feature)
                return await ctx.ReadPullRequestAsync() is { } row ? (row.PullRequestNumber, row.ParentPullRequestNumber) : (null, null);
            return await ReadContextRowAsync(ctx, contextId) is { } contextRow ? (contextRow.PullRequestNumber, contextRow.ParentPullRequestNumber) : (null, null);
        }

        await WriteAsync(Branch);
        Assert.Equal((own, 20), await NumbersAsync());

        await WriteAsync("feature/other");
        Assert.Equal((null, null), await NumbersAsync());
    }

    [Theory]
    [InlineData("500", true, "GitHub did not answer whether its commits are merged")]
    [InlineData("403", true, "GitHub did not answer whether its commits are merged")]
    [InlineData("500", false, "pull request 55 is open")]
    public async Task The_Feature_removal_review_says_that_GitHub_did_not_answer(string failure, bool merged, string expected)
    {
        var gitHub = new FakeGitHub { Answer = _ => Json(Pulls(55, merged, RemovalFeature)) };
        await using var real = await RemoveFeatureDetachedRepositoryRiskTests.MergedFeatureAsync("def456", gitHub);
        Assert.False((await real.AnalyzeAsync()).PullRequestStatusUnknown);

        gitHub.Answer = _ => Failure(failure);
        var plan = await real.AnalyzeAsync();

        Assert.True(plan.PullRequestStatusUnknown);
        Assert.False(plan.IsAutomaticallySafe);
        var repository = Assert.Single(plan.Repositories, r => r.RepositoryName == "graymoon-web");
        Assert.Equal((55, merged), (repository.PullRequestNumber, repository.PullRequestMerged));
        Assert.Contains(expected, FeatureRemoval.Risks(repository, plan.PullRequestStatusUnknown));
        // What tells an agent to open a pull request for the branch.
        Assert.DoesNotContain(FeatureRemoval.Risks(plan), r => r.Kinds.HasFlag(GrayMoon.Application.Merging.FeatureRemovalRiskKinds.NeedsPullRequest));
    }

    [Fact]
    public async Task Return_to_default_does_not_trust_a_stored_merge_that_GitHub_did_not_confirm()
    {
        var gitHub = new FakeGitHub { Answer = _ => Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);
        RespondReturn(ctx);
        var handler = CreateHandler(ctx);
        var contextId = await ctx.GetSpecialContextIdAsync();

        var plan = await handler.AnalyzeReturnToDefaultAsync(ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None);
        var batch = await handler.ReturnToDefaultUnattendedBatchAsync(ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None);

        Assert.True(plan.PullRequestRefreshFailed);
        Assert.False(plan.CanProceedAutomatically);
        Assert.True(Assert.Single(plan.Repositories).RequiresExplicitDiscardConfirmation);
        Assert.Equal(UnattendedReturnFailureStage.PullRequestRefresh, Assert.Single(batch.Results).FailureStage);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "ReturnToDefaultBranch");
        Assert.Equal(7, (await ctx.ReadPullRequestAsync())!.PullRequestNumber);
    }

    [Fact]
    public async Task Return_to_default_of_a_repository_already_there_does_not_need_GitHub()
    {
        var gitHub = new FakeGitHub { Answer = _ => Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await ctx.MutateLinkAsync(l => (l.BranchName, l.DefaultBranchAheadCommits) = ("main", 0));
        ctx.WorkerBridge.Respond("RefreshBranches", Branches("main"));
        var handler = CreateHandler(ctx);
        var contextId = await ctx.GetSpecialContextIdAsync();

        var plan = await handler.AnalyzeReturnToDefaultAsync(ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None);
        var batch = await handler.ReturnToDefaultUnattendedBatchAsync(ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None);

        Assert.False(plan.PullRequestRefreshFailed);
        Assert.True(plan.CanProceedAutomatically);
        Assert.True(Assert.Single(batch.Results).Completed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_return_forces_the_branch_delete_only_when_GitHub_confirmed_the_merge(bool answers, bool forced)
    {
        var gitHub = new FakeGitHub { Answer = _ => answers ? Json(Pulls(7, merged: true)) : Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);
        RespondReturn(ctx);

        await CreateHandler(ctx).ExecuteReturnToDefaultAsync(
            ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync(), [ctx.RepositoryId],
            new ReturnToDefaultOptions(DeleteRemoteBranch: false, AllowForceDeleteLocalBranch: false, CloseOpenPullRequest: false),
            null, CancellationToken.None);

        var call = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "ReturnToDefaultBranch");
        Assert.Equal(forced, JsonSerializer.SerializeToElement(call.Args).GetProperty("forceDeleteLocalBranch").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Return_all_dialog_warns_about_commits_when_GitHub_did_not_confirm_the_stored_merge(bool answers)
    {
        var gitHub = new FakeGitHub { Answer = _ => answers ? Json(Pulls(7, merged: true)) : Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);

        await using var dialog = await OpenDialogAsync(ctx);

        var html = await dialog.HtmlAsync();
        Assert.Equal(!answers, html.Contains("4 commits will be lost"));
        Assert.Equal(!answers, html.Contains("Local commits will be lost."));
        Assert.Equal(!answers, html.Contains("GitHub did not answer about its PR"));
        Assert.Equal(answers, html.Contains(">merged<"));
        Assert.Equal(!answers, html.Contains("btn-danger"));
        if (answers)
            return;

        // The countdown runs before anything is returned; Cancel ends it.
        var proceed = dialog.ClickAsync("Proceed");
        await dialog.HtmlWhenAsync(h => h.Contains("Syncing in 5"));
        await dialog.ClickAsync("Cancel");
        await proceed;
    }

    [Fact]
    public async Task The_Return_all_dialog_warns_when_neither_the_commits_nor_the_pull_request_are_known()
    {
        var gitHub = new FakeGitHub { Answer = _ => Failure("500") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);
        await ctx.MutateLinkAsync(l => l.DefaultBranchAheadCommits = null);

        await using var dialog = await OpenDialogAsync(ctx);

        var html = await dialog.HtmlAsync();
        Assert.Contains("commits may be lost", html);
        Assert.Contains("btn-danger", html);
    }

    [Theory]
    [InlineData("no token", false)]
    [InlineData("no token", true)]
    [InlineData("unreadable URL", false)]
    [InlineData("unreadable URL", true)]
    public async Task A_GitHub_repository_that_cannot_be_asked_about_is_failed_and_keeps_its_row(string reason, bool feature)
    {
        var gitHub = new FakeGitHub { Answer = _ => Json("[]") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: false);
        var contextId = await SeedFeatureRowAsync(ctx, 7, merged: false);
        await CannotAskAsync(ctx, reason);

        Assert.Equal(PullRequestRefreshOutcome.Failed, feature ? await RefreshContextAsync(ctx, contextId) : await RefreshWorkspaceAsync(ctx));

        Assert.Empty(gitHub.Requests);
        Assert.Equal(7, (await ctx.ReadPullRequestAsync())!.PullRequestNumber);
        Assert.Equal(7, (await ReadContextRowAsync(ctx, contextId))!.PullRequestNumber);
    }

    [Fact]
    public async Task A_lookup_without_a_connector_is_not_an_answer()
    {
        await using var ctx = await CreateAsync(new FakeGitHub { Answer = _ => Json("[]") });
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<GrayMoon.App.Services.GitHub.GitHubPullRequestService>();
        const string url = "https://github.com/acme/graymoon-api.git";

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPullRequestForBranchAsync(null, url, url, Branch));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPullRequestByNumberAsync(null, url, 7, Branch));
    }

    [Fact]
    public async Task A_repository_without_a_git_provider_has_no_pull_request()
    {
        await using var ctx = await CreateAsync(new FakeGitHub { Answer = _ => Failure("500") });
        await SeedWorkspaceRowAsync(ctx, 7, merged: false);
        await MutateAsync(ctx, async db => (await db.Connectors.SingleAsync()).ConnectorType = ConnectorType.NuGet);

        Assert.Equal(PullRequestRefreshOutcome.Refreshed, await RefreshWorkspaceAsync(ctx));

        Assert.Null((await ctx.ReadPullRequestAsync())!.PullRequestNumber);
    }

    [Fact]
    public async Task A_person_can_still_return_a_repository_whose_connector_has_no_token()
    {
        await using var ctx = await CreateAsync(new FakeGitHub { Answer = _ => Json("[]") });
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);
        await CannotAskAsync(ctx, "no token");
        RespondReturn(ctx);

        await using (var dialog = await OpenDialogAsync(ctx))
            Assert.Contains("4 commits will be lost", await dialog.HtmlAsync());
        // What Proceed runs.
        var result = await CreateHandler(ctx).ExecuteReturnToDefaultAsync(
            ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync(), [ctx.RepositoryId],
            new ReturnToDefaultOptions(DeleteRemoteBranch: true, AllowForceDeleteLocalBranch: true, CloseOpenPullRequest: true),
            null, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.True(ReturnArgs(ctx).GetProperty("forceDeleteLocalBranch").GetBoolean());
        Assert.Equal("main", (await ctx.ReadLinkAsync()).BranchName);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(4, 0, false)]
    [InlineData(null, 0, false)]
    [InlineData(0, 2, false)] // the remote branch, which the return deletes, holds commits that were not pulled
    [InlineData(0, null, false)]
    public async Task Without_an_answer_only_a_branch_with_nothing_to_lose_returns_and_never_with_force(int? ahead, int? incoming, bool returns)
    {
        foreach (var batch in new[] { true, false })
        {
            var gitHub = new FakeGitHub { Answer = _ => Failure("500") };
            await using var ctx = await CreateAsync(gitHub);
            await SeedWorkspaceRowAsync(ctx, 7, merged: true);
            await ctx.MutateLinkAsync(l => (l.DefaultBranchAheadCommits, l.IncomingCommits) = (ahead, incoming));
            RespondReturn(ctx);
            var handler = CreateHandler(ctx);
            var contextId = await ctx.GetSpecialContextIdAsync();
            var plan = await handler.AnalyzeReturnToDefaultAsync(ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None);

            bool completed;
            if (batch)
            {
                var result = Assert.Single((await handler.ReturnToDefaultUnattendedBatchAsync(
                    ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None)).Results);
                completed = result.Completed;
                Assert.Equal(returns ? UnattendedReturnFailureStage.None : UnattendedReturnFailureStage.PullRequestRefresh, result.FailureStage);
            }
            else
            {
                completed = (await handler.ReturnToDefaultUnattendedAsync(
                    ctx.WorkspaceId, contextId, [ctx.RepositoryId], null, CancellationToken.None)).Completed;
            }

            Assert.Equal(returns, completed);
            // The agent's classification reads the same facts the same way.
            Assert.Equal(returns ? McpReturnToDefault.Kind.Safe : McpReturnToDefault.Kind.NeedsReview,
                Assert.Single(McpReturnToDefault.Classify(plan, deleteRemoteBranches: true)).Kind);
            if (returns)
                Assert.False(ReturnArgs(ctx).GetProperty("forceDeleteLocalBranch").GetBoolean());
            else
                Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "ReturnToDefaultBranch");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_return_does_not_force_the_branch_delete_on_an_upstream_merge_that_was_not_confirmed(bool upstreamAnswers)
    {
        var gitHub = new FakeGitHub
        {
            Answer = path => path == OwnPulls ? Json("[]") : upstreamAnswers ? Json(Pulls(20, merged: true)) : Failure("403"),
        };
        await using var ctx = await CreateAsync(gitHub);
        await MakeForkAsync(ctx);
        await SeedWorkspaceRowAsync(ctx, null, merged: false, parentNumber: 20, parentMerged: true);
        RespondReturn(ctx);

        await CreateHandler(ctx).ExecuteReturnToDefaultAsync(
            ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync(), [ctx.RepositoryId],
            new ReturnToDefaultOptions(DeleteRemoteBranch: false, AllowForceDeleteLocalBranch: false, CloseOpenPullRequest: false),
            null, CancellationToken.None);

        Assert.Equal(upstreamAnswers, ReturnArgs(ctx).GetProperty("forceDeleteLocalBranch").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_refresh_right_after_a_merge_keeps_the_recorded_merge(bool feature)
    {
        var gitHub = new FakeGitHub
        {
            Answer = path => path.EndsWith("/merge", StringComparison.Ordinal) ? Json("""{"merged":true,"message":"merged","sha":"abc"}""") : Failure("500"),
        };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: false);
        var featureId = await SeedFeatureRowAsync(ctx, 7, merged: false);
        await using var scope = ctx.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>().MergePullRequestAsync(
            ctx.WorkspaceId, ctx.RepositoryId, 7, MergeMethod.Squash, null, contextId: feature ? featureId : null);

        Assert.True(result.Success, result.Message);
        Assert.Contains(OwnPulls, gitHub.Requests);
        var row = await ctx.ReadPullRequestAsync();
        var contextRow = await ReadContextRowAsync(ctx, featureId);
        Assert.Equal((7, !feature), (row!.PullRequestNumber, row.MergedAt != null));
        Assert.Equal((7, feature), (contextRow!.PullRequestNumber, contextRow.MergedAt != null));
    }

    [Fact]
    public async Task A_snapshot_that_did_not_read_the_branch_leaves_the_row_alone_after_a_failure()
    {
        await using var ctx = await CreateAsync(new FakeGitHub { Answer = _ => Failure("500") });
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);

        await ApplySnapshotAsync(ctx, new RepositoryStateSnapshot { UpstreamProbed = true, HasUpstream = true });

        Assert.Equal(7, (await ctx.ReadPullRequestAsync())!.PullRequestNumber);
        Assert.Equal(Branch, (await ctx.ReadLinkAsync()).BranchName);
    }

    [Theory]
    [InlineData(Branch, 7)]
    [InlineData("feature/other", null)]
    public async Task During_a_rate_limit_pause_a_row_stays_only_for_its_own_branch(string branch, int? expected)
    {
        var gitHub = new FakeGitHub { Answer = _ => Json("[]") };
        await using var ctx = await CreateAsync(gitHub);
        await SeedWorkspaceRowAsync(ctx, 7, merged: true);
        await ApplySnapshotAsync(ctx, new RepositoryStateSnapshot { UpstreamProbed = true, HasUpstream = true }, reconcile: false);
        ctx.Resolve<GrayMoon.App.Services.GitHub.IGitHubRateLimitTracker>().PauseUntil("github-prod", DateTimeOffset.UtcNow.AddHours(1));

        await ApplySnapshotAsync(ctx, new RepositoryStateSnapshot { BranchName = branch, IdentityProbed = true });

        Assert.Empty(gitHub.Requests);
        Assert.Equal(expected, (await ctx.ReadPullRequestAsync())!.PullRequestNumber);
    }

    // ---- Harness -----------------------------------------------------------------------------

    private const string RemovalFeature = "feat-detached";

    private static Task<SyncStateTestContext> CreateAsync(HttpMessageHandler gitHub) => SyncStateTestContext.CreateAsync(
        userToken: "test-token", configureServices: services => services.AddSingleton(new HttpClient(gitHub)));

    private static async Task<PullRequestRefreshOutcome> RefreshWorkspaceAsync(SyncStateTestContext ctx, CancellationToken cancellationToken = default)
    {
        await using var scope = ctx.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>()
            .RefreshPullRequestsAsync(ctx.WorkspaceId, [ctx.RepositoryId], force: true, cancellationToken))[ctx.RepositoryId];
    }

    private static async Task<PullRequestRefreshOutcome> RefreshContextAsync(
        SyncStateTestContext ctx, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        await using var scope = ctx.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>().RefreshContextPullRequestsAsync(
            ctx.WorkspaceId, contextId.Value, new Dictionary<int, string?> { [ctx.RepositoryId] = Branch }, force: true, cancellationToken))[ctx.RepositoryId];
    }

    private static PullRequestInfo? Stored(int? number, bool merged) => number is not { } n
        ? null
        : new PullRequestInfo { Number = n, State = merged ? "closed" : "open", MergedAt = merged ? MergedAt : null };

    private static async Task SeedWorkspaceRowAsync(SyncStateTestContext ctx, int? number, bool merged, int? parentNumber = null, bool parentMerged = false)
    {
        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestRepository>().UpsertBranchPullRequestsManyAsync(
            [(ctx.WorkspaceRepositoryId, new BranchPullRequests(Stored(number, merged), Stored(parentNumber, parentMerged)))]);
    }

    /// <summary>A Feature on <see cref="Branch"/> whose stored row holds the pull request.</summary>
    private static async Task<WorkspaceFeatureContextId> SeedFeatureRowAsync(SyncStateTestContext ctx, int? number, bool merged, int? parentNumber = null)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = Branch,
            LifecycleState = WorkspaceFeatureLifecycleState.Ready,
            BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = ctx.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            WorkspaceFeatureId = feature.WorkspaceFeatureId,
            CreatedAt = DateTime.UtcNow,
            IsInSync = true,
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            WorktreePath = @"C:\wt\stored",
            BaseCommitSha = "abc123",
            State = WorkspaceFeatureRepositoryState.Ready,
            CreatedAt = DateTime.UtcNow,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            BranchName = Branch,
        });
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestRepository>().UpsertContextBranchPullRequestsManyAsync(
            context.WorkspaceFeatureContextId,
            [(ctx.WorkspaceRepositoryId, new BranchPullRequests(Stored(number, merged), Stored(parentNumber, merged: false)))]);
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private static async Task<WorkspaceRepositoryContextPullRequest?> ReadContextRowAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceRepositoryContextPullRequests.AsNoTracking()
            .SingleOrDefaultAsync(p => p.WorkspaceFeatureContextId == contextId.Value && p.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
    }

    private static async Task MakeForkAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repository = await db.Repositories.SingleAsync();
        repository.IsFork = true;
        repository.ParentCloneUrl = "https://github.com/upstream/graymoon-api.git";
        await db.SaveChangesAsync();
    }

    private static async Task MutateAsync(SyncStateTestContext ctx, Func<AppDbContext, Task> change)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    private static Task CannotAskAsync(SyncStateTestContext ctx, string reason) => MutateAsync(ctx, async db =>
    {
        if (reason == "no token")
            (await db.Connectors.SingleAsync()).UserToken = null;
        else
            (await db.Repositories.SingleAsync()).CloneUrl = "not a clone URL";
    });

    private static async Task ApplySnapshotAsync(SyncStateTestContext ctx, RepositoryStateSnapshot snapshot, bool reconcile = true)
    {
        var contextId = await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>().ApplyAsync(
            contextId, ctx.WorkspaceId, ctx.RepositoryId, snapshot, new RepositoryStateWriteOptions { ReconcilePullRequest = reconcile });
    }

    /// <summary>The dialog of Return all to default as the page fills it from the analysis.</summary>
    private static async Task<ComponentTestRenderer> OpenDialogAsync(SyncStateTestContext ctx)
    {
        ctx.WorkerBridge.Respond("RefreshBranches", Branches(Branch));
        var plan = await CreateHandler(ctx).AnalyzeReturnToDefaultAsync(
            ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync(), [ctx.RepositoryId], null, CancellationToken.None);
        Assert.False(plan.AnalysisFailed);
        var services = new ServiceCollection();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoScript());
        services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge { IsWorkerConnected = true }));
        var dialog = new ComponentTestRenderer(services.BuildServiceProvider());
        await dialog.RenderAsync<ReturnToDefaultOptionsModal>(new()
        {
            ["IsVisible"] = true,
            ["RepoItems"] = plan.Repositories.Select(ReturnToDefaultRepoItem.From).ToList(),
        });
        return dialog;
    }

    private sealed class NoScript : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }

    private static JsonElement ReturnArgs(SyncStateTestContext ctx) =>
        JsonSerializer.SerializeToElement(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "ReturnToDefaultBranch").Args);

    private static WorkspaceSyncHandler CreateHandler(SyncStateTestContext ctx) =>
        new(NullLogger<WorkspaceSyncHandler>.Instance, ctx.Resolve<IServiceScopeFactory>(), ctx.Resolve<IOptions<WorkspaceOptions>>());

    private static void RespondReturn(SyncStateTestContext ctx)
    {
        ctx.WorkerBridge.Respond("RefreshBranches", Branches(Branch));
        ctx.WorkerBridge.Respond("ReturnToDefaultBranch", new ReturnToDefaultBranchResponse
        {
            Success = true,
            CurrentBranch = "main",
            DefaultBranch = "main",
            LocalBranches = ["main"],
            RemoteBranches = ["origin/main"],
            Tags = [],
        }.WithProbedState());
    }

    private static BranchesResponse Branches(string current) => new()
    {
        Success = true,
        LocalBranches = ["main", Branch],
        RemoteBranches = ["origin/main", "origin/" + Branch],
        CurrentBranch = current,
        DefaultBranch = "main",
        Tags = [],
        HasUpstream = true,
        UpstreamProbed = true,
    };

    private static string Pulls(int number, bool merged, string branch = Branch) =>
        $$$"""[{"number":{{{number}}},"state":"{{{(merged ? "closed" : "open")}}}","merged_at":{{{(merged ? "\"2026-12-20T10:00:00Z\"" : "null")}}},"mergeable":true,"mergeable_state":"clean","html_url":"https://github.com/acme/r/pull/{{{number}}}","head":{"ref":"{{{branch}}}","sha":"def456"},"base":{"ref":"main"}}]""";

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new StringContent("""{"message":"no"}""", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Failure(string kind) => kind switch
    {
        "network" => throw new HttpRequestException("No such host is known."),
        "timeout" => throw new TaskCanceledException("The request timed out.", new TimeoutException()),
        "malformed" => Json("<html>"),
        "null" => Json("null"),
        "empty" => Json(""),
        _ => Status((HttpStatusCode)int.Parse(kind)),
    };

    /// <summary>GitHub as one replaceable answer per request path.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _requests = new();

        public required Func<string, HttpResponseMessage> Answer { get; set; }

        public IReadOnlyCollection<string> Requests => _requests;

        /// <summary>Requests that asked only for a change since a remembered answer.</summary>
        public int Conditional;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            _requests.Enqueue(path);
            if (request.Headers.Contains("If-None-Match"))
                Interlocked.Increment(ref Conditional);
            return Answer(path);
        }
    }
}
