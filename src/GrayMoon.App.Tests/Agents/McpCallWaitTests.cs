using System.Reflection;
using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Tests.Agents;

/// <summary>How long a tool call waits, what ends the wait, and that nothing of it stays. The clock moves only by hand.</summary>
public sealed class McpCallWaitTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private sealed class Host : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }

    /// <summary>The server of one call: it counts the messages GrayMoon sends, and can fail each one.</summary>
#pragma warning disable MCPEXP002 // The SDK marks deriving from McpServer as experimental; there is no other way to see its messages here.
    private sealed class CallServer : McpServer
#pragma warning restore MCPEXP002
    {
        private int _sent;

        public int Sent => Volatile.Read(ref _sent);
        public bool Fails { get; set; }

        /// <summary>The client stopped reading: no message gets through any more.</summary>
        public bool Stuck { get; set; }

        public override string? SessionId => null;
        public override string? NegotiatedProtocolVersion => null;
        public override ClientCapabilities? ClientCapabilities => null;
        public override Implementation? ClientInfo => null;
        public override McpServerOptions ServerOptions { get; } = new();
        public override IServiceProvider? Services => null;
        [Obsolete("Only because the base member is.")]
        public override LoggingLevel? LoggingLevel => null;

        public override Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            Assert.Equal("notifications/progress", Assert.IsType<JsonRpcNotification>(message).Method);
            Interlocked.Increment(ref _sent);
            if (Stuck)
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Fails ? Task.FromException(new IOException("The stream is gone.")) : Task.CompletedTask;
        }

        public override Task RunAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<JsonRpcResponse> SendRequestAsync(JsonRpcRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override IAsyncDisposable RegisterNotificationHandler(string method, Func<JsonRpcNotification, CancellationToken, ValueTask> handler) => throw new NotSupportedException();
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>What a tool waits for: "approved" once <see cref="Decision"/> is set, else "pending" when the time is over.</summary>
    private sealed class Decided(ManualClock clock)
    {
        private int _running;

        public TaskCompletionSource<string> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<TimeSpan> Asked { get; } = [];
        public int Running => Volatile.Read(ref _running);

        public async Task<string> WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            lock (Asked)
                Asked.Add(wait);
            if (wait <= TimeSpan.Zero)
                return "pending";
            Interlocked.Increment(ref _running);
            try
            {
                return await Decision.Task.WaitAsync(wait, clock, cancellationToken);
            }
            catch (TimeoutException)
            {
                return "pending";
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _keepAlive;
        private readonly ServiceProvider _provider;

        private Fixture(SqliteConnection keepAlive, ServiceProvider provider)
        {
            _keepAlive = keepAlive;
            _provider = provider;
            Access = new McpAccessState(provider.GetRequiredService<IServiceScopeFactory>());
            Access.SetForTest(true);
            Grants = new McpGrantStore(provider.GetRequiredService<IDbContextFactory<AppDbContext>>(), Clock);
            Wait = new McpCallWait(Clock, Access, Grants, Host, NullLogger<McpCallWait>.Instance);
        }

        public ManualClock Clock { get; } = new();
        public Host Host { get; } = new();
        public CallServer Server { get; } = new();
        public McpAccessState Access { get; }
        public McpGrantStore Grants { get; }
        public McpCallWait Wait { get; }

        public static async Task<Fixture> StartAsync()
        {
            var connectionString = $"Data Source=mcp-wait-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var keepAlive = new SqliteConnection(connectionString);
            await keepAlive.OpenAsync();
            TestDatabaseSchema.CopyInto(keepAlive);
            var services = new ServiceCollection();
            services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite(connectionString));
            services.AddScoped<AppSettingRepository>();
            return new Fixture(keepAlive, services.BuildServiceProvider());
        }

        /// <summary>A call that starts now, of a client with a new grant.</summary>
        public async Task<McpToolCall> CallAsync(string clientId = "claude", bool withProgressToken = true)
        {
            var (grant, _) = await Grants.CreateAsync(clientId, McpCapabilities.Default);
            return new McpToolCall(
                (await Grants.GetActiveAsync(grant.GrantId))!, new McpArguments(null), Server,
                withProgressToken ? new ProgressToken("token-1") : null, Clock.GetUtcNow());
        }

        public Task<McpWaited<string>> RunAsync(McpToolCall call, Decided decided, TimeSpan? asked = null, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default) =>
            Wait.RunAsync(call, asked, expiresAt, decided.WaitAsync, cancellationToken);

        /// <summary>The wait runs, ends after <paramref name="left"/>, and its next progress message is planned.</summary>
        public Task BegunAsync(TimeSpan left) =>
            UntilAsync(() => Clock.TimerDelays is var delays && delays.Contains(left) && delays.Contains(McpCallWait.ProgressInterval));

        public (int Access, int Grants) Subscribers => (SubscribersOf(Access, nameof(Access.Changed)), SubscribersOf(Grants, nameof(Grants.Changed)));

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _keepAlive.DisposeAsync();
            Host.Dispose();
        }
    }

    internal static int SubscribersOf(object source, string name) =>
        ((Delegate?)source.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source))?.GetInvocationList().Length ?? 0;

    /// <summary>Waits for a state another thread reaches. The deadline only ends a test that failed.</summary>
    internal static async Task UntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!condition())
            await Task.Delay(5, deadline.Token);
    }

    private static (string? Reason, string? Next, string? Message) Of(CallToolResult? refusal)
    {
        var payload = McpResultReader.Read(Assert.IsType<CallToolResult>(refusal)).Payload;
        return (payload.GetProperty("reason").GetString(), payload.GetProperty("nextAction").GetString(), payload.GetProperty("message").GetString());
    }

    // ---- how long

    [Theory]
    [InlineData("claude", true, 30 * 60)]
    [InlineData("cursor", true, 30 * 60)]
    [InlineData("codex", true, 280)]
    [InlineData("claude", false, 45)]
    [InlineData("cursor", false, 45)]
    [InlineData("codex", false, 45)]
    public async Task A_wait_ends_at_the_limit_of_its_client_and_after_45_seconds_without_a_progress_token(string clientId, bool withProgressToken, int seconds)
    {
        await using var f = await Fixture.StartAsync();
        var limit = TimeSpan.FromSeconds(seconds);
        var call = await f.CallAsync(clientId, withProgressToken);
        var decided = new Decided(f.Clock);

        var waiting = f.RunAsync(call, decided);
        await f.BegunAsync(limit);
        f.Clock.Advance(limit - TimeSpan.FromSeconds(1));
        Assert.Contains(TimeSpan.FromSeconds(1), f.Clock.TimerDelays);
        Assert.False(waiting.IsCompleted);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        var waited = await waiting.WaitAsync(Deadline);

        Assert.Equal(("pending", null), (waited.Value, waited.Refusal));
        Assert.Equal([limit], decided.Asked);
        Assert.Equal(call.StartedAt + limit, McpCallWait.EndOf(call));
        Assert.Equal(withProgressToken, f.Server.Sent > 0);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(280, 280)]
    [InlineData(1800, 280)]
    public async Task What_the_call_asked_for_counts_while_it_is_below_the_limit(int askedSeconds, int seconds)
    {
        await using var f = await Fixture.StartAsync();
        var decided = new Decided(f.Clock);

        var waiting = f.RunAsync(await f.CallAsync("codex"), decided, asked: TimeSpan.FromSeconds(askedSeconds));
        await f.BegunAsync(TimeSpan.FromSeconds(seconds));
        decided.Decision.SetResult("approved");
        await waiting.WaitAsync(Deadline);

        Assert.Equal([TimeSpan.FromSeconds(seconds)], decided.Asked);
    }

    [Fact]
    public async Task A_call_that_asks_for_no_wait_is_answered_at_once_without_a_progress_message()
    {
        await using var f = await Fixture.StartAsync();
        var decided = new Decided(f.Clock);

        var waited = await f.RunAsync(await f.CallAsync(), decided, asked: TimeSpan.Zero);

        Assert.Equal("pending", waited.Value);
        Assert.Equal([TimeSpan.Zero], decided.Asked);
        Assert.Equal(0, f.Server.Sent);
    }

    [Fact]
    public async Task A_second_wait_of_one_call_gets_only_the_time_that_is_left()
    {
        await using var f = await Fixture.StartAsync();
        var call = await f.CallAsync();
        var first = new Decided(f.Clock);
        var waiting = f.RunAsync(call, first);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        first.Decision.SetResult("approved");
        Assert.Equal("approved", (await waiting.WaitAsync(Deadline)).Value);

        var second = new Decided(f.Clock);
        waiting = f.RunAsync(call, second);
        await f.BegunAsync(TimeSpan.FromMinutes(20));
        f.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal("pending", (await waiting.WaitAsync(Deadline)).Value);
        Assert.Equal([TimeSpan.FromMinutes(20)], second.Asked);

        // Nothing is left: it reads once and does not wait, also when it asks for more.
        var third = new Decided(f.Clock);
        Assert.Equal("pending", (await f.RunAsync(call, third, asked: TimeSpan.FromMinutes(5)).WaitAsync(Deadline)).Value);
        Assert.Equal([TimeSpan.Zero], third.Asked);
    }

    [Theory]
    [InlineData(4 * 60, 4 * 60)]
    [InlineData(60 * 60, 30 * 60)]
    [InlineData(0, 0)]
    [InlineData(-60, 0)]
    public async Task A_wait_ends_when_the_request_expires(int expiresInSeconds, int seconds)
    {
        await using var f = await Fixture.StartAsync();
        var decided = new Decided(f.Clock);
        var limit = TimeSpan.FromSeconds(seconds);

        var waiting = f.RunAsync(await f.CallAsync(), decided, expiresAt: f.Clock.GetUtcNow() + TimeSpan.FromSeconds(expiresInSeconds));
        if (seconds > 0)
        {
            await f.BegunAsync(limit);
            f.Clock.Advance(limit);
        }

        Assert.Equal("pending", (await waiting.WaitAsync(Deadline)).Value);
        Assert.Equal([limit], decided.Asked);
    }

    // ---- progress messages

    [Fact]
    public async Task A_progress_message_that_fails_does_not_end_the_wait_and_the_next_one_is_sent()
    {
        await using var f = await Fixture.StartAsync();
        f.Server.Fails = true;
        var decided = new Decided(f.Clock);

        var waiting = f.RunAsync(await f.CallAsync(), decided);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        Assert.Equal(1, f.Server.Sent);
        f.Clock.Advance(McpCallWait.ProgressInterval);
        await UntilAsync(() => f.Server.Sent == 2);
        await f.BegunAsync(TimeSpan.FromMinutes(30) - McpCallWait.ProgressInterval);
        decided.Decision.SetResult("approved");

        var waited = await waiting.WaitAsync(Deadline);
        Assert.Equal(("approved", null), (waited.Value, waited.Refusal));
    }

    [Fact]
    public async Task A_client_that_stopped_reading_does_not_keep_the_wait_from_its_end()
    {
        await using var f = await Fixture.StartAsync();
        var decided = new Decided(f.Clock);
        var waiting = f.RunAsync(await f.CallAsync(), decided);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        f.Server.Stuck = true;
        f.Clock.Advance(McpCallWait.ProgressInterval);
        await UntilAsync(() => f.Server.Sent == 2);

        decided.Decision.SetResult("approved");

        Assert.Equal("approved", (await waiting.WaitAsync(Deadline)).Value);
    }

    // ---- what ends it, and what stays of it

    [Theory]
    [InlineData("decided")]
    [InlineData("limit")]
    [InlineData("failed")]
    [InlineData("dropped")]
    [InlineData("closing")]
    [InlineData("revoked")]
    [InlineData("replaced")]
    [InlineData("switched off")]
    public async Task However_a_wait_ends_no_subscription_and_no_timer_stays(string end)
    {
        await using var f = await Fixture.StartAsync();
        var call = await f.CallAsync();
        var decided = new Decided(f.Clock);
        using var dropped = new CancellationTokenSource();
        Assert.Equal((0, 0), f.Subscribers);
        var waiting = f.RunAsync(call, decided, cancellationToken: dropped.Token);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        Assert.Equal((1, 1), f.Subscribers);

        // The clock stands still in every case but the limit: only what happened ends the wait.
        switch (end)
        {
            case "decided":
                decided.Decision.SetResult("approved");
                Assert.Equal("approved", (await waiting.WaitAsync(Deadline)).Value);
                break;
            case "limit":
                f.Clock.Advance(TimeSpan.FromMinutes(30));
                Assert.Equal("pending", (await waiting.WaitAsync(Deadline)).Value);
                break;
            case "failed":
                decided.Decision.SetException(new InvalidOperationException("The database is gone."));
                await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(Deadline));
                break;
            case "dropped":
                await dropped.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Deadline));
                break;
            case "closing":
                f.Host.StopApplication();
                var closed = await waiting.WaitAsync(Deadline);
                Assert.Equal(("pending", null), (closed.Value, closed.Refusal));
                Assert.Equal([TimeSpan.FromMinutes(30), TimeSpan.Zero], decided.Asked);
                break;
            case "revoked":
                Assert.True(await f.Grants.RevokeAsync(call.Caller.GrantId));
                Assert.Equal(("CapabilityRequired", "ask_user", "The access of this client was removed or replaced."), Of((await waiting.WaitAsync(Deadline)).Refusal));
                break;
            case "replaced":
                await f.Grants.CreateAsync("claude", McpCapabilities.Default);
                Assert.Equal(("CapabilityRequired", "ask_user", "The access of this client was removed or replaced."), Of((await waiting.WaitAsync(Deadline)).Refusal));
                break;
            default:
                await f.Access.SetEnabledAsync(false);
                Assert.Equal(("CapabilityRequired", "ask_user", "A person switched off AI access."), Of((await waiting.WaitAsync(Deadline)).Refusal));
                break;
        }

        Assert.Equal((0, 0), f.Subscribers);
        Assert.Equal(0, decided.Running);
        // Task.WaitAsync gives its result a moment before it removes its timer.
        await UntilAsync(() => f.Clock.TimerDelays.Count == 0);
    }

    [Fact]
    public async Task A_grant_that_was_revoked_before_the_wait_starts_waits_for_nothing()
    {
        await using var f = await Fixture.StartAsync();
        var call = await f.CallAsync();
        Assert.True(await f.Grants.RevokeAsync(call.Caller.GrantId));
        var decided = new Decided(f.Clock);

        var waited = await f.RunAsync(call, decided).WaitAsync(Deadline);

        Assert.Equal("CapabilityRequired", Of(waited.Refusal).Reason);
        Assert.Empty(decided.Asked);
        Assert.Equal((0, 0), f.Subscribers);
    }

    /// <summary>The wait is over before it can see the change of the grant, as when a revoked grant ends its own request.</summary>
    [Fact]
    public async Task A_wait_that_ends_together_with_the_grant_is_refused_and_not_answered()
    {
        await using var f = await Fixture.StartAsync();
        var call = await f.CallAsync();

        var waited = await f.Wait.RunAsync(call, null, null, async (_, _) =>
        {
            Assert.True(await f.Grants.RevokeAsync(call.Caller.GrantId));
            return "revoked";
        }, CancellationToken.None).WaitAsync(Deadline);

        Assert.Null(waited.Value);
        Assert.Equal("The access of this client was removed or replaced.", Of(waited.Refusal).Message);
    }

    [Fact]
    public async Task A_reduced_grant_and_a_change_of_another_client_do_not_end_the_wait()
    {
        await using var f = await Fixture.StartAsync();
        var call = await f.CallAsync();
        var decided = new Decided(f.Clock);
        var waiting = f.RunAsync(call, decided);
        await f.BegunAsync(TimeSpan.FromMinutes(30));

        var (other, _) = await f.Grants.CreateAsync("codex", McpCapabilities.Default);
        Assert.True(await f.Grants.RevokeAsync(other.GrantId));
        Assert.True(await f.Grants.SetCapabilitiesAsync(call.Caller.GrantId, McpCapabilities.Read));
        decided.Decision.SetResult("approved");

        var waited = await waiting.WaitAsync(Deadline);
        Assert.Equal(("approved", null), (waited.Value, waited.Refusal));
        Assert.Equal([TimeSpan.FromMinutes(30)], decided.Asked);
    }
}
