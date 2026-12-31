using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.WorkspaceManifest;

// Inside the namespace, so WorkspaceManifest binds to the type and not to this namespace.
using GrayMoon.Common.Manifest;
using IWorkspaceManifestService = GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService;
using WorkspaceCodeGraphConfigResult = GrayMoon.Application.WorkspaceManifest.WorkspaceCodeGraphConfigResult;
using WorkspaceDefinitionEdit = GrayMoon.Application.WorkspaceManifest.WorkspaceDefinitionEdit;
using WorkspaceDefinitionOutcome = GrayMoon.Application.WorkspaceManifest.WorkspaceDefinitionOutcome;
using WorkspaceManifestDrift = GrayMoon.Application.WorkspaceManifest.WorkspaceManifestDrift;
using WorkspaceRepositoryReferenceRevisionChange = GrayMoon.Application.WorkspaceManifest.WorkspaceRepositoryReferenceRevisionChange;
using WorkspaceRepositoryTagPinChange = GrayMoon.Application.WorkspaceManifest.WorkspaceRepositoryTagPinChange;
using WorkspaceSharedFileFailure = GrayMoon.Application.WorkspaceManifest.WorkspaceSharedFileFailure;
using WorkspaceSharedFilesResult = GrayMoon.Application.WorkspaceManifest.WorkspaceSharedFilesResult;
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

    public const string DefinitionChangedOnDiskMessage = "graymoon.json changed on disk. Nothing was written to it.";

    public const string DefinitionNotFoundMessage = "The Workspace definition was not found.";

    /// <summary>
    /// One gate per Workspace for every read-change-write of the shared files: the definition, its recorded revisions
    /// (tag pins and the revisions of read-only repositories), switches and version files, <c>.gitignore</c> and
    /// <c>codegraph.json</c>. Repositories of one Workspace are checked out in parallel, each in its own scope, so without
    /// it two changes read the same file and the later write drops the earlier one. It is taken after the structural
    /// lock, and code that holds it never calls a method that takes it.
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
            var write = await WriteReadDefinitionAsync(args, read.Content, content, cancellationToken);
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

    /// <summary>
    /// Writes the definition only while it still is the file that was read; <paramref name="readContent"/> is null when
    /// there was none.
    /// </summary>
    private async Task<(bool Conflict, string? Error)> WriteReadDefinitionAsync(
        WorkerWorkspaceArgs args, string? readContent, string content, CancellationToken cancellationToken)
    {
        var write = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
            workerBridge, args, manifestFile.FileName, content,
            readContent is null ? null : WorkspaceLocalSettings.Hash(readContent), cancellationToken);

        // The Worker reads text without its byte order mark but hashes the bytes: a file that has one is still the file
        // that was read.
        if (readContent is not null
            && write is { Conflict: true, CurrentSha256: { } currentSha }
            && string.Equals(currentSha, WorkspaceLocalSettings.Hash("\uFEFF" + readContent), StringComparison.OrdinalIgnoreCase))
        {
            write = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
                workerBridge, args, manifestFile.FileName, content, currentSha, cancellationToken);
        }

        return (write.Conflict, write.Error);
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

    public async Task<WorkspaceSharedFilesResult> WriteSharedFilesAsync(
        int workspaceId, WorkspaceDefinitionEdit edit, CancellationToken cancellationToken = default)
    {
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var written = await WriteDefinitionAsync(workspaceId, edit, cancellationToken);
            if (written.Definition is not { } definition)
                return written.Result;

            // The definition is on disk, so an abort no longer stops this: both files follow it, also when the first fails.
            var failed = new List<WorkspaceSharedFileFailure>();
            var gitIgnore = await TryWriteGitIgnoreAsync(workspaceId, written.Args, written.Names, CancellationToken.None);
            if (!gitIgnore.Success)
                failed.Add(new(WorkspaceRepositoryFileAccess.GitIgnoreFilePath, gitIgnore.Error ?? "unknown error"));

            // codegraph.json is shared wiring: only the shared switch maintains it, never this computer's override of it.
            if (definition.CodeGraph == true)
            {
                var codeGraph = await TryWriteCodeGraphConfigAsync(workspaceId, written.Args, written.Names, definition, edit.KeepCodeGraphExclude, CancellationToken.None);
                if (!codeGraph.Success)
                    failed.Add(new(CodeGraphConfigFile.FilePath, codeGraph.Error ?? "unknown error"));
            }

            return written.Result with { FailedFiles = failed };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OperationResult> WriteAuthoritativeManifestAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (result, _, _, _) = await WriteDefinitionAsync(workspaceId, WorkspaceDefinitionEdit.None, cancellationToken);
            if (!result.HasWorkspaceRepository)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);
            return result.Definition == WorkspaceDefinitionOutcome.WrittenOrEqual
                ? OperationResult.Ok()
                : OperationResult.Fail(result.DefinitionError ?? "The Workspace definition could not be written.");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Joins the definition on disk with the database (<see cref="WorkspaceDefinitionMerge"/>) and writes it when it
    /// differs. The caller holds the gate. <c>Definition</c> is null when the dependent files must not be written.
    /// </summary>
    private async Task<(WorkspaceSharedFilesResult Result, WorkspaceManifest? Definition, IReadOnlyList<string> Names, WorkerWorkspaceArgs Args)>
        WriteDefinitionAsync(int workspaceId, WorkspaceDefinitionEdit edit, CancellationToken cancellationToken)
    {
        WorkerWorkspaceArgs args = default!;
        string? readContent;
        string content;
        WorkspaceManifest merged;
        IReadOnlyList<string> names;
        try
        {
            (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return (WorkspaceSharedFilesResult.NoWorkspaceRepository, null, [], args);

            var read = await ReadDefinitionAsync(args, cancellationToken);
            if (read.Error is not null)
                return (NotWritten(read.Error), null, [], args);

            var local = await ReadDatabaseAsync(workspaceId, cancellationToken);
            merged = WorkspaceDefinitionMerge.Merge(
                read.Definition, local.Manifest, local.SourceUrlsById, local.WorkspaceRepositoryUrl, edit);
            names = WorkspaceDefinitionMerge.RepositoryNames(merged, local.Manifest, local.WorkspaceRepositoryUrl);
            content = manifestFile.Serialize(merged);
            readContent = read.Content;
            if (readContent is not null && string.Equals(content, readContent.Replace("\r\n", "\n"), StringComparison.Ordinal))
                return (new(WorkspaceDefinitionOutcome.WrittenOrEqual), merged, names, args);

            // The last moment an abort can stop the write: after this it is sent, and what it did must be known.
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Building the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return (NotWritten(ex.Message), null, [], args);
        }

        string? error;
        try
        {
            // The file is updated in the working tree only. The user commits the Workspace repository.
            var write = await WriteReadDefinitionAsync(args, readContent, content, CancellationToken.None);
            if (write.Conflict)
                return (NotWritten(DefinitionChangedOnDiskMessage), null, [], args);
            error = write.Error;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Writing the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            error = ex.Message;
        }

        if (error is null)
            return (new(WorkspaceDefinitionOutcome.WrittenOrEqual), merged, names, args);

        // The flag is never lowered, so one that an earlier command raised hides whether this write was answered: then
        // the state is not known either.
        var outcome = OperationAmbient.Current is { ReplyLost: true }
            ? WorkspaceDefinitionOutcome.NotKnown
            : WorkspaceDefinitionOutcome.NotWritten;
        return (new(outcome, error), null, [], args);

        static WorkspaceSharedFilesResult NotWritten(string reason) => new(WorkspaceDefinitionOutcome.NotWritten, reason);
    }

    /// <summary>
    /// The definition of the checkout. All are null when it has none; an error when the file exists and cannot be
    /// read, which an empty file is too. <c>Problem</c> is only the reason in that error, for a caller with its own sentence. A definition this GrayMoon cannot read is never replaced: it may hold what a
    /// person or a newer GrayMoon wrote, and the file-owned sections have no copy anywhere else.
    /// </summary>
    private async Task<(WorkspaceManifest? Definition, string? Content, string? Error, string? Problem)> ReadDefinitionAsync(
        WorkerWorkspaceArgs args, CancellationToken cancellationToken)
    {
        var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, manifestFile.FileName, cancellationToken);
        if (read.Error is not null)
            return (null, null, $"Could not read the Workspace definition: {read.Error}", read.Error);
        if (!read.Found)
            return (null, null, null, null);

        var content = read.Content ?? string.Empty;
        if (manifestFile.TryParse(content, out var definition, out var parseError) && definition is not null)
            return (definition, content, null, null);

        var problem = parseError ?? "unknown error";
        return (null, null, $"{manifestFile.FileName} could not be read ({problem}). Nothing was written; fix the file by hand.", problem);
    }

    /// <summary>What the merge needs from the database: the values, the URL of each Source, and the Workspace repository's URL.</summary>
    private async Task<(WorkspaceManifest Manifest, IReadOnlyDictionary<int, string> SourceUrlsById, string? WorkspaceRepositoryUrl)> ReadDatabaseAsync(
        int workspaceId, CancellationToken cancellationToken)
    {
        var manifest = await BuildFromDatabaseAsync(workspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && l.Repository != null)
            .Select(l => new { l.RepositoryId, l.Role, l.Repository!.CloneUrl })
            .ToListAsync(cancellationToken);
        return (
            manifest,
            links.Where(l => l.Role == WorkspaceRepositoryRole.Source).ToDictionary(l => l.RepositoryId, l => l.CloneUrl),
            links.FirstOrDefault(l => l.Role == WorkspaceRepositoryRole.Workspace)?.CloneUrl);
    }

    /// <summary>The definition of the checkout and the folder names for a dependent file that is written on its own.</summary>
    private async Task<(IReadOnlyList<string> Names, WorkspaceManifest? Definition, string? Error, string? Problem)> ReadRepositoryNamesAsync(
        int workspaceId, WorkerWorkspaceArgs args, CancellationToken cancellationToken)
    {
        var read = await ReadDefinitionAsync(args, cancellationToken);
        if (read.Error is not null)
            return ([], null, read.Error, read.Problem);
        var local = await ReadDatabaseAsync(workspaceId, cancellationToken);
        return (WorkspaceDefinitionMerge.RepositoryNames(read.Definition, local.Manifest, local.WorkspaceRepositoryUrl), read.Definition, null, null);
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
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new OperationResult(true, NoWorkspaceRepositoryMessage);

            var (names, _, error, _) = await ReadRepositoryNamesAsync(workspaceId, args, cancellationToken);
            return error is null
                ? await TryWriteGitIgnoreAsync(workspaceId, args, names, cancellationToken)
                : OperationResult.Fail(error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing the managed .gitignore section failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The managed <c>.gitignore</c> section with <paramref name="names"/>. The caller holds the gate.</summary>
    private Task<OperationResult> TryWriteGitIgnoreAsync(
        int workspaceId, WorkerWorkspaceArgs args, IReadOnlyList<string> names, CancellationToken cancellationToken) =>
        // CodeGraph's data folder and graymoon.local.json are never committed, whatever anyone's switches say:
        // otherwise `codegraph uninit` (which deletes the folder) leaves tracked files deleted and git refuses to
        // remove the Feature worktree, and personal settings would be shared.
        TryWriteDependentFileAsync(
            workspaceId, args, WorkspaceRepositoryFileAccess.GitIgnoreFilePath, names,
            existing => new(ManagedGitIgnoreSection.Apply(existing, names)), cancellationToken);

    /// <summary>
    /// <c>codegraph.json</c> with <paramref name="names"/>, and with build output excluded as this computer's setting, else
    /// <paramref name="definition"/> (the one of the same checkout), says. <paramref name="keepExclude"/> leaves
    /// <c>exclude</c> alone. The caller holds the gate.
    /// </summary>
    private async Task<OperationResult> TryWriteCodeGraphConfigAsync(
        int workspaceId, WorkerWorkspaceArgs args, IReadOnlyList<string> names, WorkspaceManifest? definition, bool keepExclude,
        CancellationToken cancellationToken)
    {
        var excludeBuildOutput = keepExclude ? null : await ReadBuildOutputForConfigAsync(workspaceId, definition, cancellationToken);
        return await TryWriteDependentFileAsync(
            workspaceId, args, CodeGraphConfigFile.FilePath, names,
            existing => CodeGraphConfigFile.Apply(existing, names, excludeBuildOutput),
            cancellationToken);
    }

    private async Task<bool?> ReadBuildOutputForConfigAsync(int workspaceId, WorkspaceManifest? definition, CancellationToken cancellationToken)
    {
        var local = await ReadLocalAsync(workspaceId, cancellationToken);
        if (!local.IsTrusted)
        {
            // The file may hold another choice than the team's, so exclude stays as it is.
            logger.LogWarning(
                "exclude in codegraph.json was left as it is: {Problem} WorkspaceId={WorkspaceId}", local.Error, workspaceId);
            return null;
        }

        return WorkspaceEffectiveSettings.CodeGraphExcludeBuildOutput(definition, local.Trusted).Value;
    }


    /// <summary>
    /// Reads a file that lists the repository folders and writes what <paramref name="apply"/> makes of it (a problem: the
    /// file cannot be changed). Names come from a file that others edit: one that is not a folder name could add lines or patterns
    /// of its own, so then the file is not written and the reason names the entry.
    /// </summary>
    private async Task<OperationResult> TryWriteDependentFileAsync(
        int workspaceId,
        WorkerWorkspaceArgs args,
        string filePath,
        IReadOnlyList<string> names,
        Func<string?, CodeGraphConfigEdit> apply,
        CancellationToken cancellationToken)
    {
        try
        {
            if (WorkspaceDefinitionMerge.NameThatIsNoFolder(names) is { } invalid)
            {
                var shown = string.Concat(invalid.Select(c => char.IsControl(c) ? ' ' : c));
                return OperationResult.Fail(
                    $"the name '{shown}' in {manifestFile.FileName} is not a folder name. Correct it in that file and try again.");
            }

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, filePath, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            var (content, problem) = apply(read.Content);
            if (content is null)
                return OperationResult.Fail(problem ?? $"{filePath} could not be changed.");
            return await WorkspaceRepositoryFileAccess.WriteAsync(workerBridge, args, filePath, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing {FilePath} failed. WorkspaceId={WorkspaceId}", filePath, workspaceId);
            return OperationResult.Fail(ex.Message);
        }
    }

    public async Task<bool> IsCodeGraphEnabledAsync(int workspaceId, CancellationToken cancellationToken = default)
        => await GetCodeGraphSwitchAsync(workspaceId, cancellationToken) == true;

    public async Task<OperationResult> SetCodeGraphLocalAsync(int workspaceId, bool? enabled, CancellationToken cancellationToken = default) =>
        localSettings is null
            ? OperationResult.Fail(WorkspaceLocalSettings.NoWorkspaceRepositoryMessage)
            : await localSettings.UpdateAsync(workspaceId, m => m with { CodeGraph = enabled }, cancellationToken);

    public Task<OperationResult> SetCodeGraphEnabledAsync(
        int workspaceId, bool enabled, bool? excludeBuildOutput = null, CancellationToken cancellationToken = default) =>
        SetFileOwnedSwitchAsync(
            workspaceId,
            m => m with { CodeGraph = enabled, CodeGraphExcludeBuildOutput = excludeBuildOutput ?? m.CodeGraphExcludeBuildOutput },
            CodeGraphNeedsWorkspaceRepositoryMessage,
            "codegraph",
            cancellationToken);

    public async Task<OperationResult> SetCodeGraphBuildOutputLocalAsync(int workspaceId, bool? excluded, CancellationToken cancellationToken = default) =>
        localSettings is null
            ? OperationResult.Fail(WorkspaceLocalSettings.NoWorkspaceRepositoryMessage)
            : await localSettings.UpdateAsync(workspaceId, m => m with { CodeGraphExcludeBuildOutput = excluded }, cancellationToken);

    public async Task<OperationResult> WriteCodeGraphBuildOutputAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var setting = await GetCodeGraphBuildOutputSettingAsync(workspaceId, cancellationToken);
            if (!setting.HasWorkspaceRepository)
                return OperationResult.Ok();
            if ((setting.LocalProblem ?? setting.SharedProblem) is { } unreadable)
                return OperationResult.Fail(unreadable);

            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, CodeGraphConfigFile.FilePath, cancellationToken);
            if (read.Error is not null)
                return OperationResult.Fail(read.Error);
            if (!read.Found)
                return OperationResult.Ok();

            var existing = read.Content ?? string.Empty;
            var (content, problem) = CodeGraphConfigFile.ApplyBuildOutput(existing, setting.Effective.Value);
            if (content is null)
                return OperationResult.Fail(problem ?? $"{CodeGraphConfigFile.FilePath} could not be changed.");
            return string.Equals(content, existing, StringComparison.Ordinal)
                ? OperationResult.Ok()
                : await WorkspaceRepositoryFileAccess.WriteAsync(workerBridge, args, CodeGraphConfigFile.FilePath, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Changing exclude in codegraph.json failed. WorkspaceId={WorkspaceId}", workspaceId);
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            gate.Release();
        }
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

    private async Task StoreMcpSwitchAsync(int workspaceId, bool enabled, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.Workspaces
            .Where(w => w.WorkspaceId == workspaceId && w.McpEnabled != enabled)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, enabled), cancellationToken);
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
        (await ReadSharedAsync(workspaceId, cancellationToken)).Manifest?.CodeGraph;

    public Task<WorkspaceSwitchSetting> GetCodeGraphSettingAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        ReadCodeGraphSettingAsync(workspaceId, m => m?.CodeGraph, m => m?.CodeGraph, WorkspaceEffectiveSettings.CodeGraph, cancellationToken);

    public Task<WorkspaceSwitchSetting> GetCodeGraphBuildOutputSettingAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        ReadCodeGraphSettingAsync(
            workspaceId,
            m => m?.CodeGraphExcludeBuildOutput,
            m => m?.CodeGraphExcludeBuildOutput,
            WorkspaceEffectiveSettings.CodeGraphExcludeBuildOutput,
            cancellationToken);

    private async Task<WorkspaceSwitchSetting> ReadCodeGraphSettingAsync(
        int workspaceId,
        Func<WorkspaceManifest?, bool?> sharedValue,
        Func<WorkspaceLocalManifest?, bool?> localValue,
        Func<WorkspaceManifest?, WorkspaceLocalManifest?, WorkspaceEffectiveSwitch> effective,
        CancellationToken cancellationToken)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new WorkspaceSwitchSetting(null, null, default) { HasWorkspaceRepository = false };

            var (shared, sharedProblem) = await ReadSharedAsync(workspaceId, cancellationToken);
            var local = await ReadLocalAsync(workspaceId, cancellationToken);
            return new WorkspaceSwitchSetting(
                sharedValue(shared),
                localValue(local.Trusted),
                effective(shared, local.Trusted),
                local.IsTrusted ? null : local.Error)
            {
                SharedProblem = sharedProblem,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading a CodeGraph setting failed. WorkspaceId={WorkspaceId}", workspaceId);
            return new WorkspaceSwitchSetting(null, null, default, ex.Message) { SharedProblem = ex.Message };
        }
    }

    /// <summary>
    /// The shared definition of the target context, or null when it is absent. A definition that is there and cannot be read is null
    /// with the reason: the caller must not take it for one that leaves everything out. Never throws.
    /// </summary>
    private async Task<(WorkspaceManifest? Manifest, string? Problem)> ReadSharedAsync(int workspaceId, CancellationToken cancellationToken)
    {
        try
        {
            var (_, args) = await GetSpecialContextArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return (null, null);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(
                workerBridge, args, manifestFile.FileName, cancellationToken);
            if (read.Error is not null)
                return (null, $"{manifestFile.FileName} could not be read: {read.Error}");
            if (!read.Found)
                return (null, null);
            return manifestFile.TryParse(read.Content ?? string.Empty, out var manifest, out var parseError)
                ? (manifest, null)
                : (null, $"{manifestFile.FileName} could not be read: {parseError}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return (null, ex.Message);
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

    public async Task<WorkspaceCodeGraphConfigResult> WriteCodeGraphConfigAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        CancellationToken cancellationToken = default)
    {
        var gate = TagPinGates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var targetContextId = contextId
                ?? _targetContextId
                ?? await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
            var args = await pathResolver.GetWorkerArgsAsync(targetContextId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new WorkspaceCodeGraphConfigResult();

            var (names, definition, error, problem) = await ReadRepositoryNamesAsync(workspaceId, args, cancellationToken);
            if (error is not null)
                return new WorkspaceCodeGraphConfigResult(error, problem);

            var written = await TryWriteCodeGraphConfigAsync(workspaceId, args, names, definition, keepExclude: false, cancellationToken);
            return new WorkspaceCodeGraphConfigResult(written.Success ? null : written.Error ?? "unknown error");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing codegraph.json failed. WorkspaceId={WorkspaceId}", workspaceId);
            return new WorkspaceCodeGraphConfigResult(ex.Message);
        }
        finally
        {
            gate.Release();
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
            var local = await ReadDatabaseAsync(workspaceId, cancellationToken);
            drift = Compare(fileManifest, local.Manifest, local.WorkspaceRepositoryUrl);
        }

        return drift with { DetectedAt = await PersistDriftAsync(workspaceId, drift.HasDrift, cancellationToken) };
    }

    private static WorkspaceManifestDrift Compare(WorkspaceManifest file, WorkspaceManifest database, string? workspaceRepositoryUrl)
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

        // Write-back keeps a pending repository with its connector. It removes an entry of the Workspace repository itself, and
        // gives a listed Source the connector of the database, so a connector that one of those refers to is not pending.
        var workspaceUrl = RepositoryUrlIdentity.NormalizeRepositoryUrl(workspaceRepositoryUrl);
        var listsWorkspaceRepository = workspaceUrl.Length > 0 && fileByUrl.ContainsKey(workspaceUrl);
        var referrers = fileByUrl.ToLookup(
            p => RepositoryUrlIdentity.NormalizeConnectorUrl(p.Value.ConnectorUrl), p => p.Key, StringComparer.OrdinalIgnoreCase);
        var pendingConnectors = addedConnectors
            .Where(connector => referrers.Contains(connector) && referrers[connector].All(url =>
                !databaseByUrl.ContainsKey(url) && !string.Equals(url, workspaceUrl, StringComparison.OrdinalIgnoreCase)))
            .ToList();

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
            ListsWorkspaceRepository = listsWorkspaceRepository,
            PendingConnectors = pendingConnectors,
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

    /// <summary>Stores when the definition was found to differ, and returns what is stored.</summary>
    private async Task<DateTime?> PersistDriftAsync(int workspaceId, bool hasDrift, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);
        if (workspace is null)
            return null;

        workspace.ManifestDriftDetectedAt = hasDrift ? DateTime.UtcNow : null;
        await db.SaveChangesAsync(cancellationToken);
        return workspace.ManifestDriftDetectedAt;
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
    /// Writes the shared files (<see cref="IWorkspaceManifestService.WriteSharedFilesAsync"/>) without adding or removing a
    /// repository; a service from <c>ForContext</c> writes that checkout. Returns what failed for the caller to show as a
    /// toast, or null when every file has its content or the Workspace has no Workspace repository.
    /// <paramref name="keepCodeGraphExclude"/>: see <see cref="WorkspaceDefinitionEdit.KeepCodeGraphExclude"/>.
    /// </summary>
    public static async Task<string?> SyncDefinitionToDiskAsync(
        this IWorkspaceManifestService manifestService,
        int workspaceId,
        CancellationToken cancellationToken = default,
        bool keepCodeGraphExclude = false) =>
        (await manifestService.WriteSharedFilesAsync(
            workspaceId,
            keepCodeGraphExclude ? WorkspaceDefinitionEdit.None with { KeepCodeGraphExclude = true } : WorkspaceDefinitionEdit.None,
            cancellationToken)).Describe();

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
