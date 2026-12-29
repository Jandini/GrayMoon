namespace GrayMoon.Abstractions.Worker;

/// <summary>Error codes of the Worker's <see cref="WorkerHubMethods.CreateGitWorktree"/> that the App decides from.</summary>
public static class CreateGitWorktreeErrorCodes
{
    /// <summary>The branch of an earlier try is not at the base commit of the row. Nothing was changed.</summary>
    public const string BranchNotAtBase = "BranchNotAtBase";
}
