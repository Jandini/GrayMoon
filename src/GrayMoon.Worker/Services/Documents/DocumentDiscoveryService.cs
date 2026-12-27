using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Services.Documents;

/// <param name="Rows">Every markdown file seen, with its last-write time.</param>
/// <param name="InaccessiblePrefixes">Folders that could not be read, each as a relative path ending in <c>/</c>.</param>
/// <param name="LimitExceeded">The walk stopped at the document cap; <paramref name="Rows"/> is incomplete.</param>
/// <param name="DirectoriesVisited">How many folders were read.</param>
public sealed record DocumentDiscoveryResult(
    IReadOnlyList<DocumentCatalogRow> Rows,
    IReadOnlyList<string> InaccessiblePrefixes,
    bool LimitExceeded,
    int DirectoriesVisited);

/// <summary>The file system as the walk sees it. Replaced in tests to stage a folder that cannot be read.</summary>
public interface IDocumentFileSystem
{
    /// <summary>The entries directly inside <paramref name="directory"/>. Throws when the folder cannot be read.</summary>
    IEnumerable<FileSystemInfo> Enumerate(string directory);
}

public sealed class DocumentFileSystem : IDocumentFileSystem
{
    private static readonly EnumerationOptions Options = new()
    {
        // Hidden and system entries are documents too; an unreadable folder must be reported, not skipped.
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    public IEnumerable<FileSystemInfo> Enumerate(string directory) =>
        new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Options);
}

/// <summary>
/// Walks a context root once and lists its markdown files: names and last-write times only, no file is opened.
/// Everything below the root counts, whatever Git ignores, except Git metadata and the documents cache. Links to
/// folders are not followed; a file that is a link is listed only when it stays inside the root.
/// </summary>
public sealed class DocumentDiscoveryService(IDocumentFileSystem fileSystem)
{
    /// <summary>Most documents one catalog holds. A root with more fails the scan instead of growing without bound.</summary>
    public const int MaxCatalogDocuments = 200_000;

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(2);

    public DocumentDiscoveryResult Discover(
        string contextRoot,
        CancellationToken cancellationToken,
        Action<string>? reportProgress = null,
        int maxDocuments = MaxCatalogDocuments)
    {
        var rows = new List<DocumentCatalogRow>();
        var inaccessible = new List<string>();
        var pending = new Stack<(string FullPath, string RelativePath)>();
        pending.Push((contextRoot, string.Empty));
        var visited = 0;
        var lastProgress = Environment.TickCount64;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, relativeDirectory) = pending.Pop();
            visited++;

            try
            {
                foreach (var entry in fileSystem.Enumerate(directory))
                {
                    var name = entry.Name;
                    var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (isLink
                            || string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)
                            || (relativeDirectory.Length == 0
                                && string.Equals(name, DocumentCatalogPaths.CacheFolderName, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        pending.Push((entry.FullName, relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name));
                        continue;
                    }

                    if (!MarkdownFileExtensions.IsMarkdownPath(name))
                        continue;
                    if (isLink && RepositoryPathContainment.GetEscapeReason(contextRoot, entry.FullName, hasOtherRepositories: true) != null)
                        continue;

                    if (rows.Count >= maxDocuments)
                        return new DocumentDiscoveryResult(rows, inaccessible, LimitExceeded: true, visited);

                    rows.Add(new DocumentCatalogRow(
                        relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name,
                        entry.LastWriteTimeUtc.Ticks));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // The root itself must be readable: without it there is no scan to speak of.
                if (relativeDirectory.Length == 0)
                    throw;
                inaccessible.Add(relativeDirectory + "/");
            }

            if (reportProgress != null && Environment.TickCount64 - lastProgress >= ProgressInterval.TotalMilliseconds)
            {
                lastProgress = Environment.TickCount64;
                reportProgress($"Scanned {visited} folders, {rows.Count} documents so far");
            }
        }

        return new DocumentDiscoveryResult(rows, inaccessible, LimitExceeded: false, visited);
    }
}
