namespace GrayMoon.Worker.Services;

/// <summary>
/// The unfinished merge, rebase or cherry-pick of a checkout, read from the marker files of its git directory. A pull
/// must not run into one: it would build on, or undo, a resolution the user is in the middle of.
/// </summary>
internal static class GitOperationInProgress
{
    internal const string Merge = "merge";
    internal const string Rebase = "rebase";
    internal const string CherryPick = "cherry-pick";

    /// <summary>Null when none of them is unfinished. <paramref name="gitDir"/> is the worktree's own git directory.</summary>
    internal static string? Find(string gitDir)
    {
        if (Directory.Exists(Path.Combine(gitDir, "rebase-merge")) || Directory.Exists(Path.Combine(gitDir, "rebase-apply")))
            return Rebase;
        if (File.Exists(Path.Combine(gitDir, "MERGE_HEAD")))
            return Merge;
        return File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")) || HasCommitsLeftToPick(gitDir) ? CherryPick : null;
    }

    internal static string RefusedMessage(string operation) =>
        $"A {operation} is in progress in this repository. Nothing was pulled and nothing was changed. Finish or abort the {operation}, then try again.";

    /// <summary>
    /// Between two commits of a cherry-pick of several there is no <c>CHERRY_PICK_HEAD</c>, only the list of what is
    /// left. A revert of several keeps the same list, with other commands.
    /// </summary>
    private static bool HasCommitsLeftToPick(string gitDir)
    {
        var todo = Path.Combine(gitDir, "sequencer", "todo");
        return File.Exists(todo) && File.ReadLines(todo).Any(line => line.StartsWith("pick ", StringComparison.Ordinal));
    }
}
