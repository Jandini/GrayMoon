using GrayMoon.Common.Manifest;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// The tickbox "Exclude build output" while a Workspace dialog is open: what is stored and what the person chose. Without a
/// stored value it starts unticked, and turning on Use CodeGraph ticks it once; the person sees that before the save.
/// </summary>
public sealed class CodeGraphBuildOutputChoice(WorkspaceSwitchSetting? stored = null)
{
    public const string TrackedFileNote =
        "Saved for this computer, but it changes codegraph.json, which Git tracks. Do not commit that change unless the team wants it.";

    private readonly bool? _stored = stored?.Effective.Value;
    private bool _isChosen;

    public WorkspaceSwitchSetting? Setting { get; } = stored;

    public bool Selected { get; private set; } = stored?.Effective.Value == true;

    /// <summary>The value to store, or null when there is no stored value and nobody chose one.</summary>
    public bool? ToSave => _stored is null && !_isChosen ? null : Selected;

    /// <summary>A save for this computer would change the tracked <c>codegraph.json</c>.</summary>
    public string? NoteFor(bool forTeam) => !forTeam && _isChosen && Selected != _stored ? TrackedFileNote : null;

    public void Choose(bool value)
    {
        Selected = value;
        _isChosen = true;
    }

    /// <summary>Use CodeGraph was ticked or unticked.</summary>
    public void OnSwitchChanged(bool useCodeGraph)
    {
        if (useCodeGraph && _stored is null && !_isChosen)
            Choose(true);
    }
}
