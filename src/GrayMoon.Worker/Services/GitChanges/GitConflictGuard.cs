namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Asked before the git command that stages, unstages, commits or undoes commits and keeps their changes. For Git <c>add</c> is the word that a conflict is solved, also when the
/// markers are still in the file, and after it nothing stops a commit. GrayMoon takes only one thing for that word: a person stages
/// that one file by itself. A folder, a selection or everything can hold a conflict that nobody thought of, so one file in conflict
/// refuses the whole action.
/// <para>
/// The index says what is in conflict, so a merge, a rebase, a cherry-pick and a <c>stash pop</c>, which leaves no operation behind, are the
/// same here. The caller holds the write lock of the repository from before the question until its git command ended.
/// </para>
/// </summary>
/// <param name="git">Runs git in the repository under the lock that the caller holds.</param>
internal sealed class GitConflictGuard(Func<IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string? Stdout, string? Stderr)>> git)
{
    public const string FilesInConflict = "FilesInConflict";

    public const string NothingCommitted = "Nothing was committed.";
    private const string StageByItself = "Solve the conflict, then stage this file by itself";
    private const string StageEachByItself = "Solve the conflicts, then stage each of them by itself";
    private const int MostNamed = 5;

    /// <param name="paths">What is staged, files and folders; null for everything.</param>
    /// <param name="isNamed">The person chose the files themselves. The one file that a search found in a folder is a part of the folder.</param>
    /// <param name="failedCode">The code when Git could not say what is in conflict.</param>
    /// <returns>Why nothing may be staged, or null.</returns>
    public async Task<GitRefusal?> GetStageRefusalAsync(IReadOnlyList<string>? paths, bool isNamed, string failedCode, CancellationToken cancellationToken)
    {
        var (conflicts, failure) = await ListAsync(paths, failedCode, cancellationToken);
        if (failure is not null)
            return failure;
        // A caller can name the one file twice.
        var byItself = isNamed && paths?.Distinct(StringComparer.Ordinal).ToList() is [var path] && conflicts is [var conflict] && string.Equals(path, conflict, StringComparison.OrdinalIgnoreCase);
        return byItself ? null : Refusal(conflicts, "Nothing was staged.");
    }

    /// <summary>
    /// Git would take the version of the last commit for the index. The file is a plain change then, and the next commit takes its markers.
    /// </summary>
    /// <param name="paths">What is unstaged, files and folders; null for everything.</param>
    /// <param name="failedCode">The code when Git could not say what is in conflict.</param>
    /// <returns>Why nothing may be unstaged, or null.</returns>
    public async Task<GitRefusal?> GetUnstageRefusalAsync(IReadOnlyList<string>? paths, string failedCode, CancellationToken cancellationToken)
    {
        var (conflicts, failure) = await ListAsync(paths, failedCode, cancellationToken);
        return failure ?? Refusal(conflicts, "Nothing was unstaged.");
    }

    /// <summary>A commit takes the whole index, so a conflict anywhere in the repository refuses it, whatever it stages first.</summary>
    /// <param name="failedCode">The code when Git could not say what is in conflict.</param>
    /// <param name="state">What the person has now when it is refused.</param>
    /// <returns>Why nothing may be committed, or null.</returns>
    public async Task<GitRefusal?> GetCommitRefusalAsync(string failedCode, CancellationToken cancellationToken, string state = NothingCommitted)
    {
        var (conflicts, failure) = await ListAsync(null, failedCode, cancellationToken);
        return failure ?? Refusal(conflicts, state);
    }

    /// <summary>
    /// For <c>git reset --mixed</c>. It empties the index of every conflict and forgets the merge, and the files keep their markers. Not for
    /// <c>--hard</c>: there the person gives up the changes, and no marker stays.
    /// </summary>
    /// <param name="failedCode">The code when Git could not say what is in conflict.</param>
    /// <returns>Why nothing may be undone, or null.</returns>
    public async Task<GitRefusal?> GetUndoKeepingChangesRefusalAsync(string failedCode, CancellationToken cancellationToken)
    {
        var (conflicts, failure) = await ListAsync(null, failedCode, cancellationToken);
        return failure ?? Refusal(conflicts, "Nothing was undone.", ", or undo without \"Keep changes\"");
    }

    /// <param name="otherWay">What else the person can do, after the way that solves the conflict.</param>
    private static GitRefusal? Refusal(IReadOnlyList<string> conflicts, string state, string otherWay = "") => conflicts switch
    {
        [] => null,
        [var path] => new(FilesInConflict, $"{path}: This file has a conflict. {state} {StageByItself}{otherWay}."),
        _ => new(FilesInConflict,
            $"{conflicts.Count} files have a conflict ({string.Join(", ", conflicts.Take(MostNamed))}{(conflicts.Count > MostNamed ? $" and {conflicts.Count - MostNamed} more" : "")}). "
            + $"{state} {StageEachByItself}{otherWay}."),
    };

    /// <summary>The files in conflict that are one of the paths or in one of them.</summary>
    private async Task<(IReadOnlyList<string> Conflicts, GitRefusal? Failure)> ListAsync(
        IReadOnlyList<string>? paths, string failedCode, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, stderr) = await git(["ls-files", "--unmerged", "-z"], cancellationToken);
        if (exitCode != 0)
            return ([], new(failedCode, (stderr ?? stdout ?? "git ls-files failed").Trim()));

        // "100644 <id> <stage>\t<path>", up to three for one file.
        var conflicts = (stdout ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry[(entry.IndexOf('\t') + 1)..])
            .Distinct(StringComparer.Ordinal)
            // Without case: on Windows Git finds "A.txt" for "a.txt" too. On Linux this can refuse too much, never too little.
            .Where(conflict => paths is null || paths.Any(path => conflict.StartsWith(path, StringComparison.OrdinalIgnoreCase)
                && (conflict.Length == path.Length || conflict[path.Length] == '/')))
            .ToList();
        return (conflicts, null);
    }
}

/// <summary>Why an action on the changes of a repository did not start.</summary>
internal sealed record GitRefusal(string ErrorCode, string Message);
