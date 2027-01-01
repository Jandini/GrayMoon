using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The question that goes to the Worker for a context, and that no outcome of it is lost or read as another.</summary>
public sealed class CodeSymbolWorkerClientTests
{
    private static readonly CodeSymbol Cart = new() { Name = "Cart", Kind = "class", Path = "shop/src/Cart.cs", Line = 3 };

    private readonly FakeWorkerBridge _bridge = new();
    private readonly RecordingManifestService _manifest = new() { CodeGraphSwitchAbsent = true };

    private CodeSymbolWorkerClient Client(int contextId = 7) =>
        new(_bridge, new FolderResolver(contextId), new FakeFeatureContextResolver(isSpecialWorkspace: false), _manifest);

    private void Respond(CodeSymbolOutcome outcome, bool isTruncated = false) =>
        // The Worker sends enums as numbers.
        _bridge.Respond(WorkerHubMethods.QueryCodeSymbols, new
        {
            success = outcome != CodeSymbolOutcome.Failed,
            outcome = (int)outcome,
            symbols = new[] { new { name = Cart.Name, kind = Cart.Kind, path = Cart.Path, line = Cart.Line } },
            isTruncated,
        }, success: outcome != CodeSymbolOutcome.Failed);

    private JsonElement SentArgs() => JsonSerializer.SerializeToElement(Assert.Single(_bridge.Calls).Args);

    [Fact]
    public async Task A_feature_context_is_asked_in_its_own_folder()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var contextId = await SeedFeatureAsync(ctx, "cart-totals", @"C:\features");
        await using var scope = ctx.CreateScope();
        Respond(CodeSymbolOutcome.Ok);
        var client = new CodeSymbolWorkerClient(
            _bridge,
            ActivatorUtilities.CreateInstance<GrayMoon.App.Services.Features.WorkspaceContextPathResolver>(scope.ServiceProvider),
            scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>(),
            _manifest);

        await client.SearchAsync(contextId, "Cart", CancellationToken.None);

        var args = SentArgs();
        Assert.Equal(@"C:\features", args.GetProperty("workspaceRoot").GetString());
        Assert.Equal("cart-totals", args.GetProperty("workspaceName").GetString());
        Assert.Equal("Cart", args.GetProperty("text").GetString());
    }

    [Fact]
    public async Task An_answer_has_its_symbols_and_says_when_there_are_more()
    {
        Respond(CodeSymbolOutcome.Ok, isTruncated: true);

        var result = await Client().SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None);

        Assert.Equal((CodeSymbolAvailability.Ok, true), (result.Availability, result.IsTruncated));
        Assert.Equal([Cart], result.Symbols);
    }

    [Fact]
    public async Task Every_outcome_of_the_worker_stays_apart_and_only_ok_has_symbols()
    {
        var seen = new HashSet<CodeSymbolAvailability>();
        foreach (var outcome in Enum.GetValues<CodeSymbolOutcome>())
        {
            Respond(outcome);

            var result = await Client().SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None);

            Assert.Equal(outcome.ToString(), result.Availability.ToString());
            Assert.True(seen.Add(result.Availability));
            Assert.Equal(outcome == CodeSymbolOutcome.Ok, result.Symbols.Count > 0);
        }
    }

    public static TheoryData<object?> UnusableAnswers => new() { (object?)null, new { }, new { success = true }, new { outcome = 99 }, new { outcome = "what" } };

    [Theory]
    [MemberData(nameof(UnusableAnswers), DisableDiscoveryEnumeration = true)]
    public async Task An_answer_that_cannot_be_read_is_a_failure(object? data)
    {
        _bridge.Respond(WorkerHubMethods.QueryCodeSymbols, data, success: false, error: "broken");

        var result = await Client().SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None);

        Assert.Equal((CodeSymbolAvailability.Failed, 0), (result.Availability, result.Symbols.Count));
    }

    [Fact]
    public async Task Without_a_worker_nothing_is_sent()
    {
        _bridge.IsWorkerConnected = false;

        Assert.Equal(CodeSymbolAvailability.WorkerUnavailable, (await Client().SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None)).Availability);
        Assert.Empty(_bridge.Calls);
    }

    /// <summary>Turning CodeGraph off keeps the index, so the Worker would still answer from it.</summary>
    [Theory]
    [InlineData(false, false, CodeSymbolAvailability.Disabled)]
    [InlineData(false, true, CodeSymbolAvailability.Ok)]
    [InlineData(true, false, CodeSymbolAvailability.Ok)]
    public async Task Only_an_explicit_off_disables_codegraph(bool enabled, bool absent, CodeSymbolAvailability expected)
    {
        _manifest.CodeGraphEnabled = enabled;
        _manifest.CodeGraphSwitchAbsent = absent;
        Respond(CodeSymbolOutcome.Ok);

        Assert.Equal(expected, (await Client().SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None)).Availability);
        Assert.Equal(expected == CodeSymbolAvailability.Ok ? 1 : 0, _bridge.Calls.Count);
    }

    [Fact]
    public async Task A_definition_that_cannot_be_read_does_not_read_the_index()
    {
        _manifest.SharedProblem = "graymoon.json could not be read";
        Respond(CodeSymbolOutcome.Ok);

        Assert.Equal(CodeSymbolAvailability.Failed, (await Client().SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None)).Availability);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task One_question_at_a_time_and_a_cancelled_one_lets_the_next_through()
    {
        var running = 0;
        var isSecondRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.RespondAsync(WorkerHubMethods.QueryCodeSymbols, async (_, token) =>
        {
            if (Interlocked.Increment(ref running) == 2)
                isSecondRunning.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new WorkerCommandResponse(false, null, null);
        });
        var client = Client();
        using var firstCancel = new CancellationTokenSource();
        using var secondCancel = new CancellationTokenSource();

        var first = client.SearchAsync(new WorkspaceFeatureContextId(7), "Ca", firstCancel.Token);
        var second = client.SearchAsync(new WorkspaceFeatureContextId(7), "Car", secondCancel.Token);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref running));

        await firstCancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        // Awaited, not blocked: the second question needs a thread to go on, and this can be the only free one.
        await isSecondRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, Volatile.Read(ref running));

        await secondCancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Fact]
    public async Task A_question_that_waits_too_long_in_the_worker_is_withdrawn_and_reads_as_busy()
    {
        var withdrawn = false;
        _bridge.RespondAsync(WorkerHubMethods.QueryCodeSymbols, async (_, token) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
            catch (OperationCanceledException)
            {
                withdrawn = true;
                throw;
            }

            return new WorkerCommandResponse(false, null, null);
        });
        var client = new CodeSymbolWorkerClient(
            _bridge, new FolderResolver(7), new FakeFeatureContextResolver(isSpecialWorkspace: false), _manifest) { WaitLimit = TimeSpan.FromMilliseconds(50) };

        var result = await client.SearchAsync(new WorkspaceFeatureContextId(7), "Cart", CancellationToken.None);

        Assert.Equal((CodeSymbolAvailability.Busy, 0), (result.Availability, result.Symbols.Count));
        Assert.True(withdrawn);
    }

    /// <summary>One question has 60 seconds in the Worker (<c>CodeGraphSymbolReader.TimeBudget</c>).</summary>
    [Fact]
    public void The_wait_is_longer_than_one_question_and_shorter_than_the_command_timeout() =>
        Assert.InRange(Client().WaitLimit.TotalSeconds, 61, new WorkerBridgeOptions().CommandTimeoutSeconds - 1);

    private static async Task<WorkspaceFeatureContextId> SeedFeatureAsync(SyncStateTestContext ctx, string name, string storageRoot)
    {
        await ctx.GetSpecialContextIdAsync();
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var workspace = await db.Workspaces.SingleAsync();
        workspace.ManagedFeatureStorageRoot = storageRoot;
        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = workspace.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            CreatedAt = DateTime.UtcNow,
            WorkspaceFeature = new WorkspaceFeature
            {
                WorkspaceId = workspace.WorkspaceId,
                Name = name,
                LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            },
        };
        db.Add(context);
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private sealed class FolderResolver(int contextId) : IWorkspaceContextPathResolver
    {
        public Task<string> GetContextRootAsync(WorkspaceFeatureContextId id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId id, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(id.Value == contextId ? new WorkerWorkspaceArgs(@"C:\features", "feature-x", "ws-root") : throw new InvalidOperationException("Another context was asked for."));
    }
}
