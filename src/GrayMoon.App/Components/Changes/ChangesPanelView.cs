namespace GrayMoon.App.Components.Changes;

/// <summary>What the panel has below the head of a commit. At Now it always has the uncommitted files.</summary>
public enum ChangesPanelView
{
    Files,
    Commits,

    /// <summary>The shown commit, and what is selected on the map.</summary>
    Details,
}
