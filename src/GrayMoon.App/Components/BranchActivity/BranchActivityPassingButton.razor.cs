using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>
/// A button that goes when it did its work. The focus would go with it, and the next Enter would be a key of the map. So one that has the focus
/// stays, and does nothing more, until the focus is on what came in its place. For somebody who did not have the focus on it nothing moves.
/// </summary>
public sealed partial class BranchActivityPassingButton(ILogger<BranchActivityPassingButton> logger)
{
    [Parameter, EditorRequired] public string Text { get; set; } = "";
    [Parameter] public string? Title { get; set; }

    /// <summary>There is something to click for.</summary>
    [Parameter, EditorRequired] public bool IsNeeded { get; set; }

    /// <summary>It was clicked, and the answer is not there yet.</summary>
    [Parameter] public bool IsBusy { get; set; }

    [Parameter, EditorRequired] public EventCallback OnClick { get; set; }

    /// <summary>What gets the focus when the button goes. Asked after it was rendered.</summary>
    [Parameter, EditorRequired] public Func<ElementReference> Next { get; set; } = null!;

    private string _text = "";
    private bool _hasFocus;
    private bool _isPassing;

    protected override void OnParametersSet()
    {
        if (IsNeeded)
            _text = Text;
    }

    internal void OnFocusChanged(bool hasFocus) => _hasFocus = hasFocus;

    private Task ClickAsync() => IsBusy || !IsNeeded ? Task.CompletedTask : OnClick.InvokeAsync();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (IsNeeded || IsBusy || !_hasFocus || _isPassing)
            return;
        _isPassing = true;
        try
        {
            await Next().FocusAsync();
        }
        catch (Exception ex) when (ex is JSException || BranchActivityScript.IsGone(ex))
        {
            logger.LogDebug(ex, "Branch Activity: the focus could not go on, because the page or the element is gone");
        }

        _isPassing = false;
        _hasFocus = false;
        StateHasChanged();
    }
}
