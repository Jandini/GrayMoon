using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class GetBranchActivityResponse : ICommandOutcome
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public BranchActivityRepositoryHistory? History { get; set; }
}

public sealed class GetBranchActivityDiffResponse : ICommandOutcome
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public GitDiffDocument? Diff { get; set; }
}
