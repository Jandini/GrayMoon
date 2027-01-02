namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// All files that a search found in the working changes, also those whose rows are not there. What a button says and what it takes both come from here.
/// </summary>
public sealed class GitChangesFoundFiles
{
    /// <summary>
    /// In the order of their characters. The folders are the untracked ones that Git does not list file by file: those are usually repositories of their
    /// own, and their rows have no Stage and no Undo.
    /// </summary>
    private sealed record Section(List<string> Files, List<string> Folders);

    private readonly Dictionary<(int WorkspaceRepositoryId, bool IsStaged), Section> _sections = [];

    /// <param name="entries">Each entry once for each section it is in.</param>
    public GitChangesFoundFiles(IEnumerable<(int WorkspaceRepositoryId, bool IsStaged, string Path)> entries)
    {
        foreach (var section in entries.GroupBy(e => (e.WorkspaceRepositoryId, e.IsStaged)))
        {
            var paths = section.Select(e => e.Path).Order(StringComparer.Ordinal).ToLookup(path => path.EndsWith('/'));
            _sections[section.Key] = new([.. paths[false]], [.. paths[true]]);
        }
    }

    /// <summary>The found files below a folder, empty for the whole repository, without the folders that Git does not list file by file.</summary>
    public IReadOnlyList<string> In(int workspaceRepositoryId, bool isStaged, string folderPath = "") =>
        _sections.TryGetValue((workspaceRepositoryId, isStaged), out var section) ? Below(section.Files, folderPath) : [];

    /// <summary>The same with these folders.</summary>
    public IReadOnlyList<string> EntriesIn(int workspaceRepositoryId, bool isStaged, string folderPath = "") =>
        _sections.TryGetValue((workspaceRepositoryId, isStaged), out var section)
            ? [.. Below(section.Files, folderPath).Concat(Below(section.Folders, folderPath)).Order(StringComparer.Ordinal)]
            : [];

    /// <summary>How many of both there are. The buttons of every shown row ask for it, so nothing is copied.</summary>
    public (int Files, int Folders) CountIn(int workspaceRepositoryId, bool isStaged, string folderPath = "") =>
        _sections.TryGetValue((workspaceRepositoryId, isStaged), out var section)
            ? (RangeOf(section.Files, folderPath).Count, RangeOf(section.Folders, folderPath).Count)
            : default;

    private static List<string> Below(List<string> paths, string folderPath)
    {
        var (from, count) = RangeOf(paths, folderPath);
        return paths.GetRange(from, count);
    }

    /// <summary>All paths below a folder are beside each other: '0' follows '/'.</summary>
    private static (int From, int Count) RangeOf(List<string> paths, string folderPath)
    {
        if (folderPath.Length == 0)
            return (0, paths.Count);
        var from = IndexOf(paths, folderPath + "/");
        return (from, IndexOf(paths, folderPath + "0") - from);
    }

    /// <summary>Where the path is, or would be.</summary>
    private static int IndexOf(List<string> paths, string path)
    {
        var at = paths.BinarySearch(path, StringComparer.Ordinal);
        return at >= 0 ? at : ~at;
    }
}
