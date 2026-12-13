using System.Diagnostics;
using System.Text.Json;
using GrayMoon.Abstractions.Logging;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Serilog.Context;

namespace GrayMoon.App.Services.Worker;

/// <summary>Sends commands to the worker via SignalR and awaits responses.</summary>
public interface IWorkerBridge
{
    bool IsWorkerConnected { get; }

    /// <summary>
    /// Null when the Worker can run normal commands; otherwise the user-facing reason (not connected, or a Worker
    /// version that does not match this App). Lets an operation refuse before it changes anything.
    /// </summary>
    string? GetUnavailableReason() => IsWorkerConnected ? null : WorkerBridge.NotConnectedMessage;

    Task<WorkerCommandResponse> SendCommandAsync(string command, object args, CancellationToken cancellationToken = default);
}

public sealed class WorkerBridge(
    IHubContext<WorkerHub> hubContext,
    WorkerConnectionTracker connectionTracker,
    WorkerCommandCancelSender cancelSender,
    IOptions<WorkerBridgeOptions> options,
    ILogger<WorkerBridge> logger,
    TimeProvider? timeProvider = null,
    WorkerCommandActivity? activity = null) : IWorkerBridge
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    internal const string NotConnectedMessage = "Worker not connected. Start the GrayMoon Worker to sync repositories.";

    private readonly TimeSpan _commandTimeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.CommandTimeoutSeconds));

    public bool IsWorkerConnected => connectionTracker.GetWorkerConnectionId() != null;

    public string? GetUnavailableReason()
    {
        if (connectionTracker.GetWorkerConnectionId() is null)
            return NotConnectedMessage;
        return connectionTracker.State == WorkerConnectionState.VersionMismatch
            ? WorkerVersionPolicy.MismatchMessage(connectionTracker.WorkerSemVer, connectionTracker.AppSemVer)
            : connectionTracker.InstallDamage is { } damage ? WorkerVersionPolicy.DamagedInstallMessage(damage) : null;
    }

    private void EndSelfUpdateIfStillConnected()
    {
        // A failed SelfUpdate while the worker is already offline is the install stopping the
        // service (or FailAll on disconnect) - keep the in-progress flag so the disconnect is
        // treated as installing, not as an unexpected offline.
        if (connectionTracker.State != WorkerConnectionState.Offline)
            connectionTracker.EndSelfUpdate();
    }

    public async Task<WorkerCommandResponse> SendCommandAsync(string command, object args, CancellationToken cancellationToken = default)
    {
        var connectionId = connectionTracker.GetWorkerConnectionId();
        if (string.IsNullOrEmpty(connectionId))
            return new WorkerCommandResponse(false, null, NotConnectedMessage);

        // Version lock: a Worker with a different GrayMoon version only runs the update and diagnostics commands.
        if (connectionTracker.State == WorkerConnectionState.VersionMismatch && !WorkerVersionPolicy.IsAllowedOnVersionMismatch(command))
        {
            logger.LogDebug(
                "Refused {Command}: Worker version {WorkerVersion} does not match App version {AppVersion}",
                command, connectionTracker.WorkerSemVer, connectionTracker.AppSemVer);
            return new WorkerCommandResponse(false, null, WorkerVersionPolicy.MismatchMessage(connectionTracker.WorkerSemVer, connectionTracker.AppSemVer));
        }

        // A damaged install fails every repository call one by one; refuse once with the reinstall message instead.
        if (connectionTracker.InstallDamage is { } damage && !WorkerVersionPolicy.IsAllowedOnVersionMismatch(command))
        {
            logger.LogDebug("Refused {Command}: the Worker install is damaged ({Damage})", command, damage);
            return new WorkerCommandResponse(false, null, WorkerVersionPolicy.DamagedInstallMessage(damage));
        }

        var isSelfUpdate = command == WorkerHubMethods.SelfUpdate;
        if (isSelfUpdate)
            connectionTracker.BeginSelfUpdate();

        // Counted until the method returns, so the Worker badge shows activity for every command the App waits on.
        using var inFlight = activity?.Begin();

        var requestId = Guid.NewGuid().ToString("N");
        var operationId = GrayMoonOperationContext.Current;
        var argsJson = args != null ? JsonSerializer.SerializeToElement(args) : (JsonElement?)null;

        var sink = TerminalSinkContext.Current;

        using var timeoutCts = new CancellationTokenSource(_commandTimeout, _time);

        // The command timeout is an inactivity bound, not a total one: every line the Worker streams back (git clone
        // progress, for one) proves the command is alive and restarts the window. A huge clone can therefore take
        // as long as it needs, while a Worker that goes silent for the whole window is still failed.
        void OnLine(WorkerCommandStreamLine line)
        {
            try
            {
                timeoutCts.CancelAfter(_commandTimeout);
            }
            catch (ObjectDisposedException)
            {
                // The call already finished.
            }

            sink?.Append(line);
        }

        Action<WorkerCommandStreamLine> onLine = OnLine;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        // Delivery classification (coordinator contract, section 6): a command that failed before it was sent changed
        // nothing; one that was sent and never answered (connection lost, timeout, cancel after the send) may have
        // run, so the operation on this flow is told and a failure becomes Unknown. "Sent" is SignalR's SendAsync
        // returning: the App cannot see the Worker receive it without a Worker change, so this errs toward Unknown.
        var operation = Jobs.OperationAmbient.Current;
        var sent = false;
        var task = WorkerResponseDelivery.WaitAsync(requestId, linkedCts.Token, onLine, connectionId, onLost: () => operation?.MarkReplyLost());
        var sw = Stopwatch.StartNew();

        using var requestProp = LogContext.PushProperty(GrayMoonLogProperties.RequestId, requestId);
        using var operationProp = operationId is null
            ? null
            : LogContext.PushProperty(GrayMoonLogProperties.OperationId, operationId);
        try
        {
            await hubContext.Clients.Client(connectionId).SendAsync(
                WorkerHubMethods.RequestCommand, requestId, command, argsJson, operationId, cancellationToken);
            sent = true;
            logger.LogDebug("Sent RequestCommand: {RequestId}, {Command}", requestId, command);
            var response = await task;
            sw.Stop();
            if (!response.Success)
            {
                logger.LogWarning(
                    "Worker command {Command} ({RequestId}) failed: {Error}",
                    command, requestId, response.Error);
            }
            else
            {
                logger.LogDebug(
                    "Worker command {Command} ({RequestId}) completed in {ElapsedMs}ms",
                    command, requestId, sw.ElapsedMilliseconds);
            }

            if (isSelfUpdate && !response.Success)
                EndSelfUpdateIfStillConnected();
            return response;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Overall command timeout, not a caller-initiated cancellation: notify the worker to stop
            // work on this request, then fail fast with a normal response instead of throwing - callers
            // across the app already handle a false/error WorkerCommandResponse, so no call-site changes
            // are needed to get this "fail fast, let the user retry" behavior everywhere.
            cancelSender.NotifyCancel(requestId);
            if (sent)
                operation?.MarkReplyLost();
            logger.LogWarning(
                "Worker command {Command} ({RequestId}) timed out: no response or output for {TimeoutSeconds}s",
                command, requestId, _commandTimeout.TotalSeconds);
            if (isSelfUpdate)
                EndSelfUpdateIfStillConnected();
            return new WorkerCommandResponse(false, null, $"Worker command timed out: no response or output for {_commandTimeout.TotalSeconds:0}s.");
        }
        catch (OperationCanceledException)
        {
            // WaitAsync cancel registration also notifies the worker; send here too in case
            // RequestCommand was delivered before SendAsync observed cancellation.
            cancelSender.NotifyCancel(requestId);
            if (sent)
                operation?.MarkReplyLost();
            logger.LogDebug("Worker command {Command} ({RequestId}) cancelled", command, requestId);
            if (isSelfUpdate)
                EndSelfUpdateIfStillConnected();
            throw;
        }
        catch (Exception ex)
        {
            WorkerResponseDelivery.Fail(requestId, ex);
            logger.LogError(ex, "Failed to send command {Command} ({RequestId}) to worker", command, requestId);
            if (isSelfUpdate)
                EndSelfUpdateIfStillConnected();
            return new WorkerCommandResponse(false, null, ex.Message);
        }
    }
}
