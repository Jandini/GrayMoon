namespace GrayMoon.App.Services.Workspaces;

/// <summary>
/// The progress of one level's package wait. Reports "Waiting for packages" with a <see cref="OperationWaitReason.Packages"/>
/// wait (since, deadline, found of needed), and only when the found count or the deadline changed: the reader draws the
/// waited and time-left clocks from the timestamps, so the polling loop may call <see cref="Report"/> on every tick
/// without waking anyone.
/// </summary>
internal sealed class PackageWaitProgress(IProgress<OperationProgress>? progress, int needed, DateTimeOffset since)
{
    internal const string Message = "Waiting for packages";

    private int _found = -1;
    private DateTimeOffset _deadline;

    public void Report(int found, DateTimeOffset deadline)
    {
        if (found == _found && deadline == _deadline)
            return;
        _found = found;
        _deadline = deadline;
        progress?.Report(new OperationProgress(Message)
        {
            Wait = new OperationWait(OperationWaitReason.Packages, since, deadline, found, needed),
        });
    }
}
