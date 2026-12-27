namespace GrayMoon.Worker.Services;

/// <summary>
/// The workspace roots the App has named in its commands since this Worker started. The Worker has no workspace-root
/// configuration of its own, so this is the only list of folders it has been told to manage. The git hook listener
/// uses it to decide whether a path in a hook payload belongs to GrayMoon.
/// </summary>
public sealed class KnownWorkspaceRoots
{
    /// <summary>Upper bound; a Worker serves a handful of roots (the Workspace root and the Feature roots).</summary>
    internal const int MaxRoots = 256;

    /// <summary>The process-wide list, fed by <see cref="WorkerRepositoryPaths.GetWorkspacePath"/>.</summary>
    public static KnownWorkspaceRoots Shared { get; } = new();

    // Each root with the place of its last naming in the order of all namings.
    private readonly Dictionary<string, long> _roots = new(PathComparer);
    private long _namings;
    private readonly object _gate = new();

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Records <paramref name="root"/>. A blank, relative or unreadable path is ignored.</summary>
    /// <remarks>Beyond the bound the root that was not named for the longest time goes: the App works with the one it names now.
    /// Until the App names a dropped root again, a hook below it is accepted only from a repository that has the GrayMoon hooks, and never from a network path.</remarks>
    public void Add(string? root)
    {
        var normalized = Normalize(root);
        if (normalized is null)
            return;
        lock (_gate)
        {
            if (_roots.Count >= MaxRoots && !_roots.ContainsKey(normalized))
                _roots.Remove(_roots.MinBy(r => r.Value).Key);
            _roots[normalized] = ++_namings;
        }
    }

    /// <summary>True when <paramref name="path"/> is one of the roots or lies below one. Never touches the disk.</summary>
    public bool Contains(string? path)
    {
        var normalized = Normalize(path);
        if (normalized is null)
            return false;
        lock (_gate)
        {
            foreach (var root in _roots.Keys)
            {
                if (string.Equals(normalized, root, PathComparison)
                    || normalized.StartsWith(root + Path.DirectorySeparatorChar, PathComparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
