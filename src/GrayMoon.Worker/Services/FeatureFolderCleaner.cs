using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services.Documents;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services;

public enum FeatureFolderCleanupOutcome
{
    /// <summary>The folder is gone (or was never there).</summary>
    Removed = 0,
    /// <summary>Something is still in use; the folder is marked with <see cref="PendingDeleteMarker"/> for a later pass.</summary>
    PendingDeletion = 1,
    /// <summary>A safety guard failed; nothing was deleted or marked.</summary>
    Refused = 2,
    /// <summary>The caller asked to clean only a marked folder, and this one carries no matching marker; nothing was touched.</summary>
    NotMarked = 3,
    /// <summary>Only for a check-only request: something exists at the folder path, and nothing was touched.</summary>
    Present = 4,
}

public sealed record FeatureFolderCleanupResult(FeatureFolderCleanupOutcome Outcome, int RemainingFileCount = 0, string? Message = null, string? ErrorCode = null);

/// <summary>
/// Deletes a removed Feature's leftover folder (<c>featureStorageRoot\&lt;Feature&gt;</c>), or marks it pending deletion
/// when files are still in use, so a later background pass can finish the job without asking anyone. Never ends or
/// inspects a process. Only ever deletes a direct child of the Feature storage root that holds no Git repository and no
/// still-registered worktree.
/// </summary>
public sealed class FeatureFolderCleaner(ILogger<FeatureFolderCleaner> logger, IRepositoryAccess access)
{
    private const string FeaturesFolderName = "features";

    /// <summary>
    /// What goes with a Feature without a record. GrayMoon writes the CodeGraph index, its configuration and the
    /// pending-delete marker again when they are needed. <c>.graymoon</c> is more than GrayMoon's document cache and context
    /// file: agents keep their notes there. It belongs to the Feature and is deleted with it; the Remove dialog says so.
    /// Files a person edits (graymoon.json, .gitignore) are not here:
    /// they belong to the worktree of the Workspace repository and go with the record of its removal.
    /// </summary>
    private static readonly HashSet<string> OwnEntries = new(RepositoryPathKey.DeletionComparer)
    {
        CodeGraphCli.DataFolderName,
        "codegraph.json",
        DocumentCatalogPaths.CacheFolderName,
        PendingDeleteMarker.FileName,
    };

    /// <summary>How many folder levels a Feature name with <c>/</c> may span when the sweep looks for marked folders.</summary>
    private const int MaxFeatureNameDepth = 8;

    public async Task<FeatureFolderCleanupResult> CleanupAsync(
        string? featureStorageRoot,
        string? featureRootPath,
        string? workspaceName,
        string? featureName,
        bool retry,
        bool requireMarker,
        CancellationToken ct,
        bool checkOnly = false,
        IReadOnlyCollection<string>? removedWorktreePaths = null)
    {
        var guardFailure = ValidatePaths(featureStorageRoot, featureRootPath);
        if (guardFailure != null)
        {
            logger.LogWarning("Feature folder cleanup refused for {FeatureRootPath}: {Guard}", featureRootPath, guardFailure);
            return new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.Refused, Message: guardFailure);
        }

        var root = Normalize(featureRootPath!);
        if (checkOnly)
        {
            // Read-only: a file, folder or link of that name all count as taken.
            return Path.Exists(root)
                ? new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.Present)
                : new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.Removed);
        }

        if (!Directory.Exists(root))
        {
            TryRemoveEmptyParents(Normalize(featureStorageRoot!), root);
            return new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.Removed);
        }

        var existingMarker = PendingDeleteMarker.TryRead(root);
        if (requireMarker && (existingMarker == null || !existingMarker.Names(root)))
            return new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.NotMarked);

        // A sweep only finishes a removal that was recorded for this Workspace and this Feature name. A marker that names
        // another Workspace or Feature (copied folder, shared storage root, forged file) is never acted on.
        if (requireMarker && existingMarker != null
            && MarkerConflictsWithRequest(existingMarker, Normalize(featureStorageRoot!), root, workspaceName) is { } conflict)
        {
            logger.LogWarning("Ignoring pending-delete marker in {Folder}: {Conflict}", root, conflict);
            return new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.NotMarked, Message: conflict);
        }

        var removedWorktrees = new HashSet<string>(
            (removedWorktreePaths ?? []).Where(Path.IsPathFullyQualified).Select(Normalize), RepositoryPathKey.DeletionComparer);
        if (ValidateTree(Normalize(featureStorageRoot!), root, removedWorktrees) is { } treeFailure)
            return Refuse(root, treeFailure);

        // The Worker's own handles (watchers, git processes) never block this delete; the marker is for foreign programs.
        IRepositoryExclusiveScope claim;
        try
        {
            claim = await access.AcquireExclusiveAsync([root], ct);
        }
        catch (RepositoryAccessException ex)
        {
            logger.LogError(ex, "Could not release the Worker's own handles on {FeatureRootPath}; nothing was deleted or marked.", root);
            return AnswerWithoutClaim(root, Normalize(featureStorageRoot!), workspaceName, existingMarker);
        }

        var marker = new PendingDeleteMarker(
            root,
            string.IsNullOrWhiteSpace(workspaceName) ? existingMarker?.Workspace : workspaceName,
            string.IsNullOrWhiteSpace(featureName) ? existingMarker?.Feature : featureName,
            existingMarker?.MarkedUtc ?? DateTime.UtcNow);

        using var scope = claim;

        // Re-check right before deleting: a repository or worktree may have appeared since the first check.
        // Nothing can appear after this one: a worktree add holds a lease on its folder for as long as it runs,
        // which the claim above has waited for and now refuses (GitWorktreeService.CreateWorktreeAsync).
        if (ValidateTree(Normalize(featureStorageRoot!), root, removedWorktrees) is { } lateFailure)
            return Refuse(root, lateFailure);

        // Everything here may go. That is recorded before the first file is deleted, and the record is deleted last: after a
        // cancel or a crash in between, what is left would otherwise look like content of unknown origin.
        TryWriteMarker(Path.Combine(root, PendingDeleteMarker.FileName), marker.Render());
        await GitWorktreeService.DeleteFolderRecursivelyWithRetryAsync(root, ct, retry);
        TryDeleteEmptyFolder(root);

        if (!Directory.Exists(root))
        {
            logger.LogInformation("Removed leftover Feature folder {FeatureRootPath}.", root);
            TryRemoveEmptyParents(Normalize(featureStorageRoot!), root);
            return new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.Removed);
        }

        var (remainingCount, _) = GitWorktreeService.ScanResidueFiles(root);
        WriteMarkers(root, marker);

        logger.LogInformation(
            "Feature folder {FeatureRootPath} is still in use ({Count} file(s) left); marked pending deletion.", root, remainingCount);
        return new FeatureFolderCleanupResult(
            FeatureFolderCleanupOutcome.PendingDeletion,
            remainingCount,
            "Some files are still in use. The folder is marked for deletion and will be removed later.");
    }

    /// <summary>
    /// The Worker itself still works in the folder, so the check of it is out of date. A marker written now would vouch for
    /// whatever that work leaves there; only a removal that is already recorded, and that the sweep will act on, stays pending.
    /// </summary>
    private static FeatureFolderCleanupResult AnswerWithoutClaim(
        string root, string storageRoot, string? workspaceName, PendingDeleteMarker? existingMarker)
    {
        if (existingMarker != null && existingMarker.Names(root) && MarkerConflictsWithRequest(existingMarker, storageRoot, root, workspaceName) == null)
        {
            var (count, _) = GitWorktreeService.ScanResidueFiles(root);
            return new FeatureFolderCleanupResult(
                FeatureFolderCleanupOutcome.PendingDeletion,
                count,
                "GrayMoon was still working in the folder. It stays marked for deletion and will be removed later.");
        }

        return new FeatureFolderCleanupResult(
            FeatureFolderCleanupOutcome.Refused,
            Message: "GrayMoon was still working in it, so nothing was deleted, and it will not be removed later. Delete it yourself when you no longer need it.");
    }

    private FeatureFolderCleanupResult Refuse(string root, (string Message, string? Code) failure)
    {
        logger.LogWarning("Feature folder cleanup refused for {FeatureRootPath}: {Guard}", root, failure.Message);
        return new FeatureFolderCleanupResult(FeatureFolderCleanupOutcome.Refused, Message: failure.Message, ErrorCode: failure.Code);
    }

    /// <summary>
    /// Folders under <paramref name="featureStorageRoot"/> carrying a marker whose <c>folder</c> is that same folder, except
    /// Features that still exist (<paramref name="excludeFeatureNames"/>, matched against the path below the root with
    /// <c>/</c> separators). Only descends through plain grouping folders (a Feature name with <c>/</c>): never into a
    /// marked folder, a Git checkout, or a link, and never deeper than a Feature name can nest.
    /// </summary>
    public IReadOnlyList<string> FindMarkedFolders(string featureStorageRoot, IReadOnlyCollection<string> excludeFeatureNames)
    {
        var storageRoot = Normalize(featureStorageRoot);
        if (!Directory.Exists(storageRoot) || IsReparsePoint(storageRoot))
            return [];

        var excluded = new HashSet<string>(excludeFeatureNames.Select(n => n.Trim('/')), StringComparer.OrdinalIgnoreCase);
        var marked = new List<string>();
        var pending = new Stack<(string Folder, int Depth)>();
        pending.Push((storageRoot, 0));
        while (pending.Count > 0)
        {
            var (folder, depth) = pending.Pop();
            IEnumerable<DirectoryInfo> children;
            try
            {
                children = new DirectoryInfo(folder).EnumerateDirectories().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not list {Folder} while looking for pending-delete folders.", folder);
                continue;
            }

            foreach (var child in children)
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                var featureName = Path.GetRelativePath(storageRoot, child.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (excluded.Contains(featureName))
                    continue;

                var marker = PendingDeleteMarker.TryRead(child.FullName);
                if (marker != null)
                {
                    if (marker.Names(child.FullName))
                        marked.Add(child.FullName);
                    else
                        logger.LogWarning("Ignoring pending-delete marker in {Folder}: it names {MarkerFolder}.", child.FullName, marker.Folder);
                    continue;
                }

                if (depth + 1 < MaxFeatureNameDepth && !Path.Exists(Path.Combine(child.FullName, ".git")))
                    pending.Push((child.FullName, depth + 1));
            }
        }

        return marked;
    }

    /// <summary>
    /// Null when the marker's recorded Workspace and Feature (when present) match the sweep's Workspace and the folder's
    /// path below the storage root; otherwise a short reason. Absent names (older markers) are tolerated.
    /// </summary>
    private static string? MarkerConflictsWithRequest(PendingDeleteMarker marker, string storageRoot, string root, string? workspaceName)
    {
        if (!string.IsNullOrWhiteSpace(workspaceName) && !string.IsNullOrWhiteSpace(marker.Workspace)
            && !string.Equals(marker.Workspace.Trim(), workspaceName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return $"it belongs to workspace \"{marker.Workspace}\", not \"{workspaceName}\".";
        }

        if (!string.IsNullOrWhiteSpace(marker.Feature))
        {
            var folderFeature = Path.GetRelativePath(storageRoot, root).Replace(Path.DirectorySeparatorChar, '/');
            if (!string.Equals(marker.Feature.Trim().Trim('/'), folderFeature, RepositoryPathKey.DeletionComparison))
                return $"it names Feature \"{marker.Feature}\" but the folder is \"{folderFeature}\".";
        }

        return null;
    }

    /// <summary>
    /// Pure path checks: both paths absolute, <paramref name="featureStorageRoot"/> a GrayMoon <c>features</c> folder, and
    /// <paramref name="featureRootPath"/> below it. Returns null when they pass.
    /// </summary>
    internal static string? ValidatePaths(string? featureStorageRoot, string? featureRootPath)
    {
        if (string.IsNullOrWhiteSpace(featureStorageRoot) || string.IsNullOrWhiteSpace(featureRootPath))
            return "Feature storage root and Feature folder are required.";
        if (!Path.IsPathFullyQualified(featureStorageRoot) || !Path.IsPathFullyQualified(featureRootPath))
            return "Feature storage root and Feature folder must be absolute paths.";

        string storageRoot;
        string root;
        try
        {
            storageRoot = Normalize(featureStorageRoot);
            root = Normalize(featureRootPath);
        }
        catch (Exception ex)
        {
            return $"Could not resolve the Feature folder: {ex.Message}";
        }

        if (string.Equals(Path.GetDirectoryName(storageRoot), storageRoot, StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(storageRoot) == null)
        {
            return "The Feature storage root cannot be a drive or file system root.";
        }

        // GrayMoon always keeps Features under "<storage>\<Workspace>\features"; anything else is not ours to delete.
        if (!string.Equals(Path.GetFileName(storageRoot), FeaturesFolderName, StringComparison.OrdinalIgnoreCase))
            return "The Feature storage root is not a GrayMoon features folder.";

        // A Feature name may contain '/', which nests its folder (features\team\login), so any depth below the root is fine.
        if (!IsStrictlyUnder(root, storageRoot))
            return "The folder is not under the Feature storage root.";

        return null;
    }

    /// <summary>
    /// Disk checks before anything is deleted: no reparse point at the storage root or the Feature folder, no
    /// <c>.git</c> folder anywhere (a real repository), no <c>.git</c> file that still points at an existing
    /// worktree registration, and none that points at a registration that is gone unless GrayMoon removed that worktree
    /// itself: <paramref name="removedWorktrees"/> names it, or a pending-delete marker does. A registration is also gone
    /// when the main repository was deleted and cloned again, and then the folder may hold the only copy of somebody's
    /// work. The same record is needed for a file in a folder without a <c>.git</c> file, except for
    /// <see cref="OwnEntries"/>; empty folders need none. The record of a worktree covers what lies in it, but not another
    /// worktree in it (the repositories lie inside the worktree of the Workspace repository).
    /// Never enters a reparse point. Returns null when they pass.
    /// </summary>
    private static (string Message, string? Code)? ValidateTree(
        string featureStorageRoot, string featureRootPath, IReadOnlySet<string> removedWorktrees)
    {
        if (IsReparsePoint(featureStorageRoot) || IsReparsePoint(featureRootPath))
            return ("The Feature folder or its storage root is a link.", null);

        var pending = new Stack<(string Folder, bool Marked, bool Covered)>();
        pending.Push((featureRootPath, PendingDeleteMarker.Covers(featureRootPath), false));
        while (pending.Count > 0)
        {
            var (folder, marked, covered) = pending.Pop();
            var atTop = string.Equals(folder, featureRootPath, RepositoryPathKey.DeletionComparison);
            var recorded = marked || removedWorktrees.Contains(folder);
            covered |= recorded;
            var gitPath = Path.Combine(folder, ".git");
            if (Directory.Exists(gitPath))
                return ($"Contains a Git repository ({Path.GetRelativePath(featureRootPath, folder)}).", null);
            if (File.Exists(gitPath))
            {
                if (IsLiveWorktreePointer(folder, gitPath))
                    return ($"Contains a Git worktree that is still registered ({Path.GetRelativePath(featureRootPath, folder)}).", null);
                if (!recorded)
                    return Disconnected(atTop ? null : Path.GetRelativePath(featureRootPath, folder));
            }

            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // What cannot be listed cannot be deleted either, but it is not known to be empty.
                if (covered)
                    continue;
                return Unknown(folder);
            }

            foreach (var entry in entries)
            {
                var childCovered = covered || (atTop && OwnEntries.Contains(entry.Name));
                if (entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    pending.Push((entry.FullName, marked || PendingDeleteMarker.IsRecordedInside(entry.FullName), childCovered));
                else if (!childCovered)
                    return Unknown(entry.FullName);
            }
        }

        return null;

        (string Message, string? Code) Unknown(string path)
        {
            var segments = Path.GetRelativePath(featureRootPath, path).Split(Path.DirectorySeparatorChar);
            return segments.Length > 1 || Directory.Exists(path)
                ? Disconnected(segments[0])
                : ($"'{segments[0]}' was not made by GrayMoon, so the Feature folder was kept. Move the file out or delete it.", WorktreeRemovalErrorCodes.UnknownFiles);
        }

        static (string Message, string? Code) Disconnected(string? name) =>
            ((name is null ? "" : name + ": ") + WorktreeRemovalErrorCodes.DisconnectedFolderMessage, WorktreeRemovalErrorCodes.DisconnectedFolder);
    }

    /// <summary>
    /// True when the <c>.git</c> file's <c>gitdir:</c> target still exists (Git still knows this worktree), or when the
    /// file cannot be read or understood.
    /// </summary>
    internal static bool IsLiveWorktreePointer(string folder, string gitFilePath)
    {
        try
        {
            var line = File.ReadLines(gitFilePath).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
            if (line == null)
                return true;
            var target = line["gitdir:".Length..].Trim();
            if (target.Length == 0)
                return true;
            var resolved = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(folder, target));
            return Directory.Exists(resolved);
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>The marker at the top, plus a copy in each leftover repository folder so a tool working there sees it.</summary>
    private void WriteMarkers(string root, PendingDeleteMarker marker)
    {
        var content = marker.Render();
        TryWriteMarker(Path.Combine(root, PendingDeleteMarker.FileName), content);

        IEnumerable<DirectoryInfo> children;
        try
        {
            children = new DirectoryInfo(root).EnumerateDirectories().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var child in children)
        {
            if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                TryWriteMarker(Path.Combine(child.FullName, PendingDeleteMarker.FileName), content);
        }
    }

    private void TryWriteMarker(string path, string content)
    {
        try
        {
            File.WriteAllText(path, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write pending-delete marker {MarkerPath}.", path);
        }
    }

    private static void TryDeleteEmptyFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use (for example a program's current folder); the caller marks it.
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// After a nested Feature folder (features\team\login) is gone, removes the parents it leaves empty, up to but never
    /// including the storage root.
    /// </summary>
    private void TryRemoveEmptyParents(string storageRoot, string removedFolder)
    {
        var parent = Path.GetDirectoryName(removedFolder);
        while (parent != null && IsStrictlyUnder(parent, storageRoot) && !IsReparsePoint(parent))
        {
            try
            {
                if (!Directory.Exists(parent) || Directory.EnumerateFileSystemEntries(parent).Any())
                    return;
                Directory.Delete(parent, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not remove empty folder {Folder}.", parent);
                return;
            }

            parent = Path.GetDirectoryName(parent);
        }
    }

    private static bool IsStrictlyUnder(string path, string ancestor)
    {
        var prefix = ancestor + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, RepositoryPathKey.DeletionComparison);
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
