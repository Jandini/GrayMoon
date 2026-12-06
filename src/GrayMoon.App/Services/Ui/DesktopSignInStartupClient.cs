using Microsoft.JSInterop;

namespace GrayMoon.App.Services.Ui;

/// <summary>What GrayMoon Desktop reports for "Start GrayMoon when I sign in".</summary>
public enum DesktopSignInStartupStatus
{
    /// <summary>Desktop is not an installed copy (a dev build), so it cannot register itself.</summary>
    NotInstalled,
    Off,
    On,

    /// <summary>Registered, but turned off in Task Manager or Windows Settings.</summary>
    TurnedOffInWindows,
}

/// <param name="Status">The state Windows holds; null when Desktop could not read it.</param>
/// <param name="StartsAnotherCopy">The registered entry starts another GrayMoon Desktop (an older path or a dev build).</param>
public sealed record DesktopSignInStartupReply(bool Success, string? Message, DesktopSignInStartupStatus? Status, bool StartsAnotherCopy);

/// <summary>The <c>signInStartup</c> object of a Desktop reply.</summary>
public sealed class DesktopSignInStartupWireState
{
    public string? Status { get; set; }
    public bool StartsAnotherCopy { get; set; }
}

/// <summary>
/// Circuit-scoped client of GrayMoon Desktop's sign-in startup commands (<c>GetSignInStartup</c>,
/// <c>SetSignInStartup</c>) over the WebView2 bridge. Desktop owns the Windows registry values; this only asks and
/// waits for the answer. One request at a time; every call returns a reply, a timeout or a missing bridge included.
/// </summary>
public sealed class DesktopSignInStartupClient(
    IJSRuntime jsRuntime,
    TimeProvider timeProvider,
    ILogger<DesktopSignInStartupClient> logger) : IAsyncDisposable
{
    internal const string GetCommand = "GetSignInStartup";
    internal const string SetCommand = "SetSignInStartup";
    internal const string NoAnswerMessage = "GrayMoon Desktop did not answer. Restart GrayMoon Desktop and try again.";
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private DotNetObjectReference<DesktopSignInStartupClient>? _bridgeRef;
    private (string Id, TaskCompletionSource<DesktopSignInStartupReply> Reply)? _pending;
    private bool _disposed;

    public Task<DesktopSignInStartupReply> GetAsync() => SendAsync(GetCommand, new { });

    public Task<DesktopSignInStartupReply> SetAsync(bool enabled) => SendAsync(SetCommand, new { enabled });

    [JSInvokable]
    public Task OnSignInStartupResult(string id, bool success, string? message, DesktopSignInStartupWireState? signInStartup)
    {
        TaskCompletionSource<DesktopSignInStartupReply> reply;
        lock (_gate)
        {
            if (_pending is not { } pending || !string.Equals(pending.Id, id, StringComparison.Ordinal))
                return Task.CompletedTask;
            reply = pending.Reply;
            _pending = null;
        }

        var status = signInStartup?.Status is { } raw && Enum.TryParse<DesktopSignInStartupStatus>(raw, ignoreCase: false, out var parsed)
            ? parsed
            : (DesktopSignInStartupStatus?)null;
        if (success && status is null)
        {
            logger.LogWarning("Sign-in startup reply without a known state: {Status}", signInStartup?.Status);
            reply.TrySetResult(new DesktopSignInStartupReply(false, "GrayMoon Desktop sent an answer this version does not understand.", null, false));
            return Task.CompletedTask;
        }

        reply.TrySetResult(new DesktopSignInStartupReply(success, message, status, signInStartup?.StartsAnotherCopy == true));
        return Task.CompletedTask;
    }

    private async Task<DesktopSignInStartupReply> SendAsync(string command, object payload)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<DesktopSignInStartupReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        DotNetObjectReference<DesktopSignInStartupClient> bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return new DesktopSignInStartupReply(false, "The page was closed.", null, false);
            if (_pending is not null)
                return new DesktopSignInStartupReply(false, "A change is still in progress.", null, false);
            _pending = (requestId, reply);
            bridgeRef = _bridgeRef ??= DotNetObjectReference.Create(this);
        }

        try
        {
            await jsRuntime.InvokeVoidAsync("graymoonDesktopBridge.registerPending", requestId, bridgeRef, "OnSignInStartupResult");
            var posted = await jsRuntime.InvokeAsync<bool>("graymoonDesktopBridge.postCommand", command, payload, requestId);
            if (!posted)
            {
                ClearPending(requestId);
                return new DesktopSignInStartupReply(false, "GrayMoon Desktop is not available.", null, false);
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "{Command} could not be sent to GrayMoon Desktop", command);
            ClearPending(requestId);
            return new DesktopSignInStartupReply(false, "GrayMoon Desktop is not available.", null, false);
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
            return new DesktopSignInStartupReply(false, NoAnswerMessage, null, false);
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
            logger.LogDebug(ex, "Unregister of sign-in startup request {RequestId} skipped", requestId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        DotNetObjectReference<DesktopSignInStartupClient>? bridgeRef;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending?.Reply.TrySetResult(new DesktopSignInStartupReply(false, "The page was closed.", null, false));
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
            logger.LogDebug(ex, "Dispose of the sign-in startup bridge skipped");
        }

        bridgeRef.Dispose();
    }
}
