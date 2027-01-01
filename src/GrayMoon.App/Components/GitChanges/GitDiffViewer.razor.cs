using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

public enum GitDiffViewMode
{
    SideBySide,
    Inline,
}

public sealed record GitDiffViewerOptions(bool WordWrap = false, bool IgnoreWhitespace = false);

/// <summary>
/// Thin Blazor wrapper around a single, kept-alive Monaco diff editor instance. Replaces its models on
/// each <see cref="SetDiffAsync"/> call rather than creating a new editor per file. First release uses
/// the built-in <c>vs-dark</c> theme unmodified, read-only, per the initial rollout requirements - theme
/// selection is encapsulated entirely in <c>GitDiffViewer.razor.js</c> so a future <c>graymoon-dark</c>
/// theme only requires changing that file.
/// </summary>
public sealed partial class GitDiffViewer
{
    [Parameter] public string? FileName { get; set; }
    [Parameter] public string OriginalSideLabel { get; set; } = "(Index)";
    [Parameter] public string ModifiedSideLabel { get; set; } = "(Working Tree)";

    private readonly string _elementId = $"git-diff-viewer-{Guid.NewGuid():N}";
    private readonly string _originalHeaderId = $"git-diff-header-original-{Guid.NewGuid():N}";
    private readonly string _headersRowId = $"git-diff-headers-{Guid.NewGuid():N}";

    private DotNetObjectReference<GitDiffViewer>? _dotNetRef;

    protected override string ElementId => _elementId;
    protected override string ScriptPath => "./Components/GitChanges/GitDiffViewer.razor.js";

    protected override ValueTask<bool> InitAsync(IJSObjectReference module)
    {
        _dotNetRef = DotNetObjectReference.Create(this);
        return module.InvokeAsync<bool>("init", CancellationToken.None, _elementId, new
        {
            renderSideBySide = true,
            originalHeaderId = _originalHeaderId,
            headersRowId = _headersRowId,
        }, _dotNetRef);
    }

    protected override void OnDisposed()
    {
        _dotNetRef?.Dispose();
        _dotNetRef = null;
    }

    /// <summary>
    /// Shows the document. While Monaco loads this only notes it, and the last one that was asked for is shown when the
    /// editor is there: a caller does not wait for Monaco. When Monaco cannot be loaded the viewer says so itself.
    /// </summary>
    /// <param name="revealLast">Lands on the last change instead of the first once the diff is computed.</param>
    /// <param name="keepPlace">The document is another text of the file on screen: it stays at the lines that are read, and no change is gone to.</param>
    public Task SetDiffAsync(GitDiffDocument document, bool revealLast = false, bool keepPlace = false) =>
        AskForDocumentAsync(
            "setDiff",
            _elementId,
            document.OriginalContent ?? string.Empty,
            document.ModifiedContent ?? string.Empty,
            document.LanguageId ?? "plaintext",
            revealLast,
            keepPlace);

    /// <summary>
    /// Shows a newer text of the file on screen, at the lines that are read. While text is selected it is not shown, because the selection
    /// would be lost: <see cref="ScriptViewer.OnUpdateWanted"/> follows when nothing is selected any more, and the text that is the newest by then is shown.
    /// </summary>
    /// <returns>False when the editor does not show this text.</returns>
    public Task<bool> UpdateDiffAsync(GitDiffDocument document) =>
        AskForUpdateAsync(
            "updateDiff",
            _elementId,
            document.OriginalContent ?? string.Empty,
            document.ModifiedContent ?? string.Empty,
            document.LanguageId ?? "plaintext");

    public Task SetViewModeAsync(GitDiffViewMode mode) =>
        AskAsync("view mode", "setViewMode", _elementId, mode == GitDiffViewMode.SideBySide ? "side-by-side" : "inline");

    public Task SetOptionsAsync(GitDiffViewerOptions options) =>
        AskAsync("options", "setOptions", _elementId, new { wordWrap = options.WordWrap, ignoreWhitespace = options.IgnoreWhitespace });
}
