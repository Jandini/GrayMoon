using GrayMoon.Common.Git;
using WorkspaceDefinitionEdit = GrayMoon.Application.WorkspaceManifest.WorkspaceDefinitionEdit;

namespace GrayMoon.App.Services.WorkspaceManifest;

// Inside the namespace, so WorkspaceManifest binds to the type and not to this namespace.
using GrayMoon.Common.Manifest;

/// <summary>
/// Joins the Workspace definition on disk with the one built from the database. The file owns the repository list, the
/// database owns the values (profile, read only default, and the name, connector and read only state of a Source).
/// A repository that the file lists and this computer does not have is pending: its entry stays as it is. Only a
/// <see cref="WorkspaceDefinitionEdit"/> adds or removes a repository. Repositories are compared by normalized URL.
/// </summary>
public static class WorkspaceDefinitionMerge
{
    /// <summary>The definition to write.</summary>
    /// <param name="existing">The parsed file, or null when the checkout has none: then every Source gets an entry.</param>
    /// <param name="local">The definition built from the database: all Sources with the shared read only state.</param>
    /// <param name="sourceUrlsById">The URL of each Source by repository id, for <see cref="WorkspaceDefinitionEdit.AddedRepositoryIds"/>.</param>
    /// <param name="workspaceRepositoryUrl">The Workspace repository itself, which never has an entry.</param>
    /// <param name="edit">What the person added or removed.</param>
    public static WorkspaceManifest Merge(
        WorkspaceManifest? existing,
        WorkspaceManifest local,
        IReadOnlyDictionary<int, string> sourceUrlsById,
        string? workspaceRepositoryUrl,
        WorkspaceDefinitionEdit edit)
    {
        var excluded = UrlSet([.. edit.RemovedRepositoryUrls, workspaceRepositoryUrl]);
        if (existing is null)
        {
            var sources = DistinctEntries(local.Repositories, excluded);
            return local with { Repositories = sources, Connectors = UsedConnectors(local.Connectors, sources) };
        }

        var listed = DistinctEntries(existing.Repositories, excluded);

        // Only Sources pass through the schema rule and the revision copy; a pending entry is never rebuilt. The copy
        // reads the distinct entries, so a second entry with the same URL cannot give the first one its revision.
        var values = WorkspaceRepositoryRevisionPins.CopyOnto(
            WorkspaceManifestSchemaPolicy.KeepSchema(local, existing),
            existing with { Repositories = listed });
        var sourcesByUrl = ByUrl(DistinctEntries(values.Repositories, excluded));

        // An entry without its own value takes the default, so a changed default would change a pending repository.
        var oldDefault = existing.Workspace.Reference ?? false;
        var defaultChanged = oldDefault != (values.Workspace.Reference ?? false);

        var repositories = new List<WorkspaceManifestRepository>();
        var pending = new List<WorkspaceManifestRepository>();
        foreach (var entry in listed)
        {
            // The URL is not a local value: the form in the file stays, whatever form this computer cloned from.
            if (sourcesByUrl.Remove(Key(entry), out var source))
            {
                repositories.Add(source with { RepositoryUrl = entry.RepositoryUrl });
                continue;
            }

            var kept = defaultChanged && entry.Reference is null ? entry with { Reference = oldDefault } : entry;
            repositories.Add(kept);
            pending.Add(kept);
        }

        // What is left in sourcesByUrl is unlisted. A Source without a URL is not in it: nothing could tell on the next
        // write that its entry is there already.
        var added = UrlSet(edit.AddedRepositoryIds.Select(id => sourceUrlsById.GetValueOrDefault(id)));
        repositories.AddRange(sourcesByUrl.Values.Where(source => edit.AddAllUnlisted || added.Contains(Key(source))));

        return values with
        {
            Repositories = repositories,
            Connectors = UsedConnectors(
                [.. UsedConnectors(existing.Connectors, pending), .. values.Connectors ?? []], repositories),
            // The file owns these sections: the database has no copy of codegraph, ai and mcp, and only the Versions
            // page changes versionFiles, after it compared them with the database.
            CodeGraph = existing.CodeGraph,
            CodeGraphExcludeBuildOutput = existing.CodeGraphExcludeBuildOutput,
            Ai = existing.Ai,
            Mcp = existing.Mcp,
            VersionFiles = existing.VersionFiles,
        };
    }

    /// <summary>
    /// The repository folder names for <c>codegraph.json</c> and the managed <c>.gitignore</c> section: the entries of
    /// <paramref name="definition"/>, where a Source uses its name in the database. Without a definition, the Sources.
    /// </summary>
    public static IReadOnlyList<string> RepositoryNames(
        WorkspaceManifest? definition,
        WorkspaceManifest local,
        string? workspaceRepositoryUrl)
    {
        var excluded = UrlSet([workspaceRepositoryUrl]);
        var sources = DistinctEntries(local.Repositories, excluded);
        if (definition is null)
            return sources.Select(source => source.Name).ToList();

        var sourcesByUrl = ByUrl(sources);
        return DistinctEntries(definition.Repositories, excluded)
            .Select(entry => sourcesByUrl.GetValueOrDefault(Key(entry), entry).Name)
            .ToList();
    }

    /// <summary>
    /// The first of <paramref name="names"/> that is not one folder below the Workspace, or null. The rule is the one the
    /// Worker has for repository names; RepositoryFolderNameParityTests holds the two together. A blank name is not
    /// reported: the files leave it out.
    /// </summary>
    public static string? NameThatIsNoFolder(IEnumerable<string> names) =>
        names.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)
            && (name is "." or ".."
                || name.IndexOfAny(InvalidNameChars) >= 0
                || name.Any(char.IsControl)
                || name[0] == ' '
                || name[^1] is '.' or ' '));

    // The Windows set on every OS, so a definition is judged the same on every computer.
    private static readonly char[] InvalidNameChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// The entries that are not excluded; of two with the same URL the first, as drift detection reads them. Entries
    /// without a URL cannot be compared, so each of them stays.
    /// </summary>
    private static List<WorkspaceManifestRepository> DistinctEntries(
        IReadOnlyList<WorkspaceManifestRepository>? repositories, HashSet<string> excluded)
    {
        var seen = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
        return (repositories ?? [])
            .Where(repository => Key(repository) is var key && (key.Length == 0 || seen.Add(key)))
            .ToList();
    }

    /// <summary>Distinct entries by URL, without those that have none.</summary>
    private static Dictionary<string, WorkspaceManifestRepository> ByUrl(IEnumerable<WorkspaceManifestRepository> repositories) =>
        repositories.Where(repository => Key(repository).Length > 0).ToDictionary(Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>The connectors that one of <paramref name="repositories"/> names; of two with the same URL the first.</summary>
    private static List<WorkspaceManifestConnector> UsedConnectors(
        IReadOnlyList<WorkspaceManifestConnector>? connectors, IReadOnlyList<WorkspaceManifestRepository> repositories)
    {
        var used = repositories
            .Select(repository => RepositoryUrlIdentity.NormalizeConnectorUrl(repository.ConnectorUrl))
            .Where(url => url.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (connectors ?? [])
            .Where(connector => used.Contains(RepositoryUrlIdentity.NormalizeConnectorUrl(connector.Url)))
            .DistinctBy(connector => RepositoryUrlIdentity.NormalizeConnectorUrl(connector.Url), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Normalized URLs. A blank one names no repository and is left out, so it never matches an entry.</summary>
    private static HashSet<string> UrlSet(IEnumerable<string?> urls) =>
        urls.Select(RepositoryUrlIdentity.NormalizeRepositoryUrl)
            .Where(url => url.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string Key(WorkspaceManifestRepository repository) =>
        RepositoryUrlIdentity.NormalizeRepositoryUrl(repository.RepositoryUrl);
}
