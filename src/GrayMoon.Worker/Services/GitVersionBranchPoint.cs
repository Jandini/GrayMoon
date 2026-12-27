using GrayMoon.Worker.Models;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Checks that a GitVersion run versioned what was asked for. GitVersion 5 does not fail when it cannot: with no local
/// branch of the name in <c>/b</c> it versions <c>origin/&lt;branch&gt;</c>, when the commit in <c>/c</c> is not in the
/// local branch it versions the branch tip, and without a repository in the folder it versions the one above. All of it
/// looks like success. <see cref="GitService"/> compares the commit of every run; who names a branch compares that too.
/// </summary>
public static class GitVersionBranchPoint
{
    /// <summary>Null when <paramref name="result"/> names <paramref name="branchName"/>; otherwise one sentence that says what GitVersion answered instead.</summary>
    public static string? DescribeOtherBranch(GitVersionResult? result, string branchName)
    {
        if (result is null || string.IsNullOrWhiteSpace(result.InformationalVersion))
            return "GitVersion returned no version.";

        var reportedBranch = result.BranchName?.Trim() ?? "";
        if (!string.Equals(reportedBranch, branchName.Trim(), StringComparison.Ordinal))
            return $"GitVersion versioned branch '{reportedBranch}' instead of '{branchName.Trim()}' (is there a local '{branchName.Trim()}' branch?).";

        return null;
    }

    /// <summary>Null when <paramref name="result"/> is for <paramref name="commitSha"/>; otherwise one sentence that names both commits.</summary>
    public static string? DescribeOtherCommit(GitVersionResult? result, string? branchName, string commitSha)
    {
        var reportedSha = result?.Sha?.Trim() ?? "";
        if (string.Equals(reportedSha, commitSha.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;

        // Why is not known here: the commit can be missing from the local branch, or GitVersion answered for another repository.
        var sentence = $"GitVersion versioned commit {Short(reportedSha)} instead of {Short(commitSha)}, so the version is not used.";
        return string.IsNullOrWhiteSpace(branchName)
            ? sentence
            : $"{sentence} If the local '{branchName.Trim()}' branch does not contain it, pull {branchName.Trim()} and try again.";
    }

    private static string Short(string sha)
    {
        var trimmed = sha.Trim();
        return trimmed.Length > 7 ? trimmed[..7] : (trimmed.Length == 0 ? "(none)" : trimmed);
    }
}
