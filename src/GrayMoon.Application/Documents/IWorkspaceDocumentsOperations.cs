using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.Application.Documents;

/// <summary>One markdown file of a context root, as the catalog last saw it.</summary>
/// <param name="RelativePath">Path relative to the context root, with <c>/</c> separators.</param>
/// <param name="ModifiedUtcTicks">Last-write time of the file, UTC ticks.</param>
public sealed record DocumentCatalogEntry(string RelativePath, long ModifiedUtcTicks);

/// <summary>State names of a catalog read, a scan and a file read. The Worker sends them as text.</summary>
public static class DocumentStates
{
    public const string Ready = "ready";
    public const string Missing = "missing";
    public const string Conflict = "conflict";
    public const string RootMissing = "rootMissing";
    public const string Busy = "busy";
    public const string RemovalInProgress = "removalInProgress";
    public const string Unavailable = "unavailable";
    public const string Success = "success";
    public const string Partial = "partial";
    public const string Cancelled = "cancelled";
    public const string LimitExceeded = "limitExceeded";
    public const string Failed = "failed";
    public const string Ok = "ok";
    public const string FileMissing = "missing";
}

/// <summary>The whole catalog of a context root, or why there is none to show.</summary>
/// <param name="State">ready, missing (the next scan builds it), conflict, rootMissing, busy, removalInProgress, unavailable or failed.</param>
public sealed record DocumentCatalogSnapshot(
    string State,
    string? Message,
    IReadOnlyList<DocumentCatalogEntry> Entries,
    long? LastFullScanUtcTicks,
    bool LastScanWasPartial)
{
    public bool IsReady => State == DocumentStates.Ready;
}

/// <summary>The outcome of one scan of a context root.</summary>
/// <param name="Outcome">success, partial, cancelled, limitExceeded, conflict, rootMissing, busy, removalInProgress, unavailable or failed.</param>
public sealed record DocumentScanResult(
    string Outcome,
    string? Message,
    int DocumentCount,
    int Added,
    int Updated,
    int Removed,
    bool Rebuilt,
    IReadOnlyList<string> InaccessiblePrefixes,
    int InaccessibleCount,
    long DurationMilliseconds)
{
    /// <summary>The scan saw the whole root and replaced the catalog.</summary>
    public bool IsComplete => Outcome == DocumentStates.Success;

    /// <summary>The catalog was written (completely, or without the folders that could not be read).</summary>
    public bool Published => Outcome is DocumentStates.Success or DocumentStates.Partial;
}

/// <summary>One file read from a context root.</summary>
/// <param name="State">ok, missing, denied, outsideRoot, invalidPath, tooLarge, binary, rootMissing, removalInProgress, unavailable or failed.</param>
public sealed record DocumentFileResult(
    string State,
    string? Message,
    string? Content,
    byte[]? Bytes,
    string? ContentType,
    long? ModifiedUtcTicks)
{
    public bool IsOk => State == DocumentStates.Ok;

    /// <summary>The Worker confirmed the file is not there (and dropped its catalog row).</summary>
    public bool IsMissing => State == DocumentStates.FileMissing;
}

/// <summary>A configured repository whose working tree lies at or below the context root.</summary>
/// <param name="RelativePrefix">Its folder relative to the context root, with <c>/</c> separators; empty for a repository at the root.</param>
/// <param name="HasStoredStatus">A Git status of this repository is stored for the context. Without one its files are "unknown", not "clean".</param>
public sealed record DocumentRepositoryRoot(
    int WorkspaceRepositoryId,
    int RepositoryId,
    string RepositoryName,
    string RelativePrefix,
    bool HasStoredStatus);

/// <summary>A changed markdown file from the stored Git Changes projection of the context.</summary>
/// <param name="RepositoryPath">Path relative to its repository.</param>
public sealed record DocumentChange(
    int WorkspaceRepositoryId,
    string RepositoryPath,
    string? OriginalPath,
    GitChangeKind IndexChange,
    GitChangeKind WorktreeChange,
    bool IsConflicted)
{
    public bool IsStaged => IndexChange != GitChangeKind.None;

    public bool IsChanged => WorktreeChange != GitChangeKind.None;
}

/// <summary>What Git knows about the markdown files of a context: read from the stored projection, never from Git.</summary>
/// <param name="NewestStatusUtcTicks">When the Worker read the newest stored Git status of these repositories, UTC ticks of its clock; null when none is stored.</param>
public sealed record DocumentGitOverlay(
    IReadOnlyList<DocumentRepositoryRoot> Repositories,
    IReadOnlyList<DocumentChange> Changes,
    long? NewestStatusUtcTicks = null)
{
    public static DocumentGitOverlay Empty { get; } = new([], []);
}

/// <summary>Before and after content of one changed document.</summary>
public sealed record DocumentDiffResult(bool Success, string? ErrorMessage, GitDiffDocument? Diff);

/// <summary>
/// The Documents page's one door to the catalog, the files and the Git projection of a context. The catalog is a
/// disposable SQLite file on the Worker's host inside the context root; nothing here touches the App database
/// except to read the stored Git Changes projection.
/// </summary>
public interface IWorkspaceDocumentsOperations
{
    /// <summary>Reads the stored catalog. Never scans the disk.</summary>
    Task<DocumentCatalogSnapshot> ReadCatalogAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>Scans the context root for markdown files and replaces the catalog. A scan already running for the root is joined.</summary>
    Task<DocumentScanResult> ScanAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>Reads one file by its path relative to the context root. The Worker validates the path and keeps the catalog row current.</summary>
    Task<DocumentFileResult> ReadFileAsync(WorkspaceFeatureContextId contextId, string relativePath, bool asImage, CancellationToken cancellationToken);

    /// <summary>Repositories under the context root and the changed markdown files the stored projection reports.</summary>
    Task<DocumentGitOverlay> GetGitOverlayAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>Before and after content of a changed document: HEAD to index when <paramref name="staged"/>, else index to working tree.</summary>
    Task<DocumentDiffResult> GetDiffAsync(
        WorkspaceFeatureContextId contextId, int workspaceRepositoryId, string repositoryPath, bool staged, CancellationToken cancellationToken);

    /// <summary>One Git status refresh of the context, as the Changes page's Refresh does. Returns an error text, or null.</summary>
    Task<string?> RefreshGitStatusAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>A GitHub token for the images of a private repository's documents; null when there is none.</summary>
    Task<string?> GetImageTokenAsync(int workspaceRepositoryId, CancellationToken cancellationToken);
}
