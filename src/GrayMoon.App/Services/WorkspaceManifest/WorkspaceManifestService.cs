using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.WorkspaceManifest;

// Inside the namespace, so WorkspaceManifest binds to the type and not to this namespace.
using GrayMoon.Common.Manifest;
using IWorkspaceManifestService = GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService;
using WorkspaceManifestDrift = GrayMoon.Application.WorkspaceManifest.WorkspaceManifestDrift;
using WorkspaceRepositoryReferenceRevisionChange = GrayMoon.Application.WorkspaceManifest.WorkspaceRepositoryReferenceRevisionChange;
using WorkspaceRepositoryTagPinChange = GrayMoon.Application.WorkspaceManifest.WorkspaceRepositoryTagPinChange;
using WorkspaceVersionFilesState = GrayMoon.Application.WorkspaceManifest.WorkspaceVersionFilesState;
using WorkspaceVersionFilesStatus = GrayMoon.Application.WorkspaceManifest.WorkspaceVersionFilesStatus;

/// <summary>
/// Builds, writes and compares the Workspace definition (<c>graymoon.json</c>) and the managed <c>.gitignore</c>
/// section of the Workspace repository (D5, D8, D11, D12). The file's name and format come from
/// <see cref="IWorkspaceManifestFile"/>. Uses factory-created contexts, so it is safe to run outside the circuit's DbContext.
/// </summary>
public sealed class WorkspaceManifestService(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceManifestFile manifestFile,
    IWorkerBridge workerBridge,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    ILogger<WorkspaceManifestService> logger,
    WorkspaceLocalSettings? localSettings = null) : IWorkspaceManifestService
{
    internal const string NoWorkspaceRepositoryMessage = "No Workspace repository";

    /// <summary>Shown when Use CodeGraph is saved and the flag cannot be stored because there is no Workspace repository.</summary>
    public const string CodeGraphNeedsWorkspaceRepositoryMessage =
        "CodeGraph lives in the Workspace definition and needs a Workspace repository.";

    public const string McpNeedsWorkspaceRepositoryMessage =
        "Letting AI agents use GrayMoon is a setting of the Workspace definition and needs a Workspace repository.";

    public const string DefinitionChangedOnDiskMessage = "graymoon.json changed on disk. Nothing was written to it.";

    public const string DefinitionNotFoundMessage = "The Workspace definition was not found.";

    /// <summary>
    /// One gate per Workspace for the read-change-write of recorded revisions (tag pins and the revisions of
    /// read-only repositories). Repositories of one Workspace are checked out in parallel, each in its own scope,
    /// so without it two changes read the same file and the later write drops the earlier one.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> TagPinGates = new();

    /// <summary>Set by <see cref="ForContext"/>; null means the special Workspace.</summary>
    private WorkspaceFeatureContextId? _targetContextId;

    public IWorkspaceManifestService ForContext(WorkspaceFeatureContextId contextId) =>
        new WorkspaceManifestService(dbContextFactory, manifestFile, workerBridge, pathResolver, contextResolver, logger, localSettings)
        {
            _targetContextId = contextId,
        };

    public async Task<WorkspaceManifest> BuildFromDatabaseAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var workspace = await db.Workspaces
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        var sourceLinks = await db.WorkspaceRepositories
            .AsNoTracking()
            .Include(l => l.Repository)
            .ThenInclude(r => r!.Connector)
            .Where(l => l.WorkspaceId == workspaceId && l.Role == WorkspaceRepositoryRole.Source)
            .ToListAsync(cancellationToken);
        var sourceRepositories = sourceLinks
            .Where(l => l.Repository is not null)
            .Select(l => l.Repository!)
            .ToList();

        // Read-only state is written only when there is some: the default for new repositories is on, or at least
        // one Source is read-only. Then every entry says true or false, so the file never relies on a default.
        // Otherwise nothing is written and the file stays readable by every GrayMoon. Only the shared state is written:
        // this computer's overrides (graymoon.local.json) never reach the shared definition.
        var writeReference = workspace.SharedReferenceDefault || sourceLinks.Any(l => l.SharedIsReference);
        var referenceByRepositoryId = sourceLinks.ToDictionary(l => l.RepositoryId, l => l.SharedIsReference);

        var connectors = sourceRepositories
            .Select(r => r.Connector)
            .Where(c => c is { ConnectorType: ConnectorType.GitHub })
            .Select(c => ConnectorUrl(c))
            .Where(url => url.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(url => url, StringComparer.OrdinalIgnoreCase)
            .Select(url => new WorkspaceManifestConnector("github", url))
            .ToList();

        var repositories = sourceRepositories
            .Select(r => new WorkspaceManifestRepository(
                r.RepositoryName,
                r.CloneUrl,
                ConnectorUrl(r.Connector),
                Reference: writeReference ? referenceByRepositoryId[r.RepositoryId] : null))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var versionFiles = await BuildVersionFilesAsync(db, workspaceId, cancellationToken);

        // A Workspace with no read-only state is built as version 1; WorkspaceManifestSchemaPolicy.KeepSchema lifts
        // it to the version of the definition already on disk, so one that reached version 2 stays there.
        return new WorkspaceManifest(
            writeReference ? manifestFile.CurrentSchemaVersion : WorkspaceManifestFile.SchemaVersion,
            new WorkspaceManifestWorkspace(
                new WorkspaceManifestProfile(
                    WorkspaceManifestProfileNames.ToManifest(workspace.Type),
                    WorkspaceManifestProfileNames.ToManifest(workspace.VersioningMode),
                    WorkspaceManifestProfileNames.ToManifest(workspace.CiProvider)),
                writeReference ? workspace.SharedReferenceDefault : null),
            connectors,
            repositories,
            VersionFiles: versionFiles.Count > 0 ? versionFiles : null);
    }

    /// <summary>
    /// Every configured version file of a repository still linked to the Workspace (Source or Workspace role). A
    /// configuration whose pattern has no lines is left out.
    /// </summary>
    private static async Task<List<WorkspaceManifestVersionFile>> BuildVersionFilesAsync(
        AppDbContext db,
        int workspaceId,
        CancellationToken cancellationToken)
    {
        var linkedRepositoryIds = db.WorkspaceRepositories
            .Where(l => l.WorkspaceId == workspaceId)
            .Select(l => l.RepositoryId);

        var rows = await db.WorkspaceFileVersionConfigs
            .AsNoTracking()
            .Where(c => c.File!.WorkspaceId == workspaceId && linkedRepositoryIds.Contains(c.File.RepositoryId))
            .Select(c => new { c.File!.Repository!.RepositoryName, c.File.FilePath, c.VersionPattern })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new WorkspaceManifestVersionFile(
                r.RepositoryName,
                WorkspaceManifestVersionFile.NormalizePath(r.FilePath),
                WorkspaceManifestVersionFile.SplitPattern(r.VersionPattern)))
            .Where(f => f.Path.Length > 0 && f.Pattern.Count > 0)
            .OrderBy(f => f.Repository, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<OperationResult> WriteVersionFilesAsync(
        int workspaceId, string? expectedSha256, CancellationToken cancellationToken = default)
    {
        // The same gate as the recorded revisions: GrayMoon's own writes of the file do not conflict with each other.
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            if (!read.Found || string.IsNullOrWhiteSpace(read.Content))
                return OperationResult.Fail(DefinitionNotFoundMessage);

            var readSha = WorkspaceLocalSettings.Hash(read.Content);
            if (!string.Equals(readSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return OperationResult.Fail(DefinitionChangedOnDiskMessage);
            if (!manifestFile.TryParse(read.Content, out var manifest, out var parseError) || manifest is null)
                return OperationResult.Fail(parseError ?? "The Workspace definition could not be read.");

            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var versionFiles = await WithUnlinkedEntriesAsync(
                db, workspaceId, await BuildVersionFilesAsync(db, workspaceId, cancellationToken), manifest.VersionFiles, cancellationToken);
            var content = manifestFile.Serialize(manifest with { VersionFiles = versionFiles.Count > 0 ? versionFiles : null });
            if (string.Equals(content, read.Content.Replace("\r\n", "\n"), StringComparison.Ordinal))
                return OperationResult.Ok();

            // The file is updated in the working tree only. The user commits the Workspace repository.
            var write = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
                workerBridge, args, manifestFile.FileName, content, readSha, cancellationToken);

            // The Worker reads text without its byte order mark but hashes the bytes: a file that has one is still
            // the file that was read.
            if (write is { Conflict: true, CurrentSha256: { } currentSha }
                && string.Equals(currentSha, WorkspaceLocalSettings.Hash("\uFEFF" + read.Content), StringComparison.OrdinalIgnoreCase))
            {
                write = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
                    workerBridge, args, manifestFile.FileName, content, currentSha, cancellationToken);
            }

            if (write.Conflict)
                return OperationResult.Fail(DefinitionChangedOnDiskMessage);
            return write.Error is null ? OperationResult.Ok() : OperationResult.Fail(write.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing version files to the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<WorkspaceVersionFilesState> CheckVersionFilesAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new WorkspaceVersionFilesState(WorkspaceVersionFilesStatus.NoWorkspaceRepository);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return new WorkspaceVersionFilesState(WorkspaceVersionFilesStatus.Unreadable) { Error = read.Error };
            if (!read.Found)
                return new WorkspaceVersionFilesState(WorkspaceVersionFilesStatus.Missing);
            var content = read.Content ?? string.Empty;
            if (!manifestFile.TryParse(content, out var manifest, out var parseError) || manifest is null)
                return new WorkspaceVersionFilesState(WorkspaceVersionFilesStatus.Unreadable) { Error = parseError };

            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var linkedNames = await LinkedRepositoryNamesAsync(db, workspaceId, cancellationToken);
            var disk = VersionFilesByKey((manifest.VersionFiles ?? []).Where(f => linkedNames.Contains(f.Repository)));
            var database = VersionFilesByKey(await BuildVersionFilesAsync(db, workspaceId, cancellationToken));

            var changed = disk
                .Where(p => database.TryGetValue(p.Key, out var lines) && !lines.SequenceEqual(p.Value, StringComparer.Ordinal))
                .Select(p => p.Key)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var onlyOnDisk = disk.Keys.Where(k => !database.ContainsKey(k)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var onlyInGrayMoon = database.Keys.Where(k => !disk.ContainsKey(k)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var differs = changed.Count > 0 || onlyOnDisk.Count > 0 || onlyInGrayMoon.Count > 0;
            return new WorkspaceVersionFilesState(differs ? WorkspaceVersionFilesStatus.Differs : WorkspaceVersionFilesStatus.InSync)
            {
                Sha256 = WorkspaceLocalSettings.Hash(content),
                Changed = changed,
                OnlyOnDisk = onlyOnDisk,
                OnlyInGrayMoon = onlyInGrayMoon,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Comparing version files with the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return new WorkspaceVersionFilesState(WorkspaceVersionFilesStatus.Unreadable) { Error = ex.Message };
        }
    }

    public async Task<OperationResult> ReloadVersionFilesFromDefinitionAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            if (!read.Found || string.IsNullOrWhiteSpace(read.Content))
                return OperationResult.Fail(DefinitionNotFoundMessage);
            if (!manifestFile.TryParse(read.Content, out var manifest, out var parseError) || manifest is null)
                return OperationResult.Fail(parseError ?? "The Workspace definition could not be read.");

            await ApplyVersionFilesToDatabaseAsync(workspaceId, manifest.VersionFiles ?? [], removeUnlisted: true, cancellationToken);
            return OperationResult.Ok();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reloading version files from the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Pattern lines by <c>repository/path</c>. Entries without a path or lines are left out; the last of a duplicate
    /// wins, as on import.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> VersionFilesByKey(IEnumerable<WorkspaceManifestVersionFile> files)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var path = WorkspaceManifestVersionFile.NormalizePath(file.Path);
            var lines = WorkspaceManifestVersionFile.SplitPattern(file.PatternText());
            if (path.Length > 0 && lines.Count > 0)
                result[$"{file.Repository}/{path}"] = lines;
        }

        return result;
    }

    private static async Task<HashSet<string>> LinkedRepositoryNamesAsync(
        AppDbContext db, int workspaceId, CancellationToken cancellationToken) =>
        (await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && l.Repository != null)
            .Select(l => l.Repository!.RepositoryName)
            .ToListAsync(cancellationToken))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> MergeVersionFilesIntoDatabaseAsync(
        int workspaceId,
        IReadOnlyList<WorkspaceManifestVersionFile>? versionFiles,
        CancellationToken cancellationToken = default)
    {
        if (versionFiles is not { Count: > 0 })
            return [];

        return await ApplyVersionFilesToDatabaseAsync(workspaceId, versionFiles, removeUnlisted: false, cancellationToken);
    }

    /// <summary>
    /// Adds and replaces version configurations from definition entries. With <paramref name="removeUnlisted"/> the
    /// configurations of linked repositories that no entry names are removed in the same save; their files stay.
    /// </summary>
    private async Task<List<string>> ApplyVersionFilesToDatabaseAsync(
        int workspaceId,
        IReadOnlyList<WorkspaceManifestVersionFile> versionFiles,
        bool removeUnlisted,
        CancellationToken cancellationToken)
    {
        var skipped = new List<string>();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repositoryIdsByName = (await db.WorkspaceRepositories
                .AsNoTracking()
                .Where(l => l.WorkspaceId == workspaceId && l.Repository != null)
                .Select(l => new { l.RepositoryId, l.Repository!.RepositoryName })
                .ToListAsync(cancellationToken))
            .GroupBy(l => l.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().RepositoryId, StringComparer.OrdinalIgnoreCase);

        var files = await db.WorkspaceFiles
            .Where(f => f.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        var configs = await db.WorkspaceFileVersionConfigs
            .Where(c => c.File!.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        var listed = new HashSet<WorkspaceFileVersionConfig>();
        foreach (var entry in versionFiles)
        {
            var path = WorkspaceManifestVersionFile.NormalizePath(entry.Path);
            if (entry.Pattern.Count == 0 || path.Length == 0)
                continue;

            if (!repositoryIdsByName.TryGetValue(entry.Repository, out var repositoryId))
            {
                skipped.Add($"{entry.Repository}/{path}");
                continue;
            }

            var file = files.FirstOrDefault(f =>
                f.RepositoryId == repositoryId
                && string.Equals(WorkspaceManifestVersionFile.NormalizePath(f.FilePath), path, StringComparison.OrdinalIgnoreCase));
            if (file is null)
            {
                file = new WorkspaceFile
                {
                    WorkspaceId = workspaceId,
                    RepositoryId = repositoryId,
                    FileName = Path.GetFileName(path),
                    FilePath = path,
                };
                db.WorkspaceFiles.Add(file);
                files.Add(file);
            }

            // The definition is the source of truth: its pattern replaces the one in the database.
            var pattern = entry.PatternText();
            // Tracked configs have their File fixed up by EF, so this also finds one added earlier in this loop.
            var config = configs.FirstOrDefault(c => ReferenceEquals(c.File, file));
            if (config is null)
            {
                config = new WorkspaceFileVersionConfig { File = file, VersionPattern = pattern };
                db.WorkspaceFileVersionConfigs.Add(config);
                configs.Add(config);
            }
            else
            {
                config.VersionPattern = pattern;
            }

            listed.Add(config);
        }

        if (removeUnlisted)
        {
            var linkedIds = repositoryIdsByName.Values.ToHashSet();
            db.WorkspaceFileVersionConfigs.RemoveRange(
                configs.Where(c => !listed.Contains(c) && linkedIds.Contains(c.File!.RepositoryId)));
        }

        await db.SaveChangesAsync(cancellationToken);
        if (skipped.Count > 0)
        {
            logger.LogInformation(
                "Version files of repositories not in the Workspace were not imported. WorkspaceId={WorkspaceId} Files={Files}",
                workspaceId, string.Join(", ", skipped));
        }

        return skipped;
    }

    public async Task<OperationResult> MergeVersionFilesFromDefinitionAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            // Only the Workspace repository is read; a source repository's own graymoon.json is never looked at.
            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            if (!read.Found || string.IsNullOrWhiteSpace(read.Content))
                return OperationResult.Ok();
            if (!manifestFile.TryParse(read.Content, out var manifest, out var parseError) || manifest is null)
                return OperationResult.Fail(parseError ?? "The Workspace definition could not be read.");

            await MergeVersionFilesIntoDatabaseAsync(workspaceId, manifest.VersionFiles, cancellationToken);
            return OperationResult.Ok();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Importing version files from the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// The version files to write: those of the database, plus the entries already in the file whose repository is not
    /// linked to the Workspace. Those could not be imported (see <see cref="MergeVersionFilesIntoDatabaseAsync"/>), so
    /// dropping them would lose them. An entry of a linked repository is not kept: the database is authoritative for it,
    /// and <see cref="WriteVersionFilesAsync"/> runs only on a file the caller compared with the database.
    /// </summary>
    private static async Task<List<WorkspaceManifestVersionFile>> WithUnlinkedEntriesAsync(
        AppDbContext db,
        int workspaceId,
        List<WorkspaceManifestVersionFile> databaseFiles,
        IReadOnlyList<WorkspaceManifestVersionFile>? fileEntries,
        CancellationToken cancellationToken)
    {
        if (fileEntries is not { Count: > 0 })
            return databaseFiles;

        var linkedNames = await LinkedRepositoryNamesAsync(db, workspaceId, cancellationToken);

        var result = databaseFiles.ToList();
        foreach (var entry in fileEntries)
        {
            var path = WorkspaceManifestVersionFile.NormalizePath(entry.Path);
            if (path.Length == 0 || entry.Pattern.Count == 0 || linkedNames.Contains(entry.Repository))
                continue;
            if (result.Any(f => string.Equals(f.Repository, entry.Repository, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add(entry with { Path = path });
        }

        return result
            .OrderBy(f => f.Repository, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<OperationResult> WriteAuthoritativeManifestAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var manifest = await BuildFromDatabaseAsync(workspaceId, cancellationToken);
            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail($"Could not read the Workspace definition: {read.Error}");
            WorkspaceManifest? existing = null;
            if (read.Found
                && !string.IsNullOrWhiteSpace(read.Content)
                && (!manifestFile.TryParse(read.Content, out existing, out var existingError) || existing is null))
            {
                // A definition this GrayMoon cannot read is never replaced: it may hold what a person or a newer
                // GrayMoon wrote, and the file-owned sections have no copy anywhere else.
                return OperationResult.Fail(
                    $"{manifestFile.FileName} could not be read ({existingError ?? "unknown error"}). Nothing was written; fix the file by hand.");
            }

            if (existing is not null)
            {
                manifest = WorkspaceManifestSchemaPolicy.KeepSchema(manifest, existing);
                manifest = WorkspaceRepositoryRevisionPins.CopyOnto(manifest, existing);
                // File-owned sections: the database has no copy of them, so the file's value is kept.
                manifest = manifest with { CodeGraph = existing.CodeGraph, Ai = existing.Ai, Mcp = existing.Mcp, AgentSkills = existing.AgentSkills };

                // The Versions page is the only writer of versionFiles in an existing file, after it compared them with the
                // database: an edit made outside GrayMoon must not be lost because a repository or the profile changed.
                manifest = manifest with { VersionFiles = existing.VersionFiles };
            }

            var content = manifestFile.Serialize(manifest);
            // The Worker writes only when the content differs (onlyIfChanged), so an unchanged definition is not rewritten.
            return await WorkspaceRepositoryFileAccess.WriteAsync(
                workerBridge, args, manifestFile.FileName, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    public Task<OperationResult> SetRepositoryTagPinsAsync(
        int workspaceId,
        IReadOnlyList<WorkspaceRepositoryTagPinChange> changes,
        CancellationToken cancellationToken = default) =>
        changes.Count == 0
            ? Task.FromResult(OperationResult.Ok())
            : UpdateRecordedRevisionsAsync(
                workspaceId,
                manifest => WorkspaceRepositoryRevisionPins.TryApply(manifest, changes, out var updated, out var error)
                    ? (updated, null)
                    : (null, error ?? "The repository tag could not be recorded."),
                "Recording repository tag pins failed.",
                cancellationToken);

    public Task<OperationResult> SetRepositoryReferenceRevisionsAsync(
        int workspaceId,
        IReadOnlyList<WorkspaceRepositoryReferenceRevisionChange> changes,
        CancellationToken cancellationToken = default) =>
        changes.Count == 0
            ? Task.FromResult(OperationResult.Ok())
            : UpdateRecordedRevisionsAsync(
                workspaceId,
                manifest => WorkspaceRepositoryRevisionPins.TryApply(manifest, changes, out var updated, out var error)
                    ? (updated, null)
                    : (null, error ?? "The repository revision could not be recorded."),
                "Recording read only repository revisions failed.",
                cancellationToken);

    /// <summary>
    /// Reads the definition, applies <paramref name="apply"/> and writes the file when its content changed, under
    /// the Workspace's gate. Never throws except for cancellation.
    /// </summary>
    private async Task<OperationResult> UpdateRecordedRevisionsAsync(
        int workspaceId,
        Func<WorkspaceManifest, (WorkspaceManifest? Updated, string? Error)> apply,
        string failureLogMessage,
        CancellationToken cancellationToken)
    {
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            if (!read.Found || string.IsNullOrWhiteSpace(read.Content))
                return OperationResult.Fail(DefinitionNotFoundMessage);
            if (!manifestFile.TryParse(read.Content, out var manifest, out var parseError) || manifest is null)
                return OperationResult.Fail(parseError ?? "The Workspace definition could not be read.");

            var (updated, applyError) = apply(manifest);
            if (updated is null)
                return OperationResult.Fail(applyError ?? "The Workspace definition could not be updated.");

            var content = manifestFile.Serialize(updated);
            if (string.Equals(content, read.Content.Replace("\r\n", "\n"), StringComparison.Ordinal))
                return OperationResult.Ok();

            // The file is updated in the working tree only. The user commits the Workspace repository.
            return await WorkspaceRepositoryFileAccess.WriteAsync(
                workerBridge, args, manifestFile.FileName, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Failure} WorkspaceId={WorkspaceId}", failureLogMessage, workspaceId);
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OperationResult> WriteManagedGitIgnoreAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, WorkspaceRepositoryFileAccess.GitIgnoreFilePath, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);

            var manifest = await BuildFromDatabaseAsync(workspaceId, cancellationToken);
            // CodeGraph's data folder and graymoon.local.json are never committed, whatever anyone's switches say:
            // otherwise `codegraph uninit` (which deletes the folder) leaves tracked files deleted and git refuses to
            // remove the Feature worktree, and personal settings would be shared.
            var content = ManagedGitIgnoreSection.Apply(read.Content, manifest.Repositories.Select(r => r.Name));
            return await WorkspaceRepositoryFileAccess.WriteAsync(
                workerBridge, args, WorkspaceRepositoryFileAccess.GitIgnoreFilePath, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing the managed .gitignore section failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    public async Task<bool> IsCodeGraphEnabledAsync(int workspaceId, CancellationToken cancellationToken = default)
        => await GetCodeGraphSwitchAsync(workspaceId, cancellationToken) == true;

    public async Task<OperationResult> SetCodeGraphLocalAsync(int workspaceId, bool? enabled, CancellationToken cancellationToken = default) =>
        localSettings is null
            ? OperationResult.Fail(WorkspaceLocalSettings.NoWorkspaceRepositoryMessage)
            : await localSettings.UpdateAsync(workspaceId, m => m with { CodeGraph = enabled }, cancellationToken);

    public Task<OperationResult> SetCodeGraphEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default) =>
        SetFileOwnedSwitchAsync(workspaceId, m => m with { CodeGraph = enabled }, CodeGraphNeedsWorkspaceRepositoryMessage, "codegraph", cancellationToken);

    public async Task<OperationResult> SetMcpEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        var result = await SetFileOwnedSwitchAsync(
            workspaceId, m => m with { Mcp = enabled }, McpNeedsWorkspaceRepositoryMessage, "mcp", cancellationToken);
        // The stored copy is the effective value: an override of this computer still wins over the shared one.
        if (result.Success)
            await GetMcpSettingAsync(workspaceId, cancellationToken);
        return result;
    }

    public async Task<bool?> GetMcpSwitchAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        (await GetMcpSettingAsync(workspaceId, cancellationToken))?.Effective.Value;

    public async Task<WorkspaceSwitchSetting?> GetMcpSettingAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
            {
                await StoreMcpSwitchAsync(workspaceId, false, cancellationToken);
                return new WorkspaceSwitchSetting(null, null, default) { HasWorkspaceRepository = false };
            }

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            // A read that failed says nothing about the switch: the stored copy is left as it is.
            if (read.Error is not null)
                return null;
            WorkspaceManifest? manifest = null;
            if (read.Found && !manifestFile.TryParse(read.Content ?? string.Empty, out manifest, out _))
                return null;

            var local = await ReadLocalAsync(workspaceId, cancellationToken);
            var setting = new WorkspaceSwitchSetting(
                manifest?.Mcp,
                local.Trusted?.Mcp,
                WorkspaceEffectiveSettings.Mcp(manifest, local.Trusted),
                local.IsTrusted ? null : local.Error);

            // Fail closed: when this computer's file cannot be trusted, no agent reaches the Workspace.
            await StoreMcpSwitchAsync(workspaceId, local.IsTrusted && setting.Effective.IsOn, cancellationToken);
            // Absent means on: a Workspace set up before the skills switch existed keeps its skills. Shared only.
            await StoreAgentSkillsSwitchAsync(workspaceId, manifest?.AgentSkills != false, cancellationToken);
            return setting;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading the mcp setting failed. WorkspaceId={WorkspaceId}", workspaceId);
            return null;
        }
    }

    public async Task<OperationResult> SetMcpLocalAsync(int workspaceId, bool? enabled, CancellationToken cancellationToken = default)
    {
        if (localSettings is null)
            return OperationResult.Fail(WorkspaceLocalSettings.NoWorkspaceRepositoryMessage);

        var write = await localSettings.UpdateAsync(workspaceId, m => m with { Mcp = enabled }, cancellationToken);
        // Refresh the stored copy either way: a failed write leaves it as the files say.
        await GetMcpSettingAsync(workspaceId, cancellationToken);
        return write;
    }

    /// <summary>This computer's file, or an empty trusted read when no local settings are wired (test doubles).</summary>
    private async Task<WorkspaceLocalSettingsRead> ReadLocalAsync(int workspaceId, CancellationToken cancellationToken) =>
        localSettings is null
            ? new WorkspaceLocalSettingsRead(WorkspaceLocalSettingsState.Missing, WorkspaceLocalManifest.Empty, null, null)
            : await localSettings.ReadAsync(workspaceId, checkGit: false, cancellationToken);

    public async Task<OperationResult> SetAgentSkillsEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        var result = await SetFileOwnedSwitchAsync(
            workspaceId, m => m with { AgentSkills = enabled }, McpNeedsWorkspaceRepositoryMessage, "agentSkills", cancellationToken);
        if (result.Success)
            await StoreAgentSkillsSwitchAsync(workspaceId, enabled, cancellationToken);
        return result;
    }

    private async Task StoreMcpSwitchAsync(int workspaceId, bool enabled, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.Workspaces
            .Where(w => w.WorkspaceId == workspaceId && w.McpEnabled != enabled)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, enabled), cancellationToken);
    }

    private async Task StoreAgentSkillsSwitchAsync(int workspaceId, bool enabled, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.Workspaces
            .Where(w => w.WorkspaceId == workspaceId && w.AgentSkillsEnabled != enabled)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.AgentSkillsEnabled, enabled), cancellationToken);
    }

    private async Task<OperationResult> SetFileOwnedSwitchAsync(
        int workspaceId,
        Func<WorkspaceManifest, WorkspaceManifest> apply,
        string noWorkspaceRepositoryMessage,
        string switchName,
        CancellationToken cancellationToken)
    {
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return OperationResult.Fail(noWorkspaceRepositoryMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            if (!read.Found || string.IsNullOrWhiteSpace(read.Content))
                return OperationResult.Fail(DefinitionNotFoundMessage);
            if (!manifestFile.TryParse(read.Content, out var manifest, out var parseError) || manifest is null)
                return OperationResult.Fail(parseError ?? "The Workspace definition could not be read.");

            var updated = apply(manifest);
            var content = manifestFile.Serialize(updated);
            if (string.Equals(content, read.Content.Replace("\r\n", "\n"), StringComparison.Ordinal))
                return OperationResult.Ok();

            return await WorkspaceRepositoryFileAccess.WriteAsync(
                workerBridge, args, manifestFile.FileName, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing the {Switch} setting failed. WorkspaceId={WorkspaceId}", switchName, workspaceId);
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool?> GetCodeGraphSwitchAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        (await GetCodeGraphSettingAsync(workspaceId, cancellationToken)).Effective.Value;

    public async Task<bool?> GetSharedCodeGraphSwitchAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        (await ReadSharedAsync(workspaceId, cancellationToken))?.CodeGraph;

    public async Task<WorkspaceSwitchSetting> GetCodeGraphSettingAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new WorkspaceSwitchSetting(null, null, default) { HasWorkspaceRepository = false };

            var shared = await ReadSharedAsync(workspaceId, cancellationToken);
            var local = await ReadLocalAsync(workspaceId, cancellationToken);
            return new WorkspaceSwitchSetting(
                shared?.CodeGraph,
                local.Trusted?.CodeGraph,
                WorkspaceEffectiveSettings.CodeGraph(shared, local.Trusted),
                local.IsTrusted ? null : local.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading the codegraph setting failed. WorkspaceId={WorkspaceId}", workspaceId);
            return new WorkspaceSwitchSetting(null, null, default, ex.Message);
        }
    }

    /// <summary>The shared definition of the target context, or null when it is absent or cannot be read. Never throws.</summary>
    private async Task<WorkspaceManifest?> ReadSharedAsync(int workspaceId, CancellationToken cancellationToken)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return null;

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            return read.Found && manifestFile.TryParse(read.Content ?? string.Empty, out var manifest, out _) ? manifest : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return null;
        }
    }

    public async Task<(WorkspaceManifestAi? Ai, string? Error)> ReadAiAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
        if (args.WorkspaceRepositoryName is null)
            return (null, null);

        var read = await WorkspaceRepositoryFileAccess.ReadAsync(
            workerBridge, args, manifestFile.FileName, cancellationToken);
        if (read.Error is not null)
            return (null, $"Could not read {manifestFile.FileName}: {read.Error}");
        WorkspaceManifest? manifest = null;
        if (read.Found && !string.IsNullOrWhiteSpace(read.Content)
            && (!manifestFile.TryParse(read.Content, out manifest, out var parseError) || manifest is null))
            return (null, $"{manifestFile.FileName} could not be read: {parseError}");

        // This computer's model choices win over the shared ones, provider by provider. A local file that cannot be
        // read is an error like a broken shared one: the run never silently uses other models than the user chose.
        var local = await ReadLocalAsync(workspaceId, cancellationToken);
        if (!local.IsTrusted)
            return (null, local.Error);

        return (WorkspaceEffectiveSettings.Ai(manifest, local.Trusted), null);
    }

    public async Task<OperationResult> RecordAiProviderInUseAsync(
        int workspaceId,
        string providerId,
        string? model,
        CancellationToken cancellationToken = default)
    {
        if (localSettings is null)
            return OperationResult.Ok();

        try
        {
            // Usage is personal: it is recorded in graymoon.local.json only, so an AI run never leaves a change in the
            // shared definition. A provider whose effective entry already names a model is left alone.
            var (ai, error) = await ReadAiAsync(workspaceId, cancellationToken);
            if (error is not null)
                return OperationResult.Fail(error);
            if (GrayMoon.Common.Ai.AiProviderConfiguration.NamesModel(ai, providerId))
                return OperationResult.Ok();

            var local = await localSettings.ReadAsync(workspaceId, checkGit: false, cancellationToken);
            if (!local.HasWorkspaceRepository)
                return OperationResult.Ok();

            return await localSettings.UpdateAsync(
                workspaceId,
                current =>
                {
                    var section = current.Ai is { Count: > 0 } providers ? new WorkspaceManifestAi(providers) : null;
                    var updated = GrayMoon.Common.Ai.AiProviderConfiguration.WithProviderInUse(section, providerId, model);
                    return ReferenceEquals(updated, section) ? current : current with { Ai = updated?.Providers };
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Recording the AI provider in use failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    public async Task<OperationResult> WriteCodeGraphConfigAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var targetContextId = contextId
                ?? _targetContextId
                ?? await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
            var args = await pathResolver.GetWorkerArgsAsync(targetContextId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, CodeGraphConfigFile.FilePath, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);

            var manifest = await BuildFromDatabaseAsync(workspaceId, cancellationToken);
            var content = CodeGraphConfigFile.Apply(read.Content, manifest.Repositories.Select(r => r.Name));
            if (content is null)
                return OperationResult.Fail($"{CodeGraphConfigFile.FilePath} is not a valid JSON object; fix it by hand.");

            return await WorkspaceRepositoryFileAccess.WriteAsync(
                workerBridge, args, CodeGraphConfigFile.FilePath, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing codegraph.json failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    public async Task<WorkspaceManifestDrift> DetectDriftAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var (contextId, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);

        // D8 point 4: Feature contexts never run drift detection.
        var info = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        if (!info.IsSpecialWorkspace)
            throw new InvalidOperationException("Workspace definition drift is only detected for the special Workspace context.");

        if (args.WorkspaceRepositoryName is null)
        {
            await PersistDriftAsync(workspaceId, hasDrift: false, cancellationToken);
            return NoDrift();
        }

        var read = await WorkspaceRepositoryFileAccess.ReadAsync(
            workerBridge, args, manifestFile.FileName, cancellationToken);
        if (read.Error is not null)
            throw new InvalidOperationException(read.Error);

        WorkspaceManifestDrift drift;
        if (!read.Found)
        {
            drift = ParseFailure($"{manifestFile.FileName} was not found in the Workspace repository");
        }
        else if (!manifestFile.TryParse(read.Content ?? string.Empty, out var fileManifest, out var parseError) || fileManifest is null)
        {
            drift = ParseFailure(parseError ?? "Workspace definition could not be read");
        }
        else
        {
            var databaseManifest = await BuildFromDatabaseAsync(workspaceId, cancellationToken);
            drift = Compare(fileManifest, databaseManifest);
        }

        await PersistDriftAsync(workspaceId, drift.HasDrift, cancellationToken);
        return drift;
    }

    private static WorkspaceManifestDrift Compare(WorkspaceManifest file, WorkspaceManifest database)
    {
        var added = new List<string>();
        var incoming = new List<GrayMoon.Application.WorkspaceManifest.WorkspaceManifestIncomingRepository>();
        var removed = new List<string>();

        var databaseByUrl = ByRepositoryUrl(database.Repositories);
        var fileByUrl = ByRepositoryUrl(file.Repositories);
        foreach (var (url, repository) in fileByUrl.OrderBy(p => p.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (databaseByUrl.ContainsKey(url))
                continue;

            added.Add(repository.Name);
            incoming.Add(new(
                repository.Name,
                repository.RepositoryUrl,
                repository.ConnectorUrl,
                WorkspaceRepositoryRevisionPins.IsReference(file, repository)));
        }

        foreach (var (url, repository) in databaseByUrl.OrderBy(p => p.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!fileByUrl.ContainsKey(url))
                removed.Add(repository.Name);
        }

        var fileConnectors = NormalizedConnectorUrls(file.Connectors);
        var databaseConnectors = NormalizedConnectorUrls(database.Connectors);
        var addedConnectors = fileConnectors.Except(databaseConnectors, StringComparer.OrdinalIgnoreCase).ToList();
        var removedConnectors = databaseConnectors.Except(fileConnectors, StringComparer.OrdinalIgnoreCase).ToList();

        var changedProfile = new List<string>();
        var fileProfile = file.Workspace.Profile;
        var databaseProfile = database.Workspace.Profile;
        if (!string.Equals(fileProfile.Type, databaseProfile.Type, StringComparison.OrdinalIgnoreCase))
            changedProfile.Add("type");
        if (!string.Equals(fileProfile.Versioning, databaseProfile.Versioning, StringComparison.OrdinalIgnoreCase))
            changedProfile.Add("versioning");
        if (!string.Equals(fileProfile.Ci, databaseProfile.Ci, StringComparison.OrdinalIgnoreCase))
            changedProfile.Add("ci");

        // Read-only state: absent means false, so a file with no reference data equals a Workspace with none. The
        // recorded branch and commit are not compared - like tag pins they move without the Workspace changing.
        var changedReference = fileByUrl
            .Where(p => databaseByUrl.TryGetValue(p.Key, out var databaseRepository)
                && WorkspaceRepositoryRevisionPins.IsReference(file, p.Value)
                    != WorkspaceRepositoryRevisionPins.IsReference(database, databaseRepository))
            .Select(p => p.Value.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var referenceDefaultChanged = (file.Workspace.Reference ?? false) != (database.Workspace.Reference ?? false);

        var hasDrift = added.Count > 0 || removed.Count > 0 || changedProfile.Count > 0
            || addedConnectors.Count > 0 || removedConnectors.Count > 0
            || changedReference.Count > 0 || referenceDefaultChanged;
        return new WorkspaceManifestDrift(hasDrift, null, added, removed, changedProfile, addedConnectors, removedConnectors)
        {
            ChangedReference = changedReference,
            ReferenceDefaultChanged = referenceDefaultChanged,
            IncomingRepositories = incoming,
        };
    }

    private static Dictionary<string, WorkspaceManifestRepository> ByRepositoryUrl(IReadOnlyList<WorkspaceManifestRepository> repositories)
    {
        var result = new Dictionary<string, WorkspaceManifestRepository>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in repositories)
            result.TryAdd(RepositoryUrlIdentity.NormalizeRepositoryUrl(repository.RepositoryUrl), repository);
        return result;
    }

    private static List<string> NormalizedConnectorUrls(IReadOnlyList<WorkspaceManifestConnector> connectors) =>
        connectors
            .Select(c => RepositoryUrlIdentity.NormalizeConnectorUrl(c.Url))
            .Where(url => url.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(url => url, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static WorkspaceManifestDrift NoDrift() => new(false, null, [], [], [], [], []);

    private static WorkspaceManifestDrift ParseFailure(string reason) => new(true, reason, [], [], [], [], []);

    private async Task PersistDriftAsync(int workspaceId, bool hasDrift, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);
        if (workspace is null)
            return;

        workspace.ManifestDriftDetectedAt = hasDrift ? DateTime.UtcNow : null;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<(WorkspaceFeatureContextId ContextId, WorkerWorkspaceArgs Args)> GetSpecialContextArgsAsync(
        int workspaceId,
        CancellationToken cancellationToken)
    {
        var contextId = _targetContextId
            ?? await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        return (contextId, args);
    }

    private static string ConnectorUrl(Connector? connector) =>
        RepositoryUrlIdentity.NormalizeConnectorUrl(
            RepositoryUrlHelper.GetWebRootFromConnectorApiBase(connector?.ApiBaseUrl));
}

/// <summary>
/// Worker file access for the Workspace repository root, shared by <see cref="WorkspaceManifestService"/> and the
/// Workspace-repository operations. Reads use <c>GetFileContents</c>, writes use <c>WriteRepositoryFile</c> (D5).
/// </summary>
internal static class WorkspaceRepositoryFileAccess
{
    public const string GitIgnoreFilePath = ".gitignore";

    private const string NotFoundPrefix = "File not found";

    /// <summary>
    /// Reads a file of the Workspace repository. <c>Found</c> is false for a missing file (no error); any other
    /// failure is reported in <c>Error</c>.
    /// </summary>
    public static async Task<(bool Found, string? Content, string? Error)> ReadAsync(
        IWorkerBridge workerBridge,
        WorkerWorkspaceArgs args,
        string filePath,
        CancellationToken cancellationToken)
    {
        var response = await workerBridge.SendCommandAsync(
            "GetFileContents",
            new
            {
                workspaceName = args.WorkspaceFolderName,
                workspaceRoot = args.WorkspaceRoot,
                workspaceRepositoryName = args.WorkspaceRepositoryName,
                repositoryName = args.WorkspaceRepositoryName,
                filePath,
            },
            cancellationToken);

        if (!response.Success)
            return (false, null, response.Error ?? $"Could not read {filePath}.");

        var data = WorkerResponseJson.DeserializeWorkerResponse<WorkerGetFileContentsResponse>(response.Data);
        if (data is null)
            return (false, null, $"The Worker returned an unreadable response for {filePath}.");

        if (!string.IsNullOrWhiteSpace(data.ErrorMessage))
        {
            return data.ErrorMessage.StartsWith(NotFoundPrefix, StringComparison.OrdinalIgnoreCase)
                ? (false, null, null)
                : (false, null, data.ErrorMessage);
        }

        return (true, data.Content ?? string.Empty, null);
    }

    public static async Task<OperationResult> WriteAsync(
        IWorkerBridge workerBridge,
        WorkerWorkspaceArgs args,
        string filePath,
        string content,
        CancellationToken cancellationToken)
    {
        var workspaceRepositoryName = args.WorkspaceRepositoryName
            ?? throw new InvalidOperationException("The Workspace has no Workspace repository.");

        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.WriteRepositoryFile,
            new
            {
                workspaceName = args.WorkspaceFolderName,
                workspaceRoot = args.WorkspaceRoot,
                workspaceRepositoryName,
                repositoryName = workspaceRepositoryName,
                filePath,
                content,
                onlyIfChanged = true,
            },
            cancellationToken);

        if (!response.Success)
            return OperationResult.Fail(response.Error ?? $"Could not write {filePath}.");

        var data = WorkerResponseJson.DeserializeWorkerResponse<WriteRepositoryFileWorkerResponse>(response.Data);
        if (data is { Success: false })
            return OperationResult.Fail(data.ErrorMessage ?? $"Could not write {filePath}.");

        return OperationResult.Ok();
    }

    /// <summary>
    /// Compare and swap: writes only while the file still has <paramref name="expectedSha256"/>, or, when that is
    /// null, only while it does not exist. A conflict writes nothing and returns the current hash (null: no file).
    /// </summary>
    public static async Task<(bool Written, bool Conflict, string? CurrentSha256, string? Error)> WriteConditionalAsync(
        IWorkerBridge workerBridge,
        WorkerWorkspaceArgs args,
        string filePath,
        string content,
        string? expectedSha256,
        CancellationToken cancellationToken)
    {
        var workspaceRepositoryName = args.WorkspaceRepositoryName
            ?? throw new InvalidOperationException("The Workspace has no Workspace repository.");

        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.WriteRepositoryFile,
            new
            {
                workspaceName = args.WorkspaceFolderName,
                workspaceRoot = args.WorkspaceRoot,
                workspaceRepositoryName,
                repositoryName = workspaceRepositoryName,
                filePath,
                content,
                onlyIfChanged = true,
                expectedSha256,
                mustNotExist = expectedSha256 is null,
            },
            cancellationToken);

        // A conflict comes back as a failed command that still carries the result, so read it before the failure.
        var data = response.Data is null
            ? null
            : WorkerResponseJson.DeserializeWorkerResponse<WriteRepositoryFileWorkerResponse>(response.Data);
        if (data is { Conflict: true })
            return (false, true, data.CurrentSha256, null);
        if (!response.Success)
            return (false, false, null, response.Error ?? $"Could not write {filePath}.");
        if (data is null)
            return (false, false, null, $"The Worker returned an unreadable response for {filePath}.");
        if (!data.Success)
            return (false, false, null, data.ErrorMessage ?? $"Could not write {filePath}.");
        return (data.Written, false, data.CurrentSha256, null);
    }

    /// <summary>
    /// Compare and delete: deletes the file only while it still has <paramref name="expectedSha256"/>. <c>Deleted</c> is
    /// false with no conflict when the file was already gone; a conflict deletes nothing and returns the current hash.
    /// No content is sent, so a Worker without delete support refuses the request instead of emptying the file.
    /// </summary>
    public static async Task<(bool Deleted, bool Conflict, string? CurrentSha256, string? Error)> DeleteConditionalAsync(
        IWorkerBridge workerBridge,
        WorkerWorkspaceArgs args,
        string filePath,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var workspaceRepositoryName = args.WorkspaceRepositoryName
            ?? throw new InvalidOperationException("The Workspace has no Workspace repository.");

        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.WriteRepositoryFile,
            new
            {
                workspaceName = args.WorkspaceFolderName,
                workspaceRoot = args.WorkspaceRoot,
                workspaceRepositoryName,
                repositoryName = workspaceRepositoryName,
                filePath,
                expectedSha256,
                delete = true,
            },
            cancellationToken);

        var data = response.Data is null
            ? null
            : WorkerResponseJson.DeserializeWorkerResponse<WriteRepositoryFileWorkerResponse>(response.Data);
        if (data is { Conflict: true })
            return (false, true, data.CurrentSha256, null);
        if (!response.Success)
            return (false, false, null, response.Error ?? $"Could not delete {filePath}.");
        if (data is null)
            return (false, false, null, $"The Worker returned an unreadable response for {filePath}.");
        if (!data.Success)
            return (false, false, null, data.ErrorMessage ?? $"Could not delete {filePath}.");
        return (data.Written, false, null, null);
    }

    internal sealed class WriteRepositoryFileWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("conflict")]
        public bool Conflict { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("currentSha256")]
        public string? CurrentSha256 { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("success")]
        public bool Success { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("written")]
        public bool Written { get; set; }
    }
}

/// <summary>Call-site helpers for the membership, profile and drift hooks (plan Unit D steps 6 and 7).</summary>
public static class WorkspaceManifestHooks
{
    /// <summary>
    /// Regenerates the managed <c>.gitignore</c> section, then the Workspace definition, then <c>codegraph.json</c> when the
    /// definition has <c>"codegraph": true</c>. Does nothing when the
    /// Workspace has no Workspace repository. Never throws; returns the first failure message for the caller to
    /// show as a toast, or null when everything was written (or there was nothing to write).
    /// </summary>
    public static async Task<string?> SyncDefinitionToDiskAsync(
        this IWorkspaceManifestService manifestService,
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // A service from ForContext writes all three files into that context's Workspace repository checkout.
            var gitIgnore = await manifestService.WriteManagedGitIgnoreAsync(workspaceId, cancellationToken);
            if (!gitIgnore.Success)
                return $"Could not update .gitignore in the Workspace repository: {gitIgnore.Error}";

            var manifest = await manifestService.WriteAuthoritativeManifestAsync(workspaceId, cancellationToken);
            if (!manifest.Success)
                return $"Could not write the Workspace definition: {manifest.Error}";

            // codegraph.json is shared wiring: only the shared switch maintains it, never this computer's override.
            if (await manifestService.GetSharedCodeGraphSwitchAsync(workspaceId, cancellationToken) == true)
            {
                var codeGraph = await manifestService.WriteCodeGraphConfigAsync(workspaceId, cancellationToken: cancellationToken);
                if (!codeGraph.Success)
                    return $"Could not update codegraph.json in the Workspace repository: {codeGraph.Error}";
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"Could not write the Workspace definition: {ex.Message}";
        }
    }

    /// <summary>
    /// Fire-and-forget drift detection with its own DI scope (AGENTS.md rule 3), so it never reuses a circuit's
    /// DbContext and never outlives a disposed scope. Failures are logged and swallowed.
    /// </summary>
    public static void DetectDriftInBackground(IServiceScopeFactory scopeFactory, ILogger logger, int workspaceId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var manifestService = scope.ServiceProvider.GetRequiredService<IWorkspaceManifestService>();
                await manifestService.DetectDriftAsync(workspaceId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Workspace definition drift detection failed. WorkspaceId={WorkspaceId}", workspaceId);
            }
        });
        ReconcileLocalSettingsInBackground(scopeFactory, logger, workspaceId);
    }

    /// <summary>
    /// Brings the database's projection of graymoon.local.json up to date (an edit by hand, a pull of the Workspace
    /// repository). It runs under the structural lock, so it never interleaves with a read only change; while another
    /// operation holds the lock it is skipped, and the next page open or drift check runs it. The outcome (a problem
    /// with the file, a pending repository) is stored on the Workspace and shown by the read only settings.
    /// </summary>
    public static void ReconcileLocalSettingsInBackground(IServiceScopeFactory scopeFactory, ILogger logger, int workspaceId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await using var lockScope = scopeFactory.CreateAsyncScope();
                var operationLock = lockScope.ServiceProvider.GetRequiredService<IWorkspaceOperationLock>();
                var started = operationLock.TryStartStructural(
                    workspaceId,
                    "local-settings-reconcile",
                    $"/workspaces/{workspaceId}/local-settings",
                    "Reading this computer's settings...",
                    async (_, ct) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var localSettings = scope.ServiceProvider.GetRequiredService<WorkspaceLocalSettings>();
                        await localSettings.ReconcileAsync(workspaceId, verifyActivation: true, ct);
                    },
                    out var operation);
                if (started)
                    await operation.WhenCompleted;
                else
                    logger.LogDebug("Local settings reconcile skipped: an operation is running. WorkspaceId={WorkspaceId}", workspaceId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Reading this computer's settings failed. WorkspaceId={WorkspaceId}", workspaceId);
            }
        });
    }
}
