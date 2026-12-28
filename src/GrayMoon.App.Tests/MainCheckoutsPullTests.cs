using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using static GrayMoon.App.Tests.Policy.Characterization.PolicyHarness;

namespace GrayMoon.App.Tests;

/// <summary>
/// The fetch and pull of the main checkouts before a Feature is removed: with the real pull, over a Workspace whose two
/// repositories are on the working branch feature/x with local commits.
/// </summary>
public sealed class MainCheckoutsPullTests
{
    private const string Pull = "CommitSyncRepository";
    private const string Fetch = "FetchCommits";

    private static string RepositoryOf(object? args) => JsonSerializer.SerializeToElement(args).GetProperty("repositoryName").GetString()!;

    /// <summary>Every fetch finds two new commits, and every pull works.</summary>
    private static async Task<SyncStateTestContext> CreateAsync(string? fetchFailsIn = null)
    {
        var ctx = await Policy.Characterization.PolicyHarness.CreateAsync();
        await SeedGraphAsync(ctx);
        ctx.WorkerBridge.Respond(Fetch, args => RepositoryOf(args) == fetchFailsIn
            ? new WorkerCommandResponse(false, new { success = false, errorMessage = "Authentication failed." }, "Authentication failed.")
            : new WorkerCommandResponse(true, new { success = true, outgoingCommits = 1, incomingCommits = 2, hasUpstream = true, commitCountsProbed = true }, null));
        ctx.WorkerBridge.Respond(Pull, Pulled);
        return ctx;
    }

    private static readonly object Pulled = new
    {
        success = true,
        branch = "feature/x",
        outgoingCommits = 1,
        incomingCommits = 0,
        state = new { branchName = "feature/x", outgoingCommits = 1, incomingCommits = 0, hasUpstream = true, identityProbed = true, commitCountsProbed = true, upstreamProbed = true },
    };

    private static Task<PullBehindResult> RunAsync(SyncStateTestContext ctx) =>
        ctx.Resolve<IMainCheckoutsPull>().RunAsync(ctx.WorkspaceId, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

    private static async Task<OperationScope> MainScopeAsync(SyncStateTestContext ctx) =>
        OperationScope.Context(ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync());

    /// <summary>The stored counts are old: what is behind is known only after the fetch.</summary>
    [Fact]
    public async Task It_fetches_first_then_pulls_what_the_fetch_found_and_holds_the_lock_of_the_main_checkouts_meanwhile()
    {
        await using var ctx = await CreateAsync();
        var scope = await MainScopeAsync(ctx);
        var held = new List<(string Intent, OperationScope Scope)>();
        ctx.WorkerBridge.Respond(Pull, _ =>
        {
            held.AddRange(ctx.Resolve<OperationCoordinator>().ListAllActive().Select(o => (o.Intent, o.Scope)));
            return new WorkerCommandResponse(true, Pulled, null);
        });

        var result = await RunAsync(ctx);

        Assert.Equal([PullBehindOutcome.Pulled, PullBehindOutcome.Pulled], result.Repositories.Select(r => r.Outcome));
        Assert.Empty(result.Problems);
        var commands = ctx.WorkerBridge.Calls.Select(c => c.Command).ToList();
        Assert.True(commands.LastIndexOf(Fetch) < commands.IndexOf(Pull), string.Join(", ", commands));
        Assert.DoesNotContain("PushRepository", commands);
        Assert.All(Calls(ctx, Pull), c => Assert.True(c.GetProperty("skipPush").GetBoolean()));
        Assert.Equal([(OperationDescriptors.PullMainCheckouts.Intent, scope), (OperationDescriptors.PullMainCheckouts.Intent, scope)], held);
        Assert.Empty(ctx.Resolve<OperationCoordinator>().ListAllActive());
    }

    /// <summary>It does not wait: the work there can wait for a person, and the removal must go on.</summary>
    [Fact]
    public async Task Work_in_the_main_checkouts_means_that_nothing_is_pulled_and_the_result_names_it()
    {
        await using var ctx = await CreateAsync();
        var end = new TaskCompletionSource<OperationOutcomeReport>();
        var coordinator = ctx.Resolve<OperationCoordinator>();
        Assert.True(coordinator.TryAdmit(
            new OperationRequest(OperationDescriptors.ChangesCommit, await MainScopeAsync(ctx), OperationActor.Human), (_, _) => end.Task).Admitted);

        var result = await RunAsync(ctx);
        end.SetResult(new OperationOutcomeReport(OperationOutcomeStatus.Succeeded));

        Assert.Empty(result.Repositories);
        Assert.StartsWith("The Workspace was not pulled: Committing", Assert.Single(result.Problems), StringComparison.Ordinal);
        Assert.Empty(Calls(ctx, Pull));
    }

    /// <summary>A wrap holds the lock of the whole Workspace itself, so its pull is a step of the wrap and is not refused by it.</summary>
    [Fact]
    public async Task Inside_an_operation_that_already_holds_the_main_checkouts_it_pulls_as_a_step_of_it()
    {
        await using var ctx = await CreateAsync();
        PullBehindResult? result = null;
        var done = new TaskCompletionSource();
        var descriptor = new OperationDescriptor("test.wrap", OperationRisk.Local, Structural: true, "Wrapping...");

        Assert.True(ctx.Resolve<OperationCoordinator>().TryAdmit(new OperationRequest(descriptor, OperationScope.Structural(ctx.WorkspaceId), OperationActor.Human), async (_, _) =>
        {
            try
            {
                result = await RunAsync(ctx);
            }
            finally
            {
                done.SetResult();
            }

            return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded);
        }).Admitted);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(2, result!.PulledCount);
    }

    /// <summary>How far that one is behind is not known, so it is a problem and no silence; the others are pulled.</summary>
    [Fact]
    public async Task A_repository_that_could_not_be_fetched_is_named_and_the_others_are_pulled()
    {
        await using var ctx = await CreateAsync(fetchFailsIn: ProducerName);

        var result = await RunAsync(ctx);

        Assert.Equal(1, result.PulledCount);
        var problem = Assert.Single(result.Problems);
        Assert.StartsWith(ProducerName + ": ", problem, StringComparison.Ordinal);
        Assert.Contains("Authentication failed.", problem, StringComparison.Ordinal);
        Assert.Equal([ConsumerName], Calls(ctx, Pull).Select(c => c.GetProperty("repositoryName").GetString()));
    }

    [Fact]
    public async Task A_fetch_that_cannot_run_at_all_is_a_reason_and_no_exception()
    {
        await using var ctx = await CreateAsync();
        ctx.WorkerBridge.IsWorkerConnected = false;

        var result = await RunAsync(ctx);

        Assert.StartsWith("The Workspace was not pulled: the fetch failed.", Assert.Single(result.Problems), StringComparison.Ordinal);
        Assert.Empty(Calls(ctx, Pull));
    }

    /// <summary>A refresh that began before the last merge does not know its commits, so its answer is not used.</summary>
    [Fact]
    public async Task A_refresh_that_already_runs_is_not_joined()
    {
        await using var ctx = await CreateAsync();
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.WorkerBridge.RespondAsync(Fetch, async (_, _) =>
        {
            began.TrySetResult();
            await goOn.Task;
            return new WorkerCommandResponse(true, new { success = true, commitCountsProbed = false }, null);
        });
        var refresh = ctx.Resolve<IWorkspaceRemoteRefresh>();
        var earlier = refresh.RunAsync(ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync());
        await began.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var pull = RunAsync(ctx);
        goOn.SetResult();
        await Task.WhenAll(earlier, pull);

        // Two repositories, twice.
        Assert.Equal(4, Calls(ctx, Fetch).Count);
    }

    /// <summary>The second one takes its turn after the first and does not report the first one's pull as work that is in its way.</summary>
    [Fact]
    public async Task Two_removals_of_one_Workspace_take_turns()
    {
        await using var ctx = await CreateAsync();

        var results = await Task.WhenAll(RunAsync(ctx), RunAsync(ctx));

        Assert.All(results, r => Assert.Empty(r.Problems));
        Assert.True(results.Sum(r => r.PulledCount) >= 2);
    }
}
