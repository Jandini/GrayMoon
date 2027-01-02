using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

/// <summary>
/// Scrollable rendered-markdown host for Git Changes Preview. HTML is produced by
/// <see cref="Services.GitChanges.MarkdownProseDiffService"/> and applied via JS so Mermaid can
/// re-run after each content swap without fighting Blazor DOM ownership.
/// </summary>
public sealed partial class MarkdownDiffViewer
{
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

    private readonly string _elementId = $"markdown-diff-viewer-{Guid.NewGuid():N}";
    private DotNetObjectReference<MarkdownDiffViewer>? _dotNetRef;

    protected override string ElementId => _elementId;
    protected override string ScriptPath => "./Components/GitChanges/MarkdownDiffViewer.razor.js";

    protected override ValueTask<bool> InitAsync(IJSObjectReference module)
    {
        _dotNetRef = DotNetObjectReference.Create(this);
        return module.InvokeAsync<bool>("init", CancellationToken.None, _elementId, _dotNetRef);
    }

    protected override void OnDisposed()
    {
        _dotNetRef?.Dispose();
        _dotNetRef = null;
    }

    /// <summary>Invoked by the script when a link to a file is clicked.</summary>
    [JSInvokable]
    public Task OpenLinkAsync(string href) =>
        IsDisposed ? Task.CompletedTask : InvokeAsync(() => OnOpenLink.InvokeAsync(href));

    /// <summary>
    /// Shows a document. While the script loads this only notes it, and the last one that was asked for is shown when the
    /// script is there. When the script cannot be loaded the viewer says so itself.
    /// </summary>
    /// <param name="html">The rendered document.</param>
    /// <param name="headingId">Heading to scroll to once the document and its diagrams are drawn; null for none.</param>
    /// <param name="positionKey">
    /// Names the document shown (the Documents page passes its path). The viewer then keeps the scroll position per
    /// document: another document starts at the top, the same one again keeps its place. Null (the Changes
    /// preview): the scroll position is left as it is.
    /// </param>
    /// <param name="restorePosition">True for Back and Forward: a document shown before starts where it was left.</param>
    /// <param name="isolateDiagrams">
    /// The diagrams are drawn in a frame that can load nothing and are shown as images. False only for a document of the working tree:
    /// there a diagram may load what it names, and its links work.
    /// </param>
    public Task SetHtmlAsync(string html, string? headingId = null, string? positionKey = null, bool restorePosition = false, bool isolateDiagrams = true) =>
        AskForDocumentAsync("setHtml", _elementId, html ?? string.Empty, headingId, positionKey, restorePosition, isolateDiagrams);

    /// <summary>
    /// Shows a new version of the document on screen: only the blocks that changed are replaced, and the text the
    /// user reads does not move. <see cref="SetHtmlAsync"/> must have shown the document under the same name.
    /// </summary>
    /// <param name="isolateDiagrams">As for <see cref="SetHtmlAsync"/>.</param>
    /// <param name="isOtherVersion">The same file at another commit, and not a newer text of it: a selection does not hold it up.</param>
    /// <returns>
    /// False when the document does not show this version: another one was set meanwhile, the viewer is still loading, or the
    /// user has text selected that would be lost (<see cref="ScriptViewer.OnUpdateWanted"/> follows after the last two).
    /// </returns>
    public Task<bool> UpdateHtmlAsync(string html, string positionKey, bool isolateDiagrams = true, bool isOtherVersion = false) =>
        AskForUpdateAsync("updateHtml", _elementId, html, positionKey, isolateDiagrams, isOtherVersion);

    /// <summary>Scrolls the document that is shown to one of its headings.</summary>
    public Task ScrollToHeadingAsync(string headingId) => AskAboutDocumentAsync("scrollToHeading", _elementId, headingId);

    /// <param name="forgetPositions">True when the stored scroll positions belong to documents that are gone.</param>
    public Task ClearAsync(bool forgetPositions) => AskForDocumentAsync("clear", _elementId, forgetPositions);

    /// <summary>Changes the document zoom shared by every preview in the tab: "in", "out" or "reset" (100%).</summary>
    public Task ZoomAsync(string action) => AskAsync($"zoom {++_zooms}", "zoomPreview", action);

    /// <summary>Two steps are not one, so each click is a kind of its own.</summary>
    private int _zooms;
}
