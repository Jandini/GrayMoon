using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

/// <summary>
/// Scrollable rendered-markdown host for Git Changes Preview. HTML is produced by
/// <see cref="Services.GitChanges.MarkdownProseDiffService"/> and applied via JS so Mermaid can
/// re-run after each content swap without fighting Blazor DOM ownership.
/// </summary>
public sealed partial class MarkdownDiffViewer : IAsyncDisposable
{
    [Inject] private IJSRuntime JSRuntime { get; set; } = default!;

    [Parameter] public string? FileName { get; set; }
    [Parameter] public string SideLabel { get; set; } = string.Empty;

    /// <summary>Repository-relative path of the file shown; the tooltip of the file name.</summary>
    [Parameter] public string? FilePath { get; set; }

    /// <summary>
    /// Raised with the link as written when a link to a file is clicked, in the document or in a diagram.
    /// Links with a scheme and links to a heading of the same document are handled by the script.
    /// </summary>
    [Parameter] public EventCallback<string> OnOpenLink { get; set; }

    /// <summary>Shows the Back button of the header.</summary>
    [Parameter] public bool CanGoBack { get; set; }

    [Parameter] public EventCallback OnGoBack { get; set; }

    /// <summary>
    /// Raised when an update that <see cref="UpdateHtmlAsync"/> refused because of selected text can be shown now.
    /// </summary>
    [Parameter] public EventCallback OnUpdateWanted { get; set; }

    private readonly string _elementId = $"markdown-diff-viewer-{Guid.NewGuid():N}";
    private IJSObjectReference? _module;
    private DotNetObjectReference<MarkdownDiffViewer>? _dotNetRef;
    private bool _initialized;
    private bool _disposed;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _disposed)
        {
            return;
        }

        try
        {
            _module = await JSRuntime.InvokeAsync<IJSObjectReference>(
                "import", "./Components/GitChanges/MarkdownDiffViewer.razor.js");
            _dotNetRef = DotNetObjectReference.Create(this);
            _initialized = await _module.InvokeAsync<bool>("init", _elementId, _dotNetRef);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>Invoked by the script when a link to a file is clicked.</summary>
    [JSInvokable]
    public Task OpenLinkAsync(string href) =>
        _disposed ? Task.CompletedTask : InvokeAsync(() => OnOpenLink.InvokeAsync(href));

    /// <summary>Invoked by the script when the selection that held up an update is gone.</summary>
    [JSInvokable]
    public Task ResumeUpdateAsync() =>
        _disposed ? Task.CompletedTask : InvokeAsync(() => OnUpdateWanted.InvokeAsync());

    /// <param name="html">The rendered document.</param>
    /// <param name="headingId">Heading to scroll to once the document and its diagrams are drawn; null for none.</param>
    /// <param name="positionKey">
    /// Names the document shown (the Documents page passes its path). The viewer then keeps the scroll position per
    /// document: another document starts at the top, the same one again keeps its place. Null (the Changes
    /// preview): the scroll position is left as it is.
    /// </param>
    /// <param name="restorePosition">True for Back and Forward: a document shown before starts where it was left.</param>
    public async Task SetHtmlAsync(string html, string? headingId = null, string? positionKey = null, bool restorePosition = false)
    {
        if (!await EnsureReadyAsync())
        {
            return;
        }

        try
        {
            await _module!.InvokeVoidAsync("setHtml", _elementId, html ?? string.Empty, headingId, positionKey, restorePosition);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Shows a new version of the document on screen: only the blocks that changed are replaced, and the text the
    /// user reads does not move. <see cref="SetHtmlAsync"/> must have shown the document under the same name.
    /// </summary>
    /// <returns>
    /// False when the document does not show this version: another one was set meanwhile, or the user has text
    /// selected that would be lost (<see cref="OnUpdateWanted"/> follows when the selection is gone).
    /// </returns>
    public async Task<bool> UpdateHtmlAsync(string html, string positionKey)
    {
        if (!await EnsureReadyAsync())
        {
            return false;
        }

        try
        {
            return await _module!.InvokeAsync<bool>("updateHtml", _elementId, html, positionKey);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        return false;
    }

    /// <summary>Scrolls the document that is shown to one of its headings.</summary>
    public async Task ScrollToHeadingAsync(string headingId)
    {
        if (!await EnsureReadyAsync())
        {
            return;
        }

        try
        {
            await _module!.InvokeVoidAsync("scrollToHeading", _elementId, headingId);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <param name="forgetPositions">True when the stored scroll positions belong to documents that are gone.</param>
    public async Task ClearAsync(bool forgetPositions = false)
    {
        if (!await EnsureReadyAsync())
        {
            return;
        }

        try
        {
            await _module!.InvokeVoidAsync("clear", _elementId, forgetPositions);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>Changes the document zoom shared by every preview in the tab: "in", "out" or "reset" (100%).</summary>
    public async Task ZoomAsync(string action)
    {
        if (!await EnsureReadyAsync())
        {
            return;
        }

        try
        {
            await _module!.InvokeVoidAsync("zoomPreview", action);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>Moves to the next change. False when already on the last one and <paramref name="wrap"/> is off.</summary>
    public Task<bool> GoToNextChangeAsync(bool wrap = false) => StepChangeAsync("goToNextChange", wrap);

    /// <summary>Moves to the previous change. False when already on the first one and <paramref name="wrap"/> is off.</summary>
    public Task<bool> GoToPreviousChangeAsync(bool wrap = false) => StepChangeAsync("goToPreviousChange", wrap);

    private async Task<bool> StepChangeAsync(string jsFunction, bool wrap)
    {
        if (!await EnsureReadyAsync())
        {
            return true;
        }

        try
        {
            return await _module!.InvokeAsync<bool>(jsFunction, _elementId, wrap);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        return true;
    }

    private async Task<bool> EnsureReadyAsync()
    {
        if (_disposed)
        {
            return false;
        }

        for (var attempt = 0; (!_initialized || _module == null) && attempt < 20 && !_disposed; attempt++)
        {
            await Task.Delay(25);
        }

        return _initialized && _module != null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_module != null)
        {
            try
            {
                await _module.InvokeVoidAsync("dispose", _elementId);
                await _module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        _dotNetRef?.Dispose();
        _dotNetRef = null;
    }
}
