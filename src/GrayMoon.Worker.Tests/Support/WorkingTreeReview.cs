using GrayMoon.Worker.Abstractions;

namespace GrayMoon.Worker.Tests;

/// <summary>The review a forced worktree removal needs: the uncommitted state as the inspection reports it now.</summary>
internal static class WorkingTreeReview
{
    public static async Task<string> FingerprintAsync(IGitWorktreeService worktrees, string mainRepositoryPath, string worktreePath)
    {
        var inspection = await worktrees.InspectWorktreeAsync(
            mainRepositoryPath, worktreePath, defaultBranch: null, featureBranch: null, CancellationToken.None, includeWorkingTreeFingerprint: true);
        Assert.Null(inspection.Error);
        Assert.NotNull(inspection.WorkingTreeFingerprint);
        return inspection.WorkingTreeFingerprint;
    }
}
