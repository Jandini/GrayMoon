using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.Application;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Policy.Characterization.PolicyHarness;

namespace GrayMoon.App.Tests;

/// <summary>
/// The one pull of the checkouts that are behind, used by the removal of a Feature, the merge run and
/// <c>gm_workspace_refresh</c>. Both repositories are on the working branch feature/x, not on main, and have local
/// commits, so a pull that pushes or that takes another branch would show.
/// </summary>
public sealed class PullBehindTests
{
    private const string Command = "CommitSyncRepository";

    private static object Pulled(int outgoing = 1) => new
    {
        success = true,
        mergeConflict = false,
        branch = "feature/x",
        outgoingCommits = outgoing,
        incomingCommits = 0,
        state = new { branchName = "feature/x", outgoingCommits = outgoing, incomingCommits = 0, hasUpstream = true, identityProbed = true, commitCountsProbed = true, upstreamProbed = true },
    };

    private static WorkerCommandResponse Refused(object data, string error) => new(false, data, error);

    private static async Task<Graph> SeedBehindAsync(SyncStateTestContext ctx)
    {
        var graph = await SeedGraphAsync(ctx);
        await MutateLinkAsync(ctx, graph.ProducerId, link => link.IncomingCommits = 2);
        await MutateLinkAsync(ctx, graph.ConsumerId, link => link.IncomingCommits = 1);
        return graph;
    }

    private static async Task<PullBehindResult> PullAsync(SyncStateTestContext ctx, Func<PullBehindRequest, PullBehindRequest>? with = null, CancellationToken cancellationToken = default)
    {
        var request = new PullBehindRequest(ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync());
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>()
            .PullBehindAsync(with?.Invoke(request) ?? request, null, cancellationToken);
    }

    [Fact]
    public async Task Every_checkout_that_is_behind_is_pulled_in_dependency_order_and_nothing_is_pushed()
    {
        await using var ctx = await CreateAsync();
        var graph = await SeedBehindAsync(ctx);
        var running = 0;
        var together = 0;
        ctx.WorkerBridge.RespondAsync(Command, async (_, _) =>
        {
            together = Math.Max(together, Interlocked.Increment(ref running));
            await Task.Yield();
            Interlocked.Decrement(ref running);
            return new WorkerCommandResponse(true, Pulled(), null);
        });

        var result = await PullAsync(ctx);

        Assert.Equal([ProducerName, ConsumerName], result.Repositories.Select(r => r.RepositoryName));
        Assert.All(result.Repositories, r => Assert.Equal(PullBehindOutcome.Pulled, r.Outcome));
        Assert.Equal("Pulled 2 commits.", result.Repositories[0].Message);
        Assert.Equal("Pulled 1 commit.", result.Repositories[1].Message);
        Assert.Empty(result.Problems);
        Assert.Equal(1, together);
        var calls = Calls(ctx, Command);
        Assert.Equal([ProducerName, ConsumerName], calls.Select(c => c.GetProperty("repositoryName").GetString()));
        Assert.All(calls, c => Assert.True(c.GetProperty("skipPush").GetBoolean()));
        Assert.Empty(Calls(ctx, "PushRepository"));
        Assert.Equal(0, (await ReadLinkAsync(ctx, graph.ProducerId)).IncomingCommits);
        // The state that depends on every checkout is computed once, after the last pull.
        Assert.Equal(1, ctx.HubContext.ClientsImpl.AllProxy.Sent.Count(b => b.Method == "ContextSynced"));
    }

    [Fact]
    public async Task A_checkout_that_is_not_behind_or_not_asked_for_is_not_touched()
    {
        await using var ctx = await CreateAsync();
        var graph = await SeedBehindAsync(ctx);
        await MutateLinkAsync(ctx, graph.ProducerId, link => link.IncomingCommits = 0);
        ctx.WorkerBridge.Respond(Command, Pulled());

        Assert.Empty((await PullAsync(ctx, r => r with { RepositoryIds = [graph.ProducerId] })).Repositories);
        Assert.Empty(Calls(ctx, Command));

        Assert.Equal([ConsumerName], (await PullAsync(ctx)).Repositories.Select(r => r.RepositoryName));
    }

    [Fact]
    public async Task A_read_only_checkout_is_only_fast_forwarded_and_one_on_a_tag_is_left_out_without_a_problem()
    {
        await using var ctx = await CreateAsync();
        var graph = await SeedBehindAsync(ctx);
        await MutateLinkAsync(ctx, graph.ProducerId, link => link.IsReference = true);
        await PinWorkspaceAsync(ctx, graph.ConsumerId);
        ctx.WorkerBridge.Respond(Command, Pulled(outgoing: 0));

        var result = await PullAsync(ctx);

        Assert.Equal([PullBehindOutcome.Pulled, PullBehindOutcome.Skipped], result.Repositories.Select(r => r.Outcome));
        Assert.StartsWith("Not pulled: ", result.Repositories[1].Message, StringComparison.Ordinal);
        Assert.Empty(result.Problems);
        var call = Assert.Single(Calls(ctx, Command));
        Assert.Equal(ProducerName, call.GetProperty("repositoryName").GetString());
        Assert.True(call.GetProperty("pullOnly").GetBoolean());
    }

    [Fact]
    public async Task A_checkout_whose_fetch_failed_is_reported_and_not_pulled()
    {
        await using var ctx = await CreateAsync();
        var graph = await SeedBehindAsync(ctx);
        // Up to date by the last known counts, which is exactly what a failed fetch leaves behind.
        await MutateLinkAsync(ctx, graph.ProducerId, link => link.IncomingCommits = 0);
        ctx.WorkerBridge.Respond(Command, Pulled());

        var result = await PullAsync(ctx, r => r with { FetchErrors = new Dictionary<int, string> { [graph.ProducerId] = "could not resolve host" } });

        Assert.Equal([PullBehindOutcome.FetchFailed, PullBehindOutcome.Pulled], result.Repositories.Select(r => r.Outcome));
        Assert.Equal($"{ProducerName}: Not pulled, because the fetch failed: could not resolve host", Assert.Single(result.Problems));
        Assert.Equal([ConsumerName], RepositoryNames(ctx, Command));
    }

    public static TheoryData<string, PullBehindOutcome, string> Refusals => new()
    {
        { """{"mergeConflict":true,"branch":"feature/x","conflictedPaths":["src/a.cs","b.txt"],"errorMessage":"CONFLICT (content)"}""", PullBehindOutcome.Conflict, "Merge conflict in src/a.cs, b.txt. The merge was undone, so the checkout is as it was. Merge its remote branch yourself to resolve it." },
        { """{"mergeConflict":true,"mergeAbortFailed":true,"branch":"feature/x","conflictedPaths":["b.txt"],"errorMessage":"The merge is still open."}""", PullBehindOutcome.Conflict, "Merge conflict in b.txt. The merge is still open." },
        { """{"localChangesBlockPull":true,"branch":"feature/x","errorMessage":"error: Your local changes would be overwritten"}""", PullBehindOutcome.LocalChanges, "Local changes are in the way of the pull. Nothing was changed. Commit or discard them, then pull again." },
        { """{"hasLocalCommits":true,"branch":"feature/x","errorMessage":"It has 1 local commit."}""", PullBehindOutcome.LocalCommits, "It has 1 local commit." },
        { """{"notOnBranch":true,"errorMessage":"Not on a branch."}""", PullBehindOutcome.NotOnBranch, "Not on a branch." },
        { """{"operationInProgress":"rebase","errorMessage":"A rebase is in progress."}""", PullBehindOutcome.MergeInProgress, "A rebase is in progress." },
        { """{"fetchFailed":true,"errorMessage":"no route"}""", PullBehindOutcome.FetchFailed, "Not pulled, because the fetch failed: no route" },
        { """{"branch":"feature/x","errorMessage":"fatal: one\n\n  two"}""", PullBehindOutcome.Failed, "fatal: one two" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_pull_that_fails_says_why_and_the_next_repository_is_still_pulled(string data, PullBehindOutcome outcome, string message)
    {
        await using var ctx = await CreateAsync();
        var graph = await SeedBehindAsync(ctx);
        var answer = JsonSerializer.Deserialize<JsonElement>(data);
        ctx.WorkerBridge.Respond(Command, args => JsonSerializer.SerializeToElement(args).GetProperty("repositoryName").GetString() == ProducerName
            ? Refused(answer, answer.GetProperty("errorMessage").GetString()!)
            : new WorkerCommandResponse(true, Pulled(), null));

        var result = await PullAsync(ctx);

        Assert.Equal([outcome, PullBehindOutcome.Pulled], result.Repositories.Select(r => r.Outcome));
        Assert.Equal(message, result.Repositories[0].Message);
        Assert.False(result.Repositories[0].NotKnown);
        Assert.Equal($"{ProducerName}: {message}", Assert.Single(result.Problems));
        if (outcome == PullBehindOutcome.Conflict)
            Assert.Contains("b.txt", result.Repositories[0].ConflictedPaths);
        Assert.Equal(RepoSyncStatus.Error, (await ReadLinkAsync(ctx, graph.ProducerId)).SyncStatus);
        Assert.Equal(1, result.PulledCount);
    }

    [Fact]
    public async Task A_Worker_that_is_lost_during_a_pull_leaves_that_repository_not_known_and_the_rest_not_pulled()
    {
        await using var ctx = await CreateAsync();
        await SeedBehindAsync(ctx);
        ctx.WorkerBridge.Respond(Command, _ =>
        {
            ctx.WorkerBridge.IsWorkerConnected = false;
            return new WorkerCommandResponse(false, null, "The connection was lost.");
        });

        var result = await PullAsync(ctx);

        Assert.True(result.Repositories[0].NotKnown);
        Assert.Contains("not known", result.Repositories[0].Message, StringComparison.Ordinal);
        Assert.False(result.Repositories[1].NotKnown);
        Assert.StartsWith("Not pulled: ", result.Repositories[1].Message, StringComparison.Ordinal);
        // Not sent again, and the second one was not sent at all.
        Assert.Single(Calls(ctx, Command));
        Assert.Equal(2, result.Problems.Count);
    }

    [Fact]
    public async Task A_cancelled_pull_keeps_what_was_pulled_and_starts_nothing_new()
    {
        await using var ctx = await CreateAsync();
        var graph = await SeedBehindAsync(ctx);
        using var cancel = new CancellationTokenSource();
        ctx.WorkerBridge.Respond(Command, _ =>
        {
            cancel.Cancel();
            return new WorkerCommandResponse(true, Pulled(), null);
        });

        var result = await PullAsync(ctx, cancellationToken: cancel.Token);

        Assert.Equal([PullBehindOutcome.Pulled, PullBehindOutcome.Cancelled], result.Repositories.Select(r => r.Outcome));
        Assert.Single(Calls(ctx, Command));
        // The pull happened, so its state is stored although the caller has gone.
        Assert.Equal(0, (await ReadLinkAsync(ctx, graph.ProducerId)).IncomingCommits);
    }

    [Fact]
    public async Task Repositories_the_pulled_definition_lists_are_added_only_when_the_caller_asked_for_it()
    {
        await using var ctx = await CreateAsync();
        await SeedBehindAsync(ctx);
        ctx.WorkerBridge.Respond(Command, Pulled());
        var incoming = ctx.Resolve<RecordingIncomingRepositories>();
        incoming.Missing = "The Workspace definition now also lists docs. Run Sync to add it.";

        var warned = await PullAsync(ctx);

        Assert.Equal([incoming.Missing], warned.Warnings);
        Assert.Empty(warned.Problems);
        Assert.Empty(incoming.Calls);

        await MutateLinkAsync(ctx, ctx.RepositoryId, link => link.IncomingCommits = 1);
        var added = await PullAsync(ctx, r => r with { AddIncomingRepositories = true });

        Assert.Empty(added.Warnings);
        Assert.Equal([ctx.RepositoryId], Assert.Single(incoming.Calls).Handled!);
    }
}
