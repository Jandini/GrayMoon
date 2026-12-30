using GrayMoon.App.Services.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>What a long wait ended with.</summary>
/// <param name="Value">What the wait read last; the default when <paramref name="Refusal"/> is set.</param>
/// <param name="Refusal">Why the call may not go on: a person took the client's access away during the wait.</param>
public readonly record struct McpWaited<T>(T? Value, CallToolResult? Refusal);

/// <summary>
/// The only owner of a long wait of a tool call: for a person's decision, for the end of an operation, for CI. Nothing but
/// the answer of an open call tells an agent that something ended, so the call stays open as long as its client allows
/// (<see cref="McpClientInfo.WaitLimit"/>), kept alive by progress messages. All waits of one call share that limit, counted
/// from the start of the call.
/// <para>
/// A wait ends early when its request expires, when the client drops the call, when GrayMoon closes, and when a person
/// revokes or replaces the grant or switches MCP off. It never reports a reduced grant: the start of the work reads that
/// (<see cref="McpEffectiveAccess"/>).
/// </para>
/// </summary>
public sealed class McpCallWait(
    TimeProvider clock, McpAccessState accessState, McpGrantStore grants, IHostApplicationLifetime lifetime, ILogger<McpCallWait> logger)
{
    /// <summary>The largest <c>waitMs</c> of a tool that waits long, and the limit of the clients that keep a call that long.</summary>
    public const int MaxWaitMs = 30 * 60 * 1000;

    /// <summary>
    /// The limit of a call without a progress token. MCP permits progress messages only with one, and a client closes a silent
    /// call after 60 seconds.
    /// </summary>
    public static readonly TimeSpan SilentLimit = TimeSpan.FromSeconds(45);

    public static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(15);

    /// <summary>When the waits of <paramref name="call"/> end at the latest.</summary>
    public static DateTimeOffset EndOf(McpToolCall call) =>
        call.StartedAt + (call.ProgressToken is null ? SilentLimit : McpClients.Find(call.Caller.ClientId)?.WaitLimit ?? SilentLimit);

    /// <summary>
    /// Runs <paramref name="wait"/> for the shortest of <paramref name="asked"/>, the time the call has left and the time until
    /// <paramref name="expiresAt"/>.
    /// </summary>
    /// <param name="asked">Null for as long as the call has.</param>
    /// <param name="wait">
    /// Waits up to the given time and returns what it knows then. With <see cref="TimeSpan.Zero"/> it returns that at once; it is
    /// called so again when GrayMoon closes, after its token ended the first one.
    /// </param>
    public async Task<McpWaited<T>> RunAsync<T>(
        McpToolCall call, TimeSpan? asked, DateTimeOffset? expiresAt, Func<TimeSpan, CancellationToken, Task<T>> wait, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var limit = EndOf(call) - now;
        if (asked is { } a && a < limit)
            limit = a;
        if (expiresAt is { } e && e - now < limit)
            limit = e - now;
        if (limit <= TimeSpan.Zero)
            return new McpWaited<T>(await wait(TimeSpan.Zero, cancellationToken), null);

        var changed = NewSignal();
        void OnAccessChanged() => Volatile.Read(ref changed).TrySetResult();
        var closing = NewSignal();
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<T>? waiting = null;
        // Subscribed before the access is read, so a change in between is not missed.
        accessState.Changed += OnAccessChanged;
        grants.Changed += OnAccessChanged;
        try
        {
            using var onClosing = lifetime.ApplicationStopping.Register(() => closing.TrySetResult());
            var report = ReportAsync(call, cancellationToken);
            await report;
            if (await RefuseWithoutAccessAsync(call.Caller, cancellationToken) is { } refused)
                return new McpWaited<T>(default, refused);

            waiting = wait(limit, ended.Token);
            var nextProgress = Task.Delay(ProgressInterval, clock, ended.Token);
            while (true)
            {
                var signal = Volatile.Read(ref changed);
                await Task.WhenAny(waiting, closing.Task, signal.Task, nextProgress);
                cancellationToken.ThrowIfCancellationRequested();
                if (waiting.IsCompleted || closing.Task.IsCompleted)
                    break;
                if (signal.Task.IsCompleted)
                {
                    // A new signal first: a change during the read below is then seen by the next round.
                    Volatile.Write(ref changed, NewSignal());
                    if (await RefuseWithoutAccessAsync(call.Caller, cancellationToken) is { } taken)
                        return new McpWaited<T>(default, taken);
                }

                if (nextProgress.IsCompleted)
                {
                    // Not awaited: a client that stopped reading must not keep the wait from its end.
                    if (report.IsCompleted)
                        report = ReportAsync(call, cancellationToken);
                    nextProgress = Task.Delay(ProgressInterval, clock, ended.Token);
                }
            }

            T value;
            if (waiting.IsCompleted)
            {
                value = await waiting;
            }
            else
            {
                await EndAsync(ended, waiting);
                value = await wait(TimeSpan.Zero, cancellationToken);
            }

            // Revoking a grant also ends what it asked for, so the wait can be over before the change of the access was seen.
            return await RefuseWithoutAccessAsync(call.Caller, cancellationToken) is { } gone
                ? new McpWaited<T>(default, gone)
                : new McpWaited<T>(value, null);
        }
        finally
        {
            accessState.Changed -= OnAccessChanged;
            grants.Changed -= OnAccessChanged;
            await EndAsync(ended, waiting);
        }
    }

    /// <summary>The refusal of a client whose access a person took away: revoked, replaced or switched off.</summary>
    public static CallToolResult AccessRemoved(string? operationId = null) => McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
        "The access of this client was removed or replaced." + (operationId is null ? "" : $" {operationId} did no work."),
        operationId is null ? null : new { operationId });

    private async Task<CallToolResult?> RefuseWithoutAccessAsync(McpCaller caller, CancellationToken cancellationToken) =>
        !accessState.Enabled ? McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, "A person switched off AI access.")
        : await grants.GetActiveAsync(caller.GrantId, cancellationToken) is null ? AccessRemoved()
        : null;

    /// <summary>
    /// One progress message, on the stream of this call: <see cref="McpToolCall.Server"/> is the server of the request. A message
    /// that fails does not end the wait; a dropped connection does, through the token of the call.
    /// </summary>
    private async Task ReportAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        if (call.ProgressToken is not { } token)
            return;
        try
        {
            var waited = clock.GetUtcNow() - call.StartedAt;
            await call.Server.NotifyProgressAsync(token, new ProgressNotificationValue { Progress = (float)waited.TotalSeconds, Message = "Waiting." }, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client dropped the call; the wait ends by the same token.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not send a progress message to {ClientId}; the call goes on waiting", call.Caller.ClientId);
        }
    }

    /// <summary>Ends a wait that still runs and watches it end, so its subscriptions are gone when the call answers.</summary>
    private async Task EndAsync(CancellationTokenSource ended, Task? waiting)
    {
        await ended.CancelAsync();
        if (waiting is null)
            return;
        try
        {
            await waiting;
        }
        catch (OperationCanceledException)
        {
            // Asked for above, or the client dropped the call: that exception is already on its way.
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "A wait of a tool call failed while it ended");
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
