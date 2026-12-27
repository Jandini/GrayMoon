using System.Diagnostics;
using GrayMoon.Common.Manifest;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Models;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services;

public sealed class CsProjFileService(
    ICsProjFileParser parser,
    IGitIgnoreService ignore,
    IWorkspaceManifestFile manifestFile,
    IRepositoryAccess access,
    ILogger<CsProjFileService> logger) : ICsProjFileService
{
    /// <summary>
    /// Default bound on concurrent project parses (<see cref="FindAsync"/>) and project updates
    /// (<see cref="UpdatePackageVersionsAsync"/>) when the caller passes no limit. File IO bound, so a small fixed value.
    /// </summary>
    private const int DefaultMaxParallel = 8;

    public async Task<IReadOnlyList<CsProjFileInfo>> FindAsync(string repoPath, CancellationToken cancellationToken = default, int? maxParallel = null)
    {
        var paths = await GetProjectPathsAsync(repoPath, cancellationToken, maxParallel);
        if (paths.Count == 0)
            return [];

        var limit = Math.Max(1, maxParallel ?? DefaultMaxParallel);
        var results = new List<CsProjFileInfo>();
        using var semaphore = new SemaphoreSlim(limit);
        var tasks = paths.Select(async path =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var parsed = await parser.ParseAsync(path, cancellationToken, repoPath);
                    if (parsed != null)
                        return new CsProjFileInfo
                        {
                            ProjectPath = Path.GetRelativePath(repoPath, path),
                            ProjectType = parsed.ProjectType,
                            TargetFramework = parsed.TargetFramework,
                            Name = parsed.Name,
                            PackageId = parsed.PackageId,
                            PackageReferences = parsed.PackageReferences
                        };
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A file that does not parse is skipped; it does not affect others.
                    logger.LogDebug(ex, "Skipping unparsable project {ProjectPath}", path);
                }
                return null;
            }
            finally
            {
                semaphore.Release();
            }
        });
        var parsedResults = await Task.WhenAll(tasks);
        foreach (var r in parsedResults)
        {
            if (r != null)
                results.Add(r);
        }
        WarnOnProjectNameCollisions(repoPath, results);
        return results;
    }

    /// <summary>
    /// One Warning per project name shared by several discovered projects: the App stores one row per name. Counts distinct
    /// package identities (non-blank PackageId) separately from ProjectType.Package, so classification is not read as identity.
    /// Reports only what was discovered; which candidate the App keeps is its decision.
    /// </summary>
    private void WarnOnProjectNameCollisions(string repoPath, IReadOnlyList<CsProjFileInfo> projects)
    {
        if (projects.Count < 2)
            return;

        foreach (var group in projects
                     .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                     .GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
        {
            var candidates = group
                .OrderBy(p => (p.ProjectPath ?? "").Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => (p.ProjectPath ?? "").Replace('\\', '/'), StringComparer.Ordinal)
                .ToList();
            var packageIdentityCount = candidates.Count(p => !string.IsNullOrWhiteSpace(p.PackageId));
            var packageTypeCount = candidates.Count(p => p.ProjectType == ProjectType.Package);
            var details = string.Join("; ", candidates.Select(p =>
                $"{(p.ProjectPath ?? "").Replace('\\', '/')} (ProjectType={p.ProjectType}, PackageId={p.PackageId ?? "null"})"));

            if (packageIdentityCount > 1)
                logger.LogWarning(
                    "Ambiguous package-producer project name collision in {RepoPath}: ProjectName={ProjectName}, Candidates={CandidateCount}, PackageIdentities={PackageIdentityCount}, PackageTypeCandidates={PackageTypeCount}. Only one row can be stored per project name, so dependency resolution may be incorrect. Candidates: {CandidateDetails}",
                    repoPath, group.Key, candidates.Count, packageIdentityCount, packageTypeCount, details);
            else
                logger.LogWarning(
                    "Project name collision in {RepoPath}: ProjectName={ProjectName}, Candidates={CandidateCount}, PackageIdentities={PackageIdentityCount}, PackageTypeCandidates={PackageTypeCount}. Only one row can be stored per project name; the App merge retains one row and prefers the package candidate. Candidates: {CandidateDetails}",
                    repoPath, group.Key, candidates.Count, packageIdentityCount, packageTypeCount, details);
        }
    }

    public Task<IReadOnlyList<string>> GetProjectPathsAsync(string repoPath, CancellationToken cancellationToken = default, int? maxParallel = null)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Task.FromResult<IReadOnlyList<string>>([]);

        // One synchronous walk on one Repository (not thread-safe). Parsing stays parallel in FindAsync.
        var sw = Stopwatch.StartNew();
        var stats = new WalkStats();
        var results = new List<string>();
        // A Workspace repository's working tree holds the Workspace's other repositories as immediate child
        // folders. Skip every one its definition lists, on top of the nested-repository and Git-ignore pruning
        // below, so their projects are never attributed to the Workspace repository.
        var siblingRepositories = new HashSet<string>(
            manifestFile.ReadRepositoryFolderNamesFromDirectory(repoPath), StringComparer.OrdinalIgnoreCase);
        try
        {
            using var session = ignore.Open(repoPath);
            Walk(session, repoPath, repoPath, relativeDir: "", siblingRepositories, results, stats, cancellationToken);
        }
        catch (GitIgnoreException ex)
        {
            throw new ProjectDiscoveryException(repoPath, ex.Message, ex);
        }

        results.Sort(StringComparer.Ordinal);
        logger.LogDebug(
            "Git ignore/project discovery: repo={RepoPath} elapsedMs={ElapsedMs} directoriesVisited={Visited} directoriesPruned={Pruned} nestedReposSkipped={Nested} siblingReposSkipped={Siblings} candidateFiles={Candidates} excludedCandidates={ExcludedCandidates} returnedFiles={Returned}",
            repoPath, sw.ElapsedMilliseconds, stats.Visited, stats.Pruned, stats.NestedRepos, stats.SiblingRepos, stats.Candidates, stats.ExcludedCandidates, results.Count);
        return Task.FromResult<IReadOnlyList<string>>(results);
    }

    private sealed class WalkStats
    {
        public int Visited, Pruned, NestedRepos, SiblingRepos, Candidates, ExcludedCandidates;
    }

    private static void Walk(
        IGitIgnoreSession session, string repoRoot, string directory, string relativeDir,
        IReadOnlySet<string> siblingRepositories, List<string> results, WalkStats stats, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        stats.Visited++;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.csproj"))
            {
                stats.Candidates++;
                var rel = relativeDir.Length == 0 ? Path.GetFileName(file) : relativeDir + "/" + Path.GetFileName(file);
                if (session.IsExcluded(rel, GitPathKind.File))
                    stats.ExcludedCandidates++;
                else
                    results.Add(file);
            }

            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(sub);
                if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase))
                    continue;
                // A sibling repository is decided from its folder name alone, before anything looks inside it: no
                // .git probe, no ignore check, no enumeration. Listed even before it is cloned.
                if (relativeDir.Length == 0 && siblingRepositories.Contains(name))
                {
                    stats.SiblingRepos++;
                    continue;
                }
                if (WorkerRepositoryPaths.HasGitMetadata(sub))
                {
                    stats.NestedRepos++; // Git never tracks the contents of a nested repository or submodule.
                    continue;
                }

                var rel = relativeDir.Length == 0 ? name : relativeDir + "/" + name;
                if (session.IsExcluded(rel, GitPathKind.Directory))
                {
                    stats.Pruned++;
                    continue;
                }

                Walk(session, repoRoot, sub, rel, siblingRepositories, results, stats, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProjectDiscoveryException(repoRoot, $"Cannot read directory '{directory}': {ex.Message}", ex);
        }
    }

    public Task<CsProjFileInfo?> ParseAsync(string csprojPath, CancellationToken cancellationToken = default) =>
        parser.ParseAsync(csprojPath, cancellationToken);

    public Task<int> UpdatePackageVersionsAsync(string repoPath, IReadOnlyList<(string ProjectPath, IReadOnlyDictionary<string, string> PackageUpdates)> projectUpdates, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || projectUpdates == null || projectUpdates.Count == 0)
            return Task.FromResult(0);

        // One lease for all project files and Directory.Packages.props: a removal of this repository waits for the
        // whole update, or refuses it.
        return RepositoryAccessGuard.RunAsync(
            access, repoPath, RepositoryAccessKind.Mutating, cancellationToken,
            ct => UpdatePackageVersionsCoreAsync(repoPath, projectUpdates, ct));
    }

    private async Task<int> UpdatePackageVersionsCoreAsync(string repoPath, IReadOnlyList<(string ProjectPath, IReadOnlyDictionary<string, string> PackageUpdates)> projectUpdates, CancellationToken cancellationToken)
    {
        // Entries that resolve to the same file are grouped and applied in order (each edit rewrites the file in
        // place); distinct files are updated in parallel, at most DefaultMaxParallel at a time.
        var groups = new Dictionary<string, List<IReadOnlyDictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relativePath, packageUpdates) in projectUpdates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(relativePath) || packageUpdates == null || packageUpdates.Count == 0)
                continue;

            var fullPath = Path.GetFullPath(Path.Combine(repoPath, relativePath.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            if (!File.Exists(fullPath))
                continue;

            if (!groups.TryGetValue(fullPath, out var list))
                groups[fullPath] = list = [];
            list.Add(packageUpdates);
        }

        // Central package management keeps the version in Directory.Packages.props, not in the project. Every requested
        // package that file lists is rewritten there; a package it does not list is untouched, so a project that still
        // carries its own Version is unaffected.
        var propsUpdates = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fullPath, list) in groups)
        {
            var props = CentralPackageVersions.FindPropsFile(fullPath, repoPath);
            if (props == null)
                continue;
            if (!propsUpdates.TryGetValue(props, out var merged))
                propsUpdates[props] = merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var packageUpdates in list)
                foreach (var (packageId, version) in packageUpdates)
                    merged[packageId] = version;
        }

        // Before the first write: a file that is a link is written where it leads to, and one that others share would change for all.
        var containment = new RepositoryPathContainment(repoPath);
        foreach (var file in groups.Keys.Concat(propsUpdates.Keys))
        {
            if (containment.GetEscapeReason(file) is { } escape)
                throw new InvalidOperationException($"{escape} No version was updated. File: {Path.GetRelativePath(repoPath, file)}");
        }

        var updatedCount = 0;
        await Parallel.ForEachAsync(
            groups,
            new ParallelOptions { MaxDegreeOfParallelism = DefaultMaxParallel, CancellationToken = cancellationToken },
            async (group, token) =>
            {
                foreach (var packageUpdates in group.Value)
                {
                    token.ThrowIfCancellationRequested();
                    var modified = await parser.UpdateAsync(group.Key, packageUpdates, token);
                    if (modified)
                        Interlocked.Increment(ref updatedCount);
                }
            });

        foreach (var (props, packageUpdates) in propsUpdates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await CentralPackageVersions.UpdateAsync(props, packageUpdates, logger, cancellationToken))
                updatedCount++;
        }

        return updatedCount;
    }

}
