using Microsoft.JSInterop;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Circuit-scoped client of GrayMoon Desktop's <c>SetMcpTokenVariable</c> command over the WebView2 bridge: Desktop
/// stores an agent token in the per-user environment variable of its client (or removes it). The token goes from this
/// circuit to Desktop only; it is never written to a file, a log or the page. One request at a time; every call returns
/// an answer, a timeout or a missing bridge included.
/// </summary>
public sealed class DesktopMcpTokenClient(
    IJSRuntime jsRuntime,
    TimeProvider timeProvider,
    ILogger<DesktopMcpTokenClient> logger) : IAsyncDisposable
{
    internal const string Command = "SetMcpTokenVariable";
    internal const string NoDesktopMessage = "GrayMoon Desktop is not available, so the token could not be stored.";
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private DotNetObjectReference<DesktopMcpTokenClient>? _bridgeRef;
    private (string Id, TaskCompletionSource<string?> Reply)? _pending;
    private bool _disposed;

    /// <summary>Stores <paramref name="token"/> in <paramref name="variable"/>; an empty token removes it. Returns why it failed, or null.</summary>
    public async Task<string?> SetAsync(string variable, string token)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        DotNetObjectReference<DesktopMcpTokenClient> bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return "The page was closed.";
            if (_pending is not null)
                return "A change is still in progress.";
            _pending = (requestId, reply);
            bridgeRef = _bridgeRef ??= DotNetObjectReference.Create(this);
        }

        try
        {
            await jsRuntime.InvokeVoidAsync("graymoonDesktopBridge.registerPending", requestId, bridgeRef, "OnMcpTokenVariableResult");
            var posted = await jsRuntime.InvokeAsync<bool>("graymoonDesktopBridge.postCommand", Command, new { variable, token }, requestId);
            if (!posted)
            {
                Clear(requestId);
                return NoDesktopMessage;
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning("{Command} could not be sent to GrayMoon Desktop: {Error}", Command, ex.Message);
            Clear(requestId);
            return NoDesktopMessage;
        }

        try
        {
            return await reply.Task.WaitAsync(ReplyTimeout, timeProvider);
        }
        catch (TimeoutException)
        {
            Clear(requestId);
            return "GrayMoon Desktop did not answer. Restart GrayMoon Desktop and try again.";
        }
    }

    [JSInvokable]
    public Task OnMcpTokenVariableResult(string id, bool success, string? message)
    {
        TaskCompletionSource<string?> reply;
        lock (_gate)
        {
            if (_pending is not { } pending || !string.Equals(pending.Id, id, StringComparison.Ordinal))
                return Task.CompletedTask;
            reply = pending.Reply;
            _pending = null;
        }

        reply.TrySetResult(success ? null : message ?? "GrayMoon Desktop could not store the token.");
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
            _pending?.Reply.TrySetResult("The page was closed.");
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
