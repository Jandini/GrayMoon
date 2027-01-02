using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

public enum ViewerState
{
    Loading,
    Ready,
    Failed,
}

/// <summary>
/// A viewer whose content a script draws. Its script can take any time to load, so what is asked of the viewer meanwhile is noted
/// and sent when the script is there; of each kind only the last one. A caller never waits for the script. A script that cannot
/// be loaded, and a document that cannot be shown then, are said in the place of the document (<see cref="ViewerStatus"/>).
/// </summary>
public abstract class ScriptViewer : ComponentBase, IAsyncDisposable
{
    [Inject] private IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] private ILogger<ScriptViewer> Logger { get; set; } = default!;

    /// <summary>
    /// Raised when a newer text that was refused, because text was selected or because the viewer was still loading, can be shown now.
    /// </summary>
    [Parameter] public EventCallback OnUpdateWanted { get; set; }

    private const string DocumentKind = "document";

    private readonly List<(string Kind, Func<Task> Send)> _asked = [];
    private IJSObjectReference? _module;
    private int _documentVersion;

    /// <summary>A newer text was refused, because the viewer was still loading.</summary>
    private bool _isUpdateOwed;

    protected ViewerState State { get; private set; }

    /// <summary>The script is there, but not the document that was asked for while it loaded: nobody waits for that call any more.</summary>
    protected bool IsDocumentMissing { get; private set; }

    protected bool IsDisposed { get; private set; }

    protected abstract string ElementId { get; }

    /// <summary>The script beside the component. It has init, clear and dispose for an element id.</summary>
    protected abstract string ScriptPath { get; }

    /// <summary>
    /// Calls the script's init. With an explicit token, because a call without one is given up after a minute: loading takes as
    /// long as it takes.
    /// </summary>
    /// <returns>False when the element is not in the page.</returns>
    protected abstract ValueTask<bool> InitAsync(IJSObjectReference module);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || IsDisposed)
            return;

        try
        {
            var module = await JSRuntime.InvokeAsync<IJSObjectReference>("import", CancellationToken.None, ScriptPath);
            if (IsDisposed)
            {
                await module.DisposeAsync();
                return;
            }

            _module = module;
            var isCreated = await InitAsync(module);
            if (IsDisposed)
                return;
            if (!isCreated)
                throw new InvalidOperationException("The element of the viewer is not in the page.");
        }
        catch (JSDisconnectedException)
        {
            // Circuit already gone - nothing to initialize.
            return;
        }
        catch (Exception ex)
        {
            if (IsDisposed)
                return;

            Logger.LogError(ex, "The viewer {Viewer} could not be started", GetType().Name);
            State = ViewerState.Failed;
            _asked.Clear();
            StateHasChanged();
            return;
        }

        await StartAsync();
    }

    /// <summary>
    /// The script is there. Everything that was asked for is sent in this turn of the dispatcher, so a later question cannot
    /// come before it. One that fails is only that call: the viewer stays, and the next document is shown in it.
    /// </summary>
    private async Task StartAsync()
    {
        var (asked, version) = (_asked.ToList(), _documentVersion);
        _asked.Clear();
        State = ViewerState.Ready;
        StateHasChanged();
        await Task.WhenAll(asked.Select(a => SendAsync(a.Kind, a.Send)));
        if (!IsDisposed && _isUpdateOwed)
        {
            _isUpdateOwed = false;
            await OnUpdateWanted.InvokeAsync();
        }

        async Task SendAsync(string kind, Func<Task> send)
        {
            try
            {
                await send();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "What was asked of the viewer {Viewer} while it loaded could not be done: {Kind}", GetType().Name, kind);
                if (kind != DocumentKind || IsDisposed || version != _documentVersion)
                    return;
                IsDocumentMissing = true;
                StateHasChanged();
            }
        }
    }

    /// <summary>Shows another document, or none. It replaces the one that waits, with everything that was asked about that one.</summary>
    protected Task AskForDocumentAsync(string jsFunction, params object?[] args)
    {
        _documentVersion++;
        _asked.RemoveAll(a => a.Kind == nameof(AskAboutDocumentAsync));
        if (IsDocumentMissing)
        {
            IsDocumentMissing = false;
            StateHasChanged();
        }

        return AskAsync(DocumentKind, jsFunction, args);
    }

    /// <summary>Something in the document that is shown or waits, for example one of its headings.</summary>
    protected Task AskAboutDocumentAsync(string jsFunction, params object?[] args) => AskAsync(nameof(AskAboutDocumentAsync), jsFunction, args);

    /// <summary>Sends the call now, or when the script is there. A waiting call of the same kind is replaced.</summary>
    protected Task AskAsync(string kind, string jsFunction, params object?[] args)
    {
        if (IsDisposed || State == ViewerState.Failed)
            return Task.CompletedTask;

        if (State == ViewerState.Ready)
            return CallAsync(jsFunction, args);

        _asked.RemoveAll(a => a.Kind == kind);
        _asked.Add((kind, () => CallAsync(jsFunction, args)));
        return Task.CompletedTask;
    }

    /// <summary>With an explicit token, as every call here: one without is given up after a minute, and a document can take longer to draw.</summary>
    private async Task CallAsync(string jsFunction, object?[] args)
    {
        try
        {
            await _module!.InvokeVoidAsync(jsFunction, CancellationToken.None, args);
        }
        catch (JSDisconnectedException)
        {
            // Circuit already gone.
        }
        catch (InvalidOperationException)
        {
            // Circuit tearing down mid-call.
        }
    }

    /// <summary>A question the script answers with yes or no. Only for a viewer that is ready.</summary>
    protected async Task<bool> QueryAsync(bool withoutCircuit, string jsFunction, params object?[] args)
    {
        try
        {
            return await _module!.InvokeAsync<bool>(jsFunction, CancellationToken.None, args);
        }
        catch (JSDisconnectedException)
        {
            // Circuit already gone.
        }
        catch (InvalidOperationException)
        {
            // Circuit tearing down mid-call.
        }

        return withoutCircuit;
    }

    /// <summary>A newer text of the document on screen. False when the viewer does not show it; the page is asked again when it can.</summary>
    protected Task<bool> AskForUpdateAsync(string jsFunction, params object?[] args)
    {
        if (!IsDisposed && State == ViewerState.Ready)
            return QueryAsync(withoutCircuit: false, jsFunction, args);

        _isUpdateOwed = true;
        return Task.FromResult(false);
    }

    /// <summary>Invoked by the script when the selection that held up a newer text is gone.</summary>
    [JSInvokable]
    public Task ResumeUpdateAsync() =>
        IsDisposed ? Task.CompletedTask : InvokeAsync(() => OnUpdateWanted.InvokeAsync());

    public Task ClearAsync() => AskForDocumentAsync("clear", ElementId);

    /// <summary>Moves to the next change. False when already on the last one and <paramref name="wrap"/> is off.</summary>
    public Task<bool> GoToNextChangeAsync(bool wrap = false) => StepChangeAsync("goToNextChange", wrap);

    /// <summary>Moves to the previous change. False when already on the first one and <paramref name="wrap"/> is off.</summary>
    public Task<bool> GoToPreviousChangeAsync(bool wrap = false) => StepChangeAsync("goToPreviousChange", wrap);

    /// <summary>
    /// In a viewer that failed there is no change to go to, and the walk goes on to the next file. While the script loads it
    /// stays in the file, which is not on screen yet.
    /// </summary>
    private Task<bool> StepChangeAsync(string jsFunction, bool wrap) =>
        IsDisposed || State != ViewerState.Ready
            ? Task.FromResult(State != ViewerState.Failed)
            : QueryAsync(withoutCircuit: true, jsFunction, ElementId, wrap);

    public async ValueTask DisposeAsync()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        _asked.Clear();
        if (_module is { } module)
        {
            // Nobody waits for the end of a viewer that is gone, so this call keeps the limit of a minute.
            await EndAsync(() => module.InvokeVoidAsync("dispose", ElementId));
            await EndAsync(module.DisposeAsync);
        }

        OnDisposed();

        async Task EndAsync(Func<ValueTask> end)
        {
            try
            {
                await end();
            }
            catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                // The circuit is gone or ends, and the page with it.
            }
            catch (JSException ex)
            {
                Logger.LogWarning(ex, "The viewer {Viewer} could not be ended in the browser", GetType().Name);
            }
        }
    }

    protected virtual void OnDisposed()
    {
    }
}
