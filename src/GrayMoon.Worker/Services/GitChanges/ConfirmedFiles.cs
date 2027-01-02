using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// The files that a person confirmed for a discard. Between the question and the click others can come, and one of these can be a folder with files that
/// nobody named. So each has to be the very path that git lists now.
/// </summary>
internal sealed class ConfirmedFiles
{
    private readonly HashSet<string> _paths;

    private ConfirmedFiles(IEnumerable<string> paths) => _paths = new(paths, StringComparer.Ordinal);

    /// <returns>Null when there is no list. An empty list has no files, and nothing is taken then.</returns>
    public static ConfirmedFiles? Of(IReadOnlyList<string>? paths) => paths is null ? null : new(paths);

    /// <param name="taken">What <see cref="Take"/> gave.</param>
    /// <returns>That there is nothing to do any more, or null. One file that is gone is no reason, and neither is an empty list.</returns>
    public string? GetNothingLeftRefusal(IReadOnlyList<GitChangeEntry> taken) =>
        _paths.Count > 0 && taken.Count == 0 ? "Nothing was undone: the files have changed meanwhile." : null;

    /// <summary>
    /// The confirmed ones of these changes. A file that was renamed without staging is named by its new path, and its content is under the old one:
    /// that one is restored with it.
    /// </summary>
    public IReadOnlyList<GitChangeEntry> Take(IEnumerable<GitChangeEntry> changes) =>
    [
        .. changes.Where(c => _paths.Contains(c.Path)).SelectMany(c => c is { WorktreeChange: GitChangeKind.Renamed, OriginalPath: { } old }
            ? [c, c with { Path = old, OriginalPath = null, WorktreeChange = GitChangeKind.Deleted }]
            : new[] { c }),
    ];
}
