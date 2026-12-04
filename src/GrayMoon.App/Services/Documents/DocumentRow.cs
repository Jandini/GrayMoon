using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Documents;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.Documents;

/// <summary>One status indicator of a document: the letter, its text and the color class of the Changes tree.</summary>
public sealed record DocumentStatusMarker(string Letter, string Label, string CssClass);

/// <summary>
/// One row of the Documents grid: a catalog row, a changed file the stored Git projection reports, or both.
/// Immutable; a new overlay or catalog builds new rows.
/// </summary>
public sealed class DocumentRow
{
    /// <summary>Path relative to the context root, with <c>/</c> separators. The identity of the row.</summary>
    public required string RelativePath { get; init; }

    /// <summary>File name with its extension.</summary>
    public required string Name { get; init; }

    /// <summary>Directory relative to the context root; empty for a file at the root.</summary>
    public required string Directory { get; init; }

    /// <summary>Last-write time (UTC ticks); null for a row that only the Git projection knows (a deletion).</summary>
    public long? ModifiedUtcTicks { get; init; }

    /// <summary>False for a row built from the Git projection alone.</summary>
    public bool InCatalog { get; init; }

    /// <summary>The configured repository that owns the file; null for a file under no repository.</summary>
    public DocumentRepositoryRoot? Repository { get; init; }

    /// <summary>Path relative to <see cref="Repository"/>; null without one.</summary>
    public string? RepositoryPath { get; init; }

    /// <summary>The change the stored projection reports for the file; null for a clean or unknown file.</summary>
    public DocumentChange? Change { get; init; }

    public bool IsChanged => Change is not null;

    /// <summary>False when nothing is known about the file's Git state: no owning repository, or no stored status for it.</summary>
    public bool IsStatusKnown => Repository is { HasStoredStatus: true };

    public bool IsDeleted =>
        Change is { } change
        && (change.WorktreeChange == GitChangeKind.Deleted
            || (change.WorktreeChange == GitChangeKind.None && change.IndexChange == GitChangeKind.Deleted));

    /// <summary>Order of the Status column: conflicts, changes, unknown, clean.</summary>
    public int StatusRank => Change is { IsConflicted: true } ? 0 : IsChanged ? 1 : !IsStatusKnown ? 2 : 3;

    /// <summary>
    /// The indicators of the row: the staged one first, then the working tree one, as the Changes tree shows a
    /// path in both of its sections. Empty for a clean or unknown file.
    /// </summary>
    public IReadOnlyList<DocumentStatusMarker> Markers => _markers ??= BuildMarkers();

    private IReadOnlyList<DocumentStatusMarker>? _markers;

    private IReadOnlyList<DocumentStatusMarker> BuildMarkers()
    {
        if (Change is not { } change)
            return [];

        if (change.IsConflicted)
            return [Marker(GitChangeKind.Unmerged, true, staged: false)];

        var markers = new List<DocumentStatusMarker>(2);
        if (change.IsStaged)
            markers.Add(Marker(change.IndexChange, false, staged: true));
        if (change.IsChanged)
            markers.Add(Marker(change.WorktreeChange, false, staged: false));
        return markers;
    }

    private static DocumentStatusMarker Marker(GitChangeKind kind, bool conflicted, bool staged)
    {
        var label = GitChangeStatusPresentation.Label(kind, conflicted);
        return new DocumentStatusMarker(
            GitChangeStatusPresentation.Letter(kind, conflicted),
            staged ? $"Staged: {label}" : label,
            GitChangeStatusPresentation.CssClass(kind, conflicted));
    }
}

/// <summary>Builds the grid rows from the catalog and the Git projection. No I/O.</summary>
public static class DocumentCatalogMerger
{
    /// <summary>
    /// One row per catalog entry, plus one for every changed markdown file the projection reports that the catalog
    /// does not hold (a deletion, or a file created after the last scan). The longest containing repository folder
    /// owns a file, so a repository at the context root does not claim the files of one below it.
    /// </summary>
    public static List<DocumentRow> Merge(IReadOnlyList<DocumentCatalogEntry> entries, DocumentGitOverlay overlay)
    {
        // Longest prefix first: the first repository that contains a path owns it.
        var repositories = overlay.Repositories
            .OrderByDescending(r => r.RelativePrefix.Length)
            .ToList();
        var repositoryById = repositories.ToDictionary(r => r.WorkspaceRepositoryId);

        var changes = new Dictionary<string, DocumentChange>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in overlay.Changes)
        {
            if (!repositoryById.TryGetValue(change.WorkspaceRepositoryId, out var repository))
                continue;
            var path = Join(repository.RelativePrefix, change.RepositoryPath);
            // A path inside a nested repository is that repository's file, whatever the outer one reports.
            if (FindOwner(repositories, path) != repository)
                continue;
            changes[path] = change;
        }

        var rows = new List<DocumentRow>(entries.Count + changes.Count);
        foreach (var entry in entries)
        {
            var owner = FindOwner(repositories, entry.RelativePath);
            changes.Remove(entry.RelativePath, out var change);
            rows.Add(Create(entry.RelativePath, entry.ModifiedUtcTicks, inCatalog: true, owner, change));
        }

        foreach (var (path, change) in changes)
        {
            rows.Add(Create(path, null, inCatalog: false, repositoryById[change.WorkspaceRepositoryId], change));
        }

        return rows;
    }

    private static DocumentRow Create(
        string relativePath, long? modifiedUtcTicks, bool inCatalog, DocumentRepositoryRoot? owner, DocumentChange? change)
    {
        var slash = relativePath.LastIndexOf('/');
        return new DocumentRow
        {
            RelativePath = relativePath,
            Name = slash < 0 ? relativePath : relativePath[(slash + 1)..],
            Directory = slash < 0 ? string.Empty : relativePath[..slash],
            ModifiedUtcTicks = modifiedUtcTicks,
            InCatalog = inCatalog,
            Repository = owner,
            RepositoryPath = owner is null ? null : StripPrefix(owner.RelativePrefix, relativePath),
            Change = change,
        };
    }

    /// <summary>The repository whose folder contains <paramref name="relativePath"/>; <paramref name="repositories"/> is ordered longest prefix first.</summary>
    internal static DocumentRepositoryRoot? FindOwner(IReadOnlyList<DocumentRepositoryRoot> repositories, string relativePath)
    {
        foreach (var repository in repositories)
        {
            var prefix = repository.RelativePrefix;
            if (prefix.Length == 0)
                return repository;
            if (relativePath.Length > prefix.Length
                && relativePath[prefix.Length] == '/'
                && relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return repository;
        }

        return null;
    }

    internal static string Join(string prefix, string path) => prefix.Length == 0 ? path : $"{prefix}/{path}";

    internal static string StripPrefix(string prefix, string relativePath) =>
        prefix.Length == 0 ? relativePath : relativePath[(prefix.Length + 1)..];
}

public enum DocumentSortColumn
{
    Modified,
    Name,
    Location,
    Status,
}

/// <summary>Filters and sorts the grid rows in memory. No status letter, or null, means every status.</summary>
public static class DocumentRowQuery
{
    public static List<DocumentRow> Apply(
        IReadOnlyList<DocumentRow> rows, string? query, IReadOnlySet<string>? statusLetters, DocumentSortColumn column, bool descending)
    {
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var hasStatus = statusLetters is { Count: > 0 };
        var result = new List<DocumentRow>(hasQuery || hasStatus ? 256 : rows.Count);
        foreach (var row in rows)
        {
            if (hasStatus && !DocumentStatusFilter.Matches(row, statusLetters!))
                continue;
            if (hasQuery && !Ui.DocumentSearchMatcher.Matches(row, query))
                continue;
            result.Add(row);
        }

        result.Sort(Comparer(column, descending));
        return result;
    }

    /// <summary>True when the query matches a row with the status toggles left out.</summary>
    public static bool AnyMatch(IReadOnlyList<DocumentRow> rows, string? query)
    {
        foreach (var row in rows)
        {
            if (Ui.DocumentSearchMatcher.Matches(row, query))
                return true;
        }

        return false;
    }

    private static Comparison<DocumentRow> Comparer(DocumentSortColumn column, bool descending)
    {
        var direction = descending ? -1 : 1;
        return column switch
        {
            DocumentSortColumn.Name => (a, b) =>
            {
                var byName = direction * string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return byName != 0 ? byName : ByPath(a, b);
            },
            DocumentSortColumn.Location => (a, b) =>
            {
                var byDirectory = direction * string.Compare(a.Directory, b.Directory, StringComparison.OrdinalIgnoreCase);
                return byDirectory != 0 ? byDirectory : ByPath(a, b);
            },
            DocumentSortColumn.Status => (a, b) =>
            {
                var byRank = direction * a.StatusRank.CompareTo(b.StatusRank);
                return byRank != 0 ? byRank : ByPath(a, b);
            },
            _ => (a, b) =>
            {
                // An unknown time is last in both directions.
                if (a.ModifiedUtcTicks is null || b.ModifiedUtcTicks is null)
                {
                    if (a.ModifiedUtcTicks is null && b.ModifiedUtcTicks is null)
                        return ByPath(a, b);
                    return a.ModifiedUtcTicks is null ? 1 : -1;
                }

                var byTime = direction * a.ModifiedUtcTicks.Value.CompareTo(b.ModifiedUtcTicks.Value);
                return byTime != 0 ? byTime : ByPath(a, b);
            },
        };
    }

    private static int ByPath(DocumentRow a, DocumentRow b) =>
        string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
}
