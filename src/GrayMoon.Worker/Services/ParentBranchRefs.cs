namespace GrayMoon.Worker.Services;

/// <summary>
/// The one rule for which commits of a Feature branch are its own: those on neither its local parent branch nor the
/// parent branch on <c>origin</c>. A Feature can start at either of the two, and either can be behind the other, so a
/// commit of the parent that only one of them has is still not the Feature's. The parent is the divergence base of the
/// worktree. When neither ref exists the default branch on <c>origin</c> is compared with instead.
/// </summary>
internal static class ParentBranchRefs
{
    /// <summary>
    /// The full names the parent branch can have, or none when there is no parent. Full names, so that a tag with the
    /// name of the branch is never taken for it. Which of them exist is for the caller to find out.
    /// The own ref of <paramref name="branch"/> is left out: a branch with the name of the parent, compared with itself,
    /// would never have a commit of its own.
    /// </summary>
    /// <param name="parentBranch">The divergence base, with or without the <c>origin/</c> prefix.</param>
    /// <param name="branch">The local branch whose commits are counted, or null when there is none (detached HEAD).</param>
    public static IReadOnlyList<string> Candidates(string? parentBranch, string? branch)
    {
        var name = parentBranch?.Trim() ?? "";
        if (name.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
            name = name["origin/".Length..].Trim();
        if (name.Length == 0)
            return [];

        var remote = $"refs/remotes/origin/{name}";
        return name == branch ? [remote] : [$"refs/heads/{name}", remote];
    }

    /// <summary>The <c>git</c> arguments that count the commits of <paramref name="tip"/> that are on none of <paramref name="refs"/>.</summary>
    public static string[] CountArguments(string tip, IReadOnlyList<string> refs)
        => ["rev-list", "--count", "--end-of-options", tip, .. refs.Select(r => $"^{r}")];
}
