using GrayMoon.Worker.Models;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Turns the entries behind a <see cref="WorkingTreeFingerprint"/> into the short list a person reads before a discard. The
/// status names every untracked file, so a folder that is new as a whole is put together again here.
/// </summary>
internal static class UncommittedChangeReader
{
    internal const int MaxEntries = 20;

    /// <summary>Folders end in <c>/</c>. Windows does not tell <c>Src</c> from <c>src</c>.</summary>
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Whether <see cref="Read"/> needs the tracked folders: only a new file inside a folder can belong to a new folder.</summary>
    internal static bool NeedsTrackedFolders(IReadOnlyList<WorkingTreeFingerprint.Entry> entries)
        => entries.Any(e => e.Raw[0] == '?' && !IsRepository(e) && e.Path.Contains('/'));

    /// <summary>Every folder with a tracked file at any depth, from the output of <c>git ls-files -z</c>.</summary>
    internal static HashSet<string> TrackedFolders(string? listing)
    {
        var folders = new HashSet<string>(PathComparer);
        foreach (var path in (listing ?? "").Split('\0'))
        {
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                if (!folders.Add(path[..(slash + 1)]))
                    break; // Then the folders above it are known too.
            }
        }

        return folders;
    }

    internal static UncommittedChanges Read(IReadOnlyList<WorkingTreeFingerprint.Entry> entries, IReadOnlySet<string> trackedFolders)
    {
        var changes = new List<UncommittedChange>();
        var newFolders = new Dictionary<string, List<string>>(PathComparer);
        foreach (var entry in entries)
        {
            if (entry.Raw[0] != '?')
                changes.Add(ReadTracked(entry));
            else if (IsRepository(entry))
                changes.Add(new UncommittedChange(entry.Path, UncommittedChangeKinds.NestedRepository, 1));
            else if (NewFolderOf(entry.Path, trackedFolders) is not { } folder)
                changes.Add(new UncommittedChange(entry.Path, UncommittedChangeKinds.Untracked, 1));
            else if (newFolders.TryGetValue(folder, out var files))
                files.Add(entry.Path);
            else
                newFolders.Add(folder, [entry.Path]);
        }

        // A single file says more than its folder.
        changes.AddRange(newFolders.Select(f => f.Value.Count == 1
            ? new UncommittedChange(f.Value[0], UncommittedChangeKinds.Untracked, 1)
            : new UncommittedChange(f.Key, UncommittedChangeKinds.UntrackedFolder, f.Value.Count)));

        return new UncommittedChanges(
            entries.Count,
            [
                .. changes.OrderBy(c => Rank(c.Kind)).ThenBy(c => c.Path, StringComparer.Ordinal).Take(MaxEntries)
                    .Select(c => c with { Path = SafeText.Escape(c.Path), OldPath = c.OldPath is null ? null : SafeText.Escape(c.OldPath) }),
            ]);
    }

    /// <summary>With every untracked file named, git ends a path in <c>/</c> only for a repository, which it does not look into.</summary>
    private static bool IsRepository(WorkingTreeFingerprint.Entry entry) => entry.Path.EndsWith('/');

    /// <summary>The topmost folder of <paramref name="path"/> without a tracked file, or null.</summary>
    private static string? NewFolderOf(string path, IReadOnlySet<string> trackedFolders)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            if (!trackedFolders.Contains(path[..(slash + 1)]))
                return path[..(slash + 1)];
        }

        return null;
    }

    /// <summary>After the type of the record come the letters for the index and for the working tree.</summary>
    private static UncommittedChange ReadTracked(WorkingTreeFingerprint.Entry entry)
    {
        var letters = entry.Raw.Substring(2, 2);
        if (entry.Raw[0] == '2')
        {
            return new UncommittedChange(
                entry.Path, letters.Contains('C') ? UncommittedChangeKinds.Copied : UncommittedChangeKinds.Renamed, 1, entry.Raw[(entry.Raw.IndexOf('\0') + 1)..]);
        }

        return new UncommittedChange(
            entry.Path,
            entry.Raw[0] == 'u' ? UncommittedChangeKinds.Conflicted
            : letters.Contains('A') ? UncommittedChangeKinds.Added
            : letters.Contains('D') ? UncommittedChangeKinds.Deleted
            : UncommittedChangeKinds.Modified,
            1);
    }

    /// <summary>What exists nowhere else comes first: files git does not know, then files no commit has.</summary>
    private static int Rank(string kind) => kind switch
    {
        UncommittedChangeKinds.Untracked or UncommittedChangeKinds.UntrackedFolder or UncommittedChangeKinds.NestedRepository => 0,
        UncommittedChangeKinds.Added => 1,
        _ => 2,
    };
}
