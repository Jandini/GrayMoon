using GrayMoon.App.Services.Mcp;
using Microsoft.JSInterop;

namespace GrayMoon.App.Services.AgentSkills;

/// <param name="State">What Desktop reported; null when it could not be asked or did not answer.</param>
public sealed record DesktopAgentIntegrationReply(bool Success, string? Message, AgentIntegrationWireState? State);

/// <summary>
/// Circuit-scoped client of GrayMoon Desktop's agent integration commands (<c>GetAgentIntegration</c>,
/// <c>ManageAgentIntegration</c>) over the WebView2 bridge. Desktop installs, verifies and removes the user-level skill
/// folders; this only asks and waits for the answer, and hands every state it gets to
/// <see cref="AgentIntegrationStateStore"/> so the legacy Workspace copies follow. One request at a time; every call
/// returns a reply, a timeout or a missing bridge included.
/// </summary>
public sealed class DesktopAgentIntegrationClient(
    IJSRuntime jsRuntime,
    AgentIntegrationStateStore store,
    TimeProvider timeProvider,
    ILogger<DesktopAgentIntegrationClient> logger) : IAsyncDisposable
{
    internal const string GetCommand = "GetAgentIntegration";
    internal const string ManageCommand = "ManageAgentIntegration";
    internal const string NoAnswerMessage = "GrayMoon Desktop did not answer. Restart GrayMoon Desktop and try again.";

    /// <summary>An install copies a few files; the lock wait in Desktop is 10 s.</summary>
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private DotNetObjectReference<DesktopAgentIntegrationClient>? _bridgeRef;
    private (string Id, TaskCompletionSource<DesktopAgentIntegrationReply> Reply)? _pending;
    private bool _disposed;

    /// <summary>The state; <paramref name="refresh"/> looks at the folders again instead of Desktop's cached state.</summary>
    public Task<DesktopAgentIntegrationReply> GetAsync(bool refresh) =>
        SendAsync(GetCommand, new { refresh, mcpContract = McpToolContract.Version });

    /// <summary>install, repair or remove; no target means every folder an AI client found on this computer reads.</summary>
    public Task<DesktopAgentIntegrationReply> ManageAsync(string action, IReadOnlyList<string> targets) =>
        SendAsync(ManageCommand, new { action, targets, mcpContract = McpToolContract.Version });

    [JSInvokable]
    public async Task OnAgentIntegrationResult(string id, bool success, string? message, AgentIntegrationWireState? agentIntegration)
    {
        TaskCompletionSource<DesktopAgentIntegrationReply> reply;
        lock (_gate)
        {
            if (_pending is not { } pending || !string.Equals(pending.Id, id, StringComparison.Ordinal))
                return;
            reply = pending.Reply;
            _pending = null;
        }

        reply.TrySetResult(new DesktopAgentIntegrationReply(success, message, agentIntegration));
        try
        {
            await store.ReportAsync(agentIntegration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The agent integration state from GrayMoon Desktop could not be stored");
        }
    }

    private async Task<DesktopAgentIntegrationReply> SendAsync(string command, object payload)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<DesktopAgentIntegrationReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        DotNetObjectReference<DesktopAgentIntegrationClient> bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return new DesktopAgentIntegrationReply(false, "The page was closed.", null);
            if (_pending is not null)
                return new DesktopAgentIntegrationReply(false, "A change is still in progress.", null);
            _pending = (requestId, reply);
            bridgeRef = _bridgeRef ??= DotNetObjectReference.Create(this);
        }

        try
        {
            await jsRuntime.InvokeVoidAsync("graymoonDesktopBridge.registerPending", requestId, bridgeRef, "OnAgentIntegrationResult");
            var posted = await jsRuntime.InvokeAsync<bool>("graymoonDesktopBridge.postCommand", command, payload, requestId);
            if (!posted)
            {
                ClearPending(requestId);
                return new DesktopAgentIntegrationReply(false, "GrayMoon Desktop is not available.", null);
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "{Command} could not be sent to GrayMoon Desktop", command);
            ClearPending(requestId);
            return new DesktopAgentIntegrationReply(false, "GrayMoon Desktop is not available.", null);
        }

        try
        {
            return await reply.Task.WaitAsync(ReplyTimeout, timeProvider);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("{Command}: GrayMoon Desktop did not answer within {Timeout}", command, ReplyTimeout);
            ClearPending(requestId);
            await UnregisterAsync(requestId);
            return new DesktopAgentIntegrationReply(false, NoAnswerMessage, null);
        }
    }

    private void ClearPending(string requestId)
    {
        lock (_gate)
        {
            if (_pending is { } pending && pending.Id == requestId)
                _pending = null;
        }
    }

    private async Task UnregisterAsync(string requestId)
    {
        try
        {
            await jsRuntime.InvokeVoidAsync("graymoonDesktopBridge.unregisterPending", requestId);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Unregister of agent integration request {RequestId} skipped", requestId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        DotNetObjectReference<DesktopAgentIntegrationClient>? bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending?.Reply.TrySetResult(new DesktopAgentIntegrationReply(false, "The page was closed.", null));
            _pending = null;
            bridgeRef = _bridgeRef;
            _bridgeRef = null;
        }

        if (bridgeRef is null)
            return;

        try
        {
            await jsRuntime.InvokeVoidAsync("graymoonDesktopBridge.disposeAll", bridgeRef);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Dispose of the agent integration bridge skipped");
        }

        bridgeRef.Dispose();
    }
}
