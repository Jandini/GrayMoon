using Microsoft.JSInterop;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Circuit-scoped client of GrayMoon Desktop's <c>SetMcpTokenVariable</c> and <c>ManageMcpClients</c> commands over the
/// WebView2 bridge: Desktop stores an agent token in the per-user environment variable of its client (or removes it), and
/// reads or changes GrayMoon's entry in the client's own configuration. The token goes from this
/// circuit to Desktop only; it is never written to a file, a log or the page. One request at a time; every call returns
/// an answer, a timeout or a missing bridge included.
/// </summary>
public sealed class DesktopMcpTokenClient(
    IJSRuntime jsRuntime,
    TimeProvider timeProvider,
    ILogger<DesktopMcpTokenClient> logger) : IMcpDesktop, IAsyncDisposable
{
    internal const string Command = "SetMcpTokenVariable";
    internal const string ManageCommand = "ManageMcpClients";
    internal const string NoDesktopMessage = "GrayMoon Desktop is not available, so nothing was changed.";

    /// <summary>Longer than two runs of a client's own command in Desktop (20 s each).</summary>
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(45);

    private readonly object _gate = new();
    private DotNetObjectReference<DesktopMcpTokenClient>? _bridgeRef;
    private (string Id, TaskCompletionSource<McpClientsReply> Reply)? _pending;
    private bool _disposed;

    /// <summary>Stores <paramref name="token"/> in <paramref name="variable"/>; an empty token removes it. Returns why it failed, or null.</summary>
    public async Task<string?> SetAsync(string variable, string token) =>
        (await SendAsync(Command, new { variable, token })).Error;

    public Task<McpClientsReply> ManageClientsAsync(string action, string? clientId = null) =>
        SendAsync(ManageCommand, new { action, client = clientId });

    private async Task<McpClientsReply> SendAsync(string command, object payload)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<McpClientsReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        DotNetObjectReference<DesktopMcpTokenClient> bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return new McpClientsReply("The page was closed.", null);
            if (_pending is not null)
                return new McpClientsReply("A change is still in progress.", null);
            _pending = (requestId, reply);
            bridgeRef = _bridgeRef ??= DotNetObjectReference.Create(this);
        }

        try
        {
            await jsRuntime.InvokeVoidAsync("graymoonDesktopBridge.registerPending", requestId, bridgeRef, "OnMcpTokenVariableResult");
            var posted = await jsRuntime.InvokeAsync<bool>("graymoonDesktopBridge.postCommand", command, payload, requestId);
            if (!posted)
            {
                Clear(requestId);
                return new McpClientsReply(NoDesktopMessage, null);
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning("{Command} could not be sent to GrayMoon Desktop: {Error}", command, ex.Message);
            Clear(requestId);
            return new McpClientsReply(NoDesktopMessage, null);
        }

        try
        {
            return await reply.Task.WaitAsync(ReplyTimeout, timeProvider);
        }
        catch (TimeoutException)
        {
            Clear(requestId);
            return new McpClientsReply("GrayMoon Desktop did not answer. Restart GrayMoon Desktop and try again.", null);
        }
    }

    [JSInvokable]
    public Task OnMcpTokenVariableResult(string id, bool success, string? message, IReadOnlyList<McpClientWireState>? clients)
    {
        TaskCompletionSource<McpClientsReply> reply;
        lock (_gate)
        {
            if (_pending is not { } pending || !string.Equals(pending.Id, id, StringComparison.Ordinal))
                return Task.CompletedTask;
            reply = pending.Reply;
            _pending = null;
        }

        reply.TrySetResult(new McpClientsReply(success ? null : message ?? "GrayMoon Desktop could not make the change.", clients));
        return Task.CompletedTask;
    }

    private void Clear(string requestId)
    {
        lock (_gate)
        {
            if (_pending is { } pending && pending.Id == requestId)
                _pending = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        DotNetObjectReference<DesktopMcpTokenClient>? bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending?.Reply.TrySetResult(new McpClientsReply("The page was closed.", null));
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
            logger.LogDebug(ex, "Dispose of the MCP token bridge skipped");
        }

        bridgeRef.Dispose();
    }
}
