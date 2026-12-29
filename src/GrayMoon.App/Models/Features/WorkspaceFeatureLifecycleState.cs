namespace GrayMoon.App.Models;

public enum WorkspaceFeatureLifecycleState
{
    Creating = 0,
    Ready = 1,
    Removing = 2,
    NeedsRepair = 3,

    /// <summary>
    /// A creation of chosen repositories that did not reach <see cref="Ready"/>. It runs while the Workspace is structurally
    /// busy; otherwise it failed, and the Feature is a leftover that was never usable. It never becomes <see cref="NeedsRepair"/>.
    /// </summary>
    CreatingScoped = 4
}
