using GrayMoon.Common.Manifest;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// The tickbox "Exclude build output" while a Workspace dialog is open: what was stored when it opened and what the person
/// did. When nothing is stored, turning on Use CodeGraph ticks it once. The value stored at the save can be one the dialog
/// did not see (a Workspace repository that was attached by the same save, a file that could not be read when the dialog
/// opened, a later edit). Only a click of the person replaces it; without one, <see cref="ShowsAnotherValue"/> stops the save.
/// </summary>
public sealed class CodeGraphBuildOutputChoice(WorkspaceSwitchSetting? stored = null)
{
    public const string TrackedFileNote =
        "Saving for this computer can change codegraph.json, which Git tracks. Do not commit that change unless the team wants it.";

    public const string AnotherValueStored =
        "The stored value of Exclude build output is not the one this dialog showed, so the CodeGraph settings were not saved. The dialog now shows what is stored. Check it and save again.";

    private readonly bool _hasStoredValue = stored?.Effective.Value is not null;
    private readonly bool _isUnreadable = (stored?.LocalProblem ?? stored?.SharedProblem) is not null;
    private bool _tickedByDefault;
    private bool _clicked;

    public WorkspaceSwitchSetting? Setting { get; } = stored;

    public bool Selected { get; private set; } = stored?.Effective.Value == true;

    public void Choose(bool value)
    {
        Selected = value;
        _clicked = true;
    }

    /// <summary>Use CodeGraph was ticked or unticked. A setting that cannot be read is not one without a value.</summary>
    public void OnSwitchChanged(bool useCodeGraph)
    {
        if (!useCodeGraph || _clicked || _hasStoredValue || _isUnreadable)
            return;

        Selected = true;
        _tickedByDefault = true;
    }

    /// <summary>Nobody clicked the tickbox, and it shows another value than the one that is stored now.</summary>
    public bool ShowsAnotherValue(WorkspaceSwitchSetting storedNow) =>
        !_clicked && Selected != (storedNow.Effective.Value ?? _tickedByDefault);

    /// <summary>
    /// The value the save stores, or null when it stores none. A save for the team also stores a value that nobody clicked,
    /// because it makes the value of this computer the team's; a save for this computer leaves such a value where it is.
    /// </summary>
    public bool? ValueToStore(WorkspaceSwitchSetting storedNow, bool forTeam)
    {
        if (_clicked)
            return Selected;
        if (storedNow.Effective.Value is { } value)
            return forTeam ? value : null;
        return _tickedByDefault ? true : null;
    }

    /// <summary>What a save for this computer can do to a tracked file; null for the team, and without a value.</summary>
    public string? NoteFor(bool forTeam) =>
        !forTeam && (_hasStoredValue || _clicked || _tickedByDefault) ? TrackedFileNote : null;
}
