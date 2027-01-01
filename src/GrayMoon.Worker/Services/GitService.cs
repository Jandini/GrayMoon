using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Models;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static GrayMoon.Worker.Services.GitCliOutput;

namespace GrayMoon.Worker.Services;

public sealed partial class GitService(IOptions<WorkerOptions> options, ILogger<GitService> logger, GitProcessRunner runner, IGitRepositoryReader reader, IGitIgnoreService ignore, IRepositoryAccess? access = null) : IGitService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _safeRepoCache = new(StringComparer.OrdinalIgnoreCase);
    private static string? _emptyHooksPath;

    // On Windows a clone must allow paths over 260 characters for its own checkout and keep allowing them afterwards.
    // "git clone -c core.longpaths=true" writes the setting into the new repository's own config before anything is
    // checked out, so a fresh clone never depends on IRepositoryConfigurationInitializer having run: libgit2 (used by
    // GitVersion) refuses long paths without it. "git -c ... clone" would apply it to the clone process only.
    // Nothing is written to global or system config.
    internal static string[] CloneLongPathsOption => OperatingSystem.IsWindows() ? ["-c", "core.longpaths=true"] : [];


    public async Task<GitCloneResult> CloneAsync(string workingDir, string cloneUrl, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDir))
            throw new ArgumentException("Working directory is required.", nameof(workingDir));
        if (string.IsNullOrWhiteSpace(cloneUrl))
            throw new ArgumentException("Clone URL is required.", nameof(cloneUrl));

        if (!Directory.Exists(workingDir))
            Directory.CreateDirectory(workingDir);

        // --progress forces git to report progress on stderr even though it is not a terminal; that stream is the
        // liveness signal the runner's idle timeout watches (see GitProcessOptions.CloneIdleTimeoutSeconds).
        string[] args = ["clone", .. CloneLongPathsOption, "--progress", "--", cloneUrl];

        var cloneFolderName = CloneFolderName(cloneUrl);
        var cloneTarget = cloneFolderName == null ? null : Path.Combine(workingDir, cloneFolderName);
        if (cloneTarget != null && Directory.Exists(cloneTarget) && Directory.EnumerateFileSystemEntries(cloneTarget).Any())
        {
            logger.LogError("Git clone of {Url} refused: destination {Dir} already exists and is not empty.", cloneUrl, cloneTarget);
            return GitCloneResult.FromFailure(new GitRemoteFailure(128, GitRemoteFailureKind.Unknown,
                $"Cannot clone: the folder '{cloneFolderName}' already exists in '{workingDir}' and is not empty.", null, null, null));
        }

        // A killed or failed attempt leaves a half-written folder behind. Remove it before each attempt (and after the
        // last), otherwise the retry fails with git's misleading "destination path already exists" and hides the real error.
        void DiscardPartialClone()
        {
            if (cloneTarget != null)
                DeletePartialClone(cloneTarget, deleteRoot: true);
        }

        var sw = Stopwatch.StartNew();
        var run = await runner.RunRemoteAsync(GitRemoteOperation.Clone, args, workingDir, bearerToken, ct, DiscardPartialClone);
        sw.Stop();
        if (run.ExitCode != 0)
        {
            DiscardPartialClone();
            var failure = GitHubSsoAuthorization.Describe(run.ExitCode, run.Stdout, run.Stderr, run.AuthorizationUrl);
            LogIfAuthFailure("clone", workingDir, run.Stdout, run.Stderr);
            logger.LogError("Git clone failed after retries in {ElapsedMs}ms. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, run.ExitCode, run.Stdout, run.Stderr);
            return GitCloneResult.FromFailure(failure);
        }
        logger.LogInformation("Git clone completed in {ElapsedMs}ms: {Url} -> {Dir}", sw.ElapsedMilliseconds, cloneUrl, workingDir);
        return GitCloneResult.Succeeded(run.ExitCode);
    }

    /// <summary>Folder name <c>git clone &lt;url&gt;</c> creates by default (last path segment without <c>.git</c>); null when unknown.</summary>
    internal static string? CloneFolderName(string cloneUrl)
    {
        var s = cloneUrl.Trim().TrimEnd('/', '\\');
        if (s.EndsWith("/.git", StringComparison.OrdinalIgnoreCase))
            s = s[..^5];
        var i = s.LastIndexOfAny(['/', '\\', ':']);
        var name = i >= 0 ? s[(i + 1)..] : s;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? null : name;
    }

    private void DeletePartialClone(string path, bool deleteRoot)
    {
        try
        {
            if (!Directory.Exists(path))
                return;

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { /* best-effort */ }
            }

            if (deleteRoot)
            {
                Directory.Delete(path, recursive: true);
                return;
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if (Directory.Exists(entry))
                    Directory.Delete(entry, recursive: true);
                else
                    File.Delete(entry);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove partial clone at {Path}.", path);
        }
    }

    public async Task AddSafeDirectoryAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return;

        var fullPath = Path.GetFullPath(repoPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (_safeRepoCache.ContainsKey(fullPath))
        {
            logger.LogDebug("Repository safety already verified in this process, skipping safe.directory check: {Path}", fullPath.Replace('\\', '/'));
            return;
        }

        var pathForGit = fullPath.Replace('\\', '/');

        var (isSafe, isDubiousOwnership) = await CheckRepoSafeAsync(repoPath, pathForGit, ct);
        logger.LogDebug("Git repo safety check: {Path} -> {Result}", pathForGit, isSafe ? "safe" : "not safe");

        if (isSafe)
        {
            _safeRepoCache.TryAdd(fullPath, 0);
            logger.LogDebug("Repository already safe, skipping safe.directory update: {Path}", pathForGit);
            return;
        }

        // Trust is only extended for the one failure it fixes. Any other failure (not a repository, corrupt, git
        // missing, ...) is left for the operation that follows to report, and is not cached so it is probed again.
        if (!isDubiousOwnership)
        {
            logger.LogWarning("Git could not use {Path}, but not because of dubious ownership; safe.directory was not changed.", pathForGit);
            return;
        }

        string[] addArgs = ["config", "--global", "--add", "safe.directory", pathForGit];
        var (exitCode, stdout, stderr) = await runner.SafeDirectoryPipeline.ExecuteAsync(
            async (cancellationToken) => await runner.RunAsync("git", addArgs, repoPath, null, cancellationToken),
            ct);

        if (exitCode == 0)
        {
            _safeRepoCache.TryAdd(fullPath, 0);
            logger.LogDebug("Added safe.directory (global) for repository: {Path}", pathForGit);
        }
        else
            logger.LogError("Git config safe.directory (global) failed. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", exitCode, stdout, stderr);
    }

    private async Task<(bool IsSafe, bool IsDubiousOwnership)> CheckRepoSafeAsync(string repoPath, string pathForGit, CancellationToken ct)
    {
        var (exitCode, _, stderr) = await runner.RunAsync("git", "rev-parse --is-inside-work-tree", repoPath, ct);
        if (exitCode == 0)
            return (true, false);
        var err = stderr ?? "";
        var isDubious = exitCode == 128 && (err.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase) || err.Contains("safe.directory", StringComparison.OrdinalIgnoreCase));
        return (false, isDubious);
    }

    public async Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, CancellationToken ct)
        => await GetVersionAsync(repoPath, nonNormalize: false, commitSha: null, ct);

    public async Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, bool nonNormalize, CancellationToken ct)
        => await GetVersionAsync(repoPath, nonNormalize, commitSha: null, ct);

    public Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, bool nonNormalize, string? commitSha, CancellationToken ct)
        => GetVersionAsync(repoPath, nonNormalize, commitSha, branchName: null, ct);

    public async Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, bool nonNormalize, string? commitSha, string? branchName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (null, null);

        // Both go into GitVersion's argument string, so only a plain SHA and a plain branch name are accepted.
        if (!string.IsNullOrWhiteSpace(commitSha) && !GitVersionArguments.IsCommitSha(commitSha))
            return (null, $"Not a commit SHA: {commitSha}");
        if (!string.IsNullOrWhiteSpace(branchName) && !GitVersionArguments.IsBranchName(branchName))
            return (null, $"Not a branch name: {branchName}");

        var (fileName, arguments) = GetGitVersionInvocation(repoPath, nonNormalize, commitSha, branchName);
        var toolName = fileName == "dotnet" ? "dotnet gitversion" : "dotnet-gitversion";

        // GitVersion searches upwards for a repository and knows no boundary: in a folder without a usable .git it answers
        // for the repository above and writes its cache there. So it starts only when git, which is held, has the commit.
        var expected = await ReadVersionedCommitAsync(repoPath, commitSha, branchName, ct);
        if (expected.Kind != CommitReadKind.Commit)
            return (null, DescribeNoVersion(expected, repoPath, branchName));

        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await runner.RunAsync(fileName, arguments, repoPath, ct);
        sw.Stop();
        if (exitCode != 0)
        {
            var manifestExists = File.Exists(Path.Combine(repoPath, "dotnet-tools.json"))
                || File.Exists(Path.Combine(repoPath, ".config", "dotnet-tools.json"));

            if (manifestExists && ShouldAttemptDotNetToolRestore(fileName, stderr, stdout))
            {
                logger.LogWarning("{ToolName} failed and tool manifest found. Running 'dotnet tool restore' in {RepoPath}", toolName, repoPath);
                var (restoreExitCode, _, restoreStderr) = await runner.RunAsync("dotnet", "tool restore", repoPath, ct);
                if (restoreExitCode != 0)
                {
                    logger.LogError("dotnet tool restore failed. ExitCode={ExitCode}, Stderr={Stderr}", restoreExitCode, restoreStderr);
                    runner.ReportOverlayStderr($"dotnet tool restore failed (exit {restoreExitCode}). {restoreStderr?.Trim()}");
                    return (null, $"dotnet tool restore failed: {restoreStderr?.Trim()}");
                }
                logger.LogInformation("dotnet tool restore succeeded in {RepoPath}. Retrying {ToolName}", repoPath, toolName);
                expected = await ReadVersionedCommitAsync(repoPath, commitSha, branchName, ct);
                if (expected.Kind != CommitReadKind.Commit)
                    return (null, DescribeNoVersion(expected, repoPath, branchName));
                var (retryExitCode, retryStdout, retryStderr) = await runner.RunAsync(fileName, arguments, repoPath, ct);
                if (retryExitCode != 0)
                {
                    var retryError = GitVersionFailureText.Summarize(retryStderr, retryStdout)
                        ?? BuildProcessError(retryStderr, retryStdout, $"{toolName} exited with code {retryExitCode}");
                    logger.LogError("{ToolName} failed after tool restore. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", toolName, retryExitCode, retryStdout, retryStderr);
                    return (null, retryError);
                }
                stdout = retryStdout;
            }
            else
            {
                var error = GitVersionFailureText.Summarize(stderr, stdout)
                    ?? BuildProcessError(stderr, stdout, $"{toolName} exited with code {exitCode}");
                if (manifestExists)
                    logger.LogWarning("{ToolName} failed in {ElapsedMs}ms in {RepoPath}. Tool manifest exists, but failure does not look like a missing local tool; skipping 'dotnet tool restore'. ExitCode={ExitCode}", toolName, sw.ElapsedMilliseconds, repoPath, exitCode);
                // A warning, not an error: the repository keeps syncing with an unresolved version.
                logger.LogWarning("{ToolName} failed in {ElapsedMs}ms. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", toolName, sw.ElapsedMilliseconds, exitCode, stdout, stderr);
                return (null, error);
            }
        }
        logger.LogDebug("{ToolName} completed in {ElapsedMs}ms for {RepoPath}", toolName, sw.ElapsedMilliseconds, repoPath);

        GitVersionResult? result;
        try
        {
            result = JsonSerializer.Deserialize(stdout ?? "", WorkerJsonContext.Default.GitVersionResult);
        }
        catch (JsonException ex)
        {
            runner.ReportOverlayStderr($"Failed to parse {toolName} JSON: {ex.Message}");
            return (null, $"Failed to parse {toolName} output: {ex.Message}");
        }

        if (GitVersionBranchPoint.DescribeOtherCommit(result, branchName, expected.Sha!) is not { } mismatch)
            return (result, null);

        // HEAD or the branch can have moved while GitVersion ran; a commit that was asked for by its id cannot.
        if (string.IsNullOrWhiteSpace(commitSha)
            && (await ReadVersionedCommitAsync(repoPath, commitSha, branchName, ct)).Sha is { } moved
            && GitVersionBranchPoint.DescribeOtherCommit(result, branchName, moved) is null)
        {
            return (result, null);
        }

        logger.LogWarning("The version of {RepoPath} is not used: {Reason}", repoPath, mismatch);
        return (null, mismatch);
    }

    /// <summary>The commit a GitVersion run has to answer for: <c>/c</c>, else the tip of <c>/b</c>, else HEAD.</summary>
    private Task<CommitRead> ReadVersionedCommitAsync(string repoPath, string? commitSha, string? branchName, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(commitSha) ? reader.ReadCommitAsync(repoPath, commitSha.Trim(), ct)
        : !string.IsNullOrWhiteSpace(branchName) ? reader.ReadLocalBranchCommitAsync(repoPath, branchName.Trim(), ct)
        : reader.ReadHeadCommitAsync(repoPath, ct);

    private string DescribeNoVersion(CommitRead commit, string repoPath, string? branchName)
    {
        // A repository without commits has no version. That is its normal state, not a failure.
        if (commit.Kind == CommitReadKind.None)
        {
            logger.LogInformation("There is no commit to version in {RepoPath}; the version stays unresolved.", repoPath);
            return string.IsNullOrWhiteSpace(branchName)
                ? GitVersionFailureText.NoCommits
                : $"There is no local branch '{branchName.Trim()}', so it has no version.";
        }

        var error = commit.Error ?? "The commit could not be read, so there is no version.";
        // A warning, not an error: the repository keeps syncing with an unresolved version.
        logger.LogWarning("GitVersion was not started in {RepoPath}: {Error}", repoPath, error);
        return error;
    }

    private static (string FileName, string Arguments) GetGitVersionInvocation(string repoPath, bool nonNormalize, string? commitSha, string? branchName)
    {
        const string manifestFileName = "dotnet-tools.json";
        var inRoot = Path.Combine(repoPath, manifestFileName);
        var inConfig = Path.Combine(repoPath, ".config", manifestFileName);
        var commonArgs = "/output json /nofetch /verbosity quiet";
        if (nonNormalize)
            commonArgs += " /nonormalize";
        if (!string.IsNullOrWhiteSpace(branchName))
            commonArgs += " /b " + branchName.Trim();
        if (!string.IsNullOrWhiteSpace(commitSha))
            commonArgs += " /c " + commitSha.Trim();
        // GitVersion's disk cache ignores /b and /c: without /nocache a run for another branch answers with the cached
        // result of the checked-out branch (measured with GitVersion 5.12).
        if (!string.IsNullOrWhiteSpace(branchName))
            commonArgs += " /nocache";
        if (File.Exists(inRoot) || File.Exists(inConfig))
            return ("dotnet", "gitversion " + commonArgs);
        return ("dotnet-gitversion", commonArgs);
    }







    public async Task<(bool Success, string? ErrorMessage)> FetchAsync(string repoPath, bool includeTags, string? bearerToken, CancellationToken ct, bool skipHooks = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (true, null);

        var args = GetHooksConfigPrefix(skipHooks) + (includeTags ? "fetch origin --prune --tags" : "fetch origin --prune");
        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await RunFetchRetryingRefLockRaceAsync(
            async () => await runner.RunRemoteAsync(GitRemoteOperation.Fetch, args, repoPath, bearerToken, ct), repoPath);
        sw.Stop();
        if (exitCode != 0)
        {
            var combined = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? $"Git fetch failed (exit code {exitCode})";
            logger.LogError("Git fetch failed in {ElapsedMs}ms for {RepoPath}. Args={Args}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, args, exitCode, stdout, stderr);
            return (false, combined);
        }
        logger.LogDebug("Git fetch completed in {ElapsedMs}ms for {RepoPath}. Args={Args}", sw.ElapsedMilliseconds, repoPath, args);
        return (true, null);
    }

    public async Task<(bool Success, string? ErrorMessage)> FetchMinimalAsync(string repoPath, string branchName, string? defaultBranchOriginRef, string? bearerToken, CancellationToken ct, bool skipUpstreamCheck = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (true, null);

        if ((!string.IsNullOrWhiteSpace(branchName) && !GitRefArgument.IsSafe(branchName))
            || (!string.IsNullOrWhiteSpace(defaultBranchOriginRef) && !GitRefArgument.IsSafe(defaultBranchOriginRef)))
            return (false, GitRefArgument.NotValidMessage(GitRefArgument.IsSafe(branchName) ? defaultBranchOriginRef : branchName));

        logger.LogDebug("Git minimal fetch starting for {RepoPath}. InputBranch={Branch}, DefaultBranchOriginRef={DefaultRef}, HasBearer={HasBearer}",
            repoPath, branchName, defaultBranchOriginRef, !string.IsNullOrWhiteSpace(bearerToken));

        var refsToFetch = new List<string>();

        var upstreamRef = skipUpstreamCheck ? null : await reader.GetUpstreamRefAsync(repoPath, branchName, ct);
        logger.LogDebug("Git minimal fetch upstream ref for {RepoPath}: {UpstreamRef}", repoPath, upstreamRef ?? "<none>");

        if (!string.IsNullOrWhiteSpace(upstreamRef))
        {
            var upstream = upstreamRef!;
            if (upstream.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
                upstream = upstream.Substring("origin/".Length);
            if (!string.IsNullOrWhiteSpace(upstream))
                refsToFetch.Add(upstream);
        }

        var defaultRef = defaultBranchOriginRef ?? await reader.GetDefaultBranchOriginRefAsync(repoPath, ct);
        logger.LogDebug("Git minimal fetch default branch ref for {RepoPath}: {DefaultRef}", repoPath, defaultRef ?? "<none>");

        if (!string.IsNullOrWhiteSpace(defaultRef))
        {
            var def = defaultRef!;
            if (def.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
                def = def.Substring("origin/".Length);
            if (!string.IsNullOrWhiteSpace(def) && !refsToFetch.Contains(def, StringComparer.OrdinalIgnoreCase))
                refsToFetch.Add(def);
        }

        if (refsToFetch.Count == 0)
        {
            logger.LogDebug("Git minimal fetch skipping for {RepoPath}: no refs to fetch.", repoPath);
            return (true, null);
        }

        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await RunMinimalFetchAsync(repoPath, refsToFetch, bearerToken, ct);

        // A branch whose remote counterpart has been deleted keeps its upstream in git config, so it lands
        // in the ref list and takes the whole fetch down with it ("couldn't find remote ref demo"). The
        // branch simply not existing on the remote is state to report, not a failure to surface on the row,
        // so drop those refs and fetch what is left.
        if (exitCode != 0)
        {
            var missing = ParseMissingRemoteRefs(CombineOutput(stdout, stderr));
            if (missing.Count > 0)
            {
                var remaining = refsToFetch.Where(r => !missing.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                logger.LogInformation("Git minimal fetch for {RepoPath}: remote ref(s) {Missing} no longer exist, retrying with {Remaining}",
                    repoPath, string.Join(", ", missing), remaining.Count == 0 ? "<none>" : string.Join(", ", remaining));

                if (remaining.Count == 0)
                {
                    sw.Stop();
                    return (true, null);
                }

                refsToFetch = remaining;
                (exitCode, stdout, stderr) = await RunMinimalFetchAsync(repoPath, refsToFetch, bearerToken, ct);
            }
        }

        sw.Stop();
        logger.LogDebug("Git minimal fetch git process completed for {RepoPath} in {ElapsedMs}ms. ExitCode={ExitCode}", repoPath, sw.ElapsedMilliseconds, exitCode);
        if (exitCode != 0)
        {
            var combined = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? $"Git fetch (minimal) failed (exit code {exitCode})";
            logger.LogError("Git minimal fetch failed in {ElapsedMs}ms for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, exitCode, stdout, stderr);
            return (false, combined);
        }

        logger.LogDebug("Git minimal fetch completed in {ElapsedMs}ms for {RepoPath}. Refs={Refs}", sw.ElapsedMilliseconds, repoPath, string.Join(", ", refsToFetch));
        return (true, null);
    }

    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunMinimalFetchAsync(string repoPath, IReadOnlyList<string> refsToFetch, string? bearerToken, CancellationToken ct)
    {
        var refArgs = string.Join(" ", refsToFetch);
        var args = $"fetch origin --prune {refArgs}";

        logger.LogDebug("Git minimal fetch invoking git for {RepoPath}. Args={Args}, Refs={Refs}",
            repoPath, args, string.Join(", ", refsToFetch));

        return await RunFetchRetryingRefLockRaceAsync(
            async () => await runner.RunRemoteAsync(GitRemoteOperation.MinimalFetch, args, repoPath, bearerToken, ct), repoPath);
    }

    /// <summary>
    /// Runs a fetch and runs it once more when it failed only because another git process updated the same ref at the
    /// same time (issue 572). A hook sync starts its fetch as soon as a checkout hook arrives, which is when a "git pull"
    /// outside GrayMoon starts its own; the one that loses the ref lock exits 1 although the ref already holds the
    /// fetched commit. The second run finds the ref up to date. A second failure is reported like any other.
    /// </summary>
    private Task<(int ExitCode, string? Stdout, string? Stderr)> RunFetchRetryingRefLockRaceAsync(
        Func<Task<(int ExitCode, string? Stdout, string? Stderr)>> runFetch, string repoPath) =>
        RunFetchRetryingRefLockRaceAsync(runFetch, () =>
            logger.LogInformation("Git fetch for {RepoPath}: another git process updated a ref at the same time, fetching again", repoPath));

    internal static async Task<(int ExitCode, string? Stdout, string? Stderr)> RunFetchRetryingRefLockRaceAsync(
        Func<Task<(int ExitCode, string? Stdout, string? Stderr)>> runFetch, Action? onRetry = null)
    {
        var result = await runFetch();
        if (result.ExitCode == 0 || !IsConcurrentRefUpdate(CombineOutput(result.Stdout, result.Stderr)))
            return result;

        onRetry?.Invoke();
        return await runFetch();
    }

    /// <summary>
    /// True when git could not update a ref because it changed or was locked while the fetch ran
    /// ("cannot lock ref '...': is at X but expected Y", "unable to update local ref").
    /// </summary>
    internal static bool IsConcurrentRefUpdate(string? output) =>
        !string.IsNullOrWhiteSpace(output)
        && (output.Contains("cannot lock ref", StringComparison.OrdinalIgnoreCase)
            || output.Contains("unable to update local ref", StringComparison.OrdinalIgnoreCase));

    /// <summary>Ref names git reported as absent on the remote, from "couldn't find remote ref &lt;name&gt;" lines.</summary>
    internal static List<string> ParseMissingRemoteRefs(string? output)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(output))
            return missing;

        foreach (Match match in MissingRemoteRefRegex.Matches(output))
        {
            var name = match.Groups[1].Value.Trim().TrimEnd('.', ',', ';', '\'', '"');
            if (name.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase))
                name = name.Substring("refs/heads/".Length);
            if (name.Length > 0 && !missing.Contains(name, StringComparer.OrdinalIgnoreCase))
                missing.Add(name);
        }

        return missing;
    }

    [GeneratedRegex(@"couldn't find remote ref (\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex MissingRemoteRefRegex { get; }

    public async Task<(bool? OnOrigin, string? ErrorMessage)> FetchBranchAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (null, "Invalid repository path");
        if (!GitRefArgument.IsSafe(branchName))
            return (null, GitRefArgument.NotValidMessage(branchName));

        string[] args = ["fetch", "--no-tags", "--", "origin", $"+refs/heads/{branchName}:refs/remotes/origin/{branchName}"];
        var (exitCode, stdout, stderr) = await RunFetchRetryingRefLockRaceAsync(
            async () => await runner.RunRemoteAsync(GitRemoteOperation.Fetch, args, repoPath, bearerToken, ct), repoPath);
        if (exitCode == 0)
            return (true, null);

        var output = CombineOutput(stdout, stderr);
        if (ParseMissingRemoteRefs(output).Contains(branchName, StringComparer.Ordinal))
            return (false, null);

        logger.LogError(
            "Git fetch of one branch failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}",
            repoPath, branchName, exitCode, stdout, stderr);
        return (null, GitRemoteAuth.WithAuthHint(output) ?? $"Git fetch failed (exit code {exitCode})");
    }




    /// <summary>
    /// With <c>merge.autoStash</c> set, git stashes local changes, pulls and puts them back: staged changes come back
    /// unstaged, and changes to an incoming file come back as a conflict while git reports success. Without it git
    /// refuses and touches nothing.
    /// </summary>
    private const string NoAutoStashPrefix = "-c merge.autoStash=false ";

    /// <summary>The answer of an attempt that did not start git. Without text it is not tried again.</summary>
    private static readonly (int ExitCode, string? Stdout, string? Stderr) RefusedAttempt = (-1, null, null);

    public async Task<(bool Known, string? Operation)> GetOperationInProgressAsync(string repoPath, CancellationToken ct)
    {
        var gitDir = await GitDirectoryLocator.ResolveGitDirAsync(runner, repoPath, ct);
        return gitDir is null ? (false, null) : (true, GitOperationInProgress.Find(gitDir));
    }

    /// <summary>
    /// <c>Refused</c> is null when a pull may start: nothing is unfinished in the checkout, whose own git directory is
    /// <c>GitDir</c>.
    /// </summary>
    private async Task<(GitPullResult? Refused, string GitDir)> RefusePullAsync(string repoPath, CancellationToken ct)
    {
        var gitDir = await GitDirectoryLocator.ResolveGitDirAsync(runner, repoPath, ct);
        if (gitDir is null)
            return (new GitPullResult(false, "The git directory of the repository could not be found. Nothing was pulled."), "");
        return (GitOperationInProgress.Find(gitDir) is { } operation ? RefusedPull(repoPath, operation) : null, gitDir);
    }

    private GitPullResult RefusedPull(string repoPath, string operation)
    {
        logger.LogWarning("Git pull refused for {RepoPath}: a {Operation} is in progress", repoPath, operation);
        return new GitPullResult(false, GitOperationInProgress.RefusedMessage(operation)) { OperationInProgress = operation };
    }

    /// <summary>
    /// Undoes the merge that a cancelled pull left open. Null when that worked; otherwise the failure, which the caller
    /// reports instead of the cancellation. Not cancellable: the job is cancelled already. The caller holds the write lock
    /// and knows that the open merge is the one of its pull.
    /// </summary>
    private async Task<GitPullResult?> UndoCancelledPullAsync(string repoPath, DateTime openMerge)
    {
        var conflicted = await UnmergedPathsAsync(repoPath, CancellationToken.None) ?? [];
        var (aborted, abortError) = await AbortMergeHoldingLockAsync(repoPath, CancellationToken.None);
        return aborted
            ? null
            : new GitPullResult(false, GitRemoteIntegrateService.AbortFailedMessage(abortError))
            {
                OpenMerge = openMerge,
                MergeConflict = conflicted.Count > 0,
                ConflictedPaths = conflicted,
                MergeAbortFailed = true,
            };
    }

    /// <summary>True when the index has unmerged entries; null when git could not say.</summary>
    private async Task<bool?> HasUnmergedEntriesAsync(string repoPath, CancellationToken ct) =>
        await UnmergedPathsAsync(repoPath, ct) is { } paths ? paths.Count > 0 : null;

    /// <summary>The files with unmerged entries in the index, each once; null when git could not say.</summary>
    private async Task<IReadOnlyList<string>?> UnmergedPathsAsync(string repoPath, CancellationToken ct)
    {
        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git", ["--no-optional-locks", "ls-files", "--unmerged", "-z"], repoPath, null, ct, GitLockIntent.Read);
        if (exitCode == 0)
        {
            // One entry per stage of a file: <mode> SP <sha> SP <stage> TAB <path> NUL.
            return (stdout ?? "")
                .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry[(entry.IndexOf('\t') + 1)..])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        logger.LogWarning("Git ls-files --unmerged failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, exitCode, stderr);
        return null;
    }

    public async Task<GitPullResult> PullAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct, bool skipHooks = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName))
            return new GitPullResult(false, "Invalid repository path or branch name");

        var hooksPrefix = GetHooksConfigPrefix(skipHooks);

        if (!GitRefArgument.IsSafe(branchName))
            return new GitPullResult(false, GitRefArgument.NotValidMessage(branchName));

        var (refused, gitDir) = await RefusePullAsync(repoPath, ct);
        if (refused is not null)
            return refused;

        // Never a rebase, whatever pull.rebase says: it rewrites the local commits, and a merge abort cannot undo it.
        var args = $"{hooksPrefix}{NoAutoStashPrefix}pull --no-rebase origin {branchName}";
        var logArgs = args;

        // The merge this pull has open, by the time it was opened. The repository is free while the pull waits for its turn
        // and between two attempts, and somebody can open a merge, or abort this one and open another, in that time.
        DateTime? ownMerge = null;
        IReadOnlyList<string> conflicted = [];
        GitPullResult? notUndone = null;

        async Task<(int ExitCode, string? Stdout, string? Stderr)> AttemptAsync(Func<Task<(int ExitCode, string? Stdout, string? Stderr)>> runGit)
        {
            refused = null;
            notUndone = null;
            if (GitOperationInProgress.Find(gitDir) is { } operation && !(ownMerge is not null && GitOperationInProgress.MergeOpenedAt(gitDir) == ownMerge))
            {
                ownMerge = null;
                refused = RefusedPull(repoPath, operation);
                return RefusedAttempt;
            }

            try
            {
                var result = await runGit();
                ownMerge = result.ExitCode != 0 ? GitOperationInProgress.MergeOpenedAt(gitDir) : null;
                // The answer decides whether the merge is undone, so a cancellation that arrives after git has exited does
                // not stop the question.
                conflicted = ownMerge is null ? [] : await UnmergedPathsAsync(repoPath, CancellationToken.None) ?? [];
                return result;
            }
            catch (OperationCanceledException ex) when (ex is not PathUnderRemovalException)
            {
                // Cancelled while git ran. In a folder that is being removed no git may start, and the merge goes with the folder.
                ownMerge = GitOperationInProgress.MergeOpenedAt(gitDir);
                if (ownMerge is { } openMerge)
                    notUndone = await UndoCancelledPullAsync(repoPath, openMerge);
                if (notUndone is null)
                    ownMerge = null;
                throw;
            }
        }

        var sw = Stopwatch.StartNew();
        GitRemoteResult run;
        try
        {
            run = await runner.RunRemoteAsync(GitRemoteOperation.Pull, args, repoPath, bearerToken, ct, inTurn: AttemptAsync);
        }
        catch (OperationCanceledException ex) when (ownMerge is not null && ex is not PathUnderRemovalException)
        {
            // Cancelled between two attempts, the first of which left its merge open.
            notUndone ??= await runner.WithRepoWriteLockAsync(
                repoPath,
                async _ => GitOperationInProgress.MergeOpenedAt(gitDir) == ownMerge ? await UndoCancelledPullAsync(repoPath, ownMerge.Value) : null,
                CancellationToken.None);
            if (notUndone is not null)
                return notUndone;
            throw;
        }

        if (refused is not null)
            return refused;

        var (exitCode, stdout, stderr) = run;
        sw.Stop();

        if (exitCode != 0)
        {
            var combinedOutput = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? "";
            if (ownMerge is not null)
            {
                logger.LogWarning("Git pull left a merge open for {RepoPath}. Branch={Branch}, Conflict={Conflict}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, branchName, conflicted.Count > 0, exitCode, stdout, stderr);
                return new GitPullResult(false, combinedOutput) { OpenMerge = ownMerge, MergeConflict = conflicted.Count > 0, ConflictedPaths = conflicted };
            }

            logger.LogError("Git pull failed in {ElapsedMs}ms for {RepoPath}. Args={Args}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, logArgs, exitCode, stdout, stderr);
            return new GitPullResult(false, combinedOutput) { LocalChangesBlock = IsBlockedByLocalChanges(stdout, stderr) };
        }

        logger.LogInformation("Git pull completed in {ElapsedMs}ms for {RepoPath}. Args={Args}, Branch={Branch}", sw.ElapsedMilliseconds, repoPath, logArgs, branchName);
        return new GitPullResult(true);
    }

    public async Task<GitPullResult> PullFastForwardOnlyAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct, bool skipHooks = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName) || branchName.StartsWith('-'))
            return new GitPullResult(false, "Invalid repository path or branch name");

        if (!GitRefArgument.IsSafe(branchName))
            return new GitPullResult(false, GitRefArgument.NotValidMessage(branchName));

        var (refused, gitDir) = await RefusePullAsync(repoPath, ct);
        if (refused is not null)
            return refused;

        var args = $"{GetHooksConfigPrefix(skipHooks)}{NoAutoStashPrefix}pull --no-rebase --ff-only origin {branchName}";

        // Asked again in the pull's turn: somebody can start an operation while the pull waits for it.
        async Task<(int ExitCode, string? Stdout, string? Stderr)> AttemptAsync(Func<Task<(int ExitCode, string? Stdout, string? Stderr)>> runGit)
        {
            refused = GitOperationInProgress.Find(gitDir) is { } operation ? RefusedPull(repoPath, operation) : null;
            return refused is null ? await runGit() : RefusedAttempt;
        }

        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(GitRemoteOperation.Pull, args, repoPath, bearerToken, ct, inTurn: AttemptAsync);
        sw.Stop();
        if (refused is not null)
            return refused;

        if (exitCode != 0)
        {
            var combinedOutput = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? "";
            var localChangesBlock = IsBlockedByLocalChanges(stdout, stderr);
            logger.LogWarning("Git fast-forward pull refused in {ElapsedMs}ms for {RepoPath}. Args={Args}, ExitCode={ExitCode}, LocalChangesBlock={LocalChangesBlock}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, args, exitCode, localChangesBlock, stdout, stderr);
            return new GitPullResult(false, combinedOutput) { LocalChangesBlock = localChangesBlock };
        }

        logger.LogInformation("Git fast-forward pull completed in {ElapsedMs}ms for {RepoPath}. Args={Args}, Branch={Branch}", sw.ElapsedMilliseconds, repoPath, args, branchName);
        return new GitPullResult(true);
    }

    /// <summary>Git's refusal to update the working tree because tracked or untracked local files are in the way.</summary>
    internal static bool IsBlockedByLocalChanges(string? stdout, string? stderr)
    {
        var combined = string.Concat(stdout ?? string.Empty, stderr ?? string.Empty);
        return combined.Contains("would be overwritten", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("commit your changes or stash them", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(bool Success, string? ErrorMessage)> PushAsync(string repoPath, string branchName, string? bearerToken, bool setTracking = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName))
            return (false, "Invalid repository path or branch name");

        if (!GitRefArgument.IsSafe(branchName))
            return (false, GitRefArgument.NotValidMessage(branchName));

        var pushOpts = setTracking ? "-u " : "";
        var args = $"push {pushOpts}origin {branchName}";
        var logArgs = args;

        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(GitRemoteOperation.Push, args, repoPath, bearerToken, ct);
        sw.Stop();
        if (exitCode != 0)
        {
            var combined = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? "";
            logger.LogError("Git push failed in {ElapsedMs}ms for {RepoPath}. Args={Args}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, logArgs, exitCode, stdout, stderr);
            return (false, combined);
        }

        logger.LogInformation("Git push completed in {ElapsedMs}ms for {RepoPath}. Args={Args}, Branch={Branch}", sw.ElapsedMilliseconds, repoPath, logArgs, branchName);
        return (true, null);
    }

    public async Task<(bool? OnOrigin, string? ErrorMessage)> IsBranchOnOriginAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (null, "Invalid repository path");
        if (!GitRefArgument.IsSafe(branchName))
            return (null, GitRefArgument.NotValidMessage(branchName));

        var remoteRef = $"refs/heads/{branchName}";
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(
            GitRemoteOperation.LsRemote, ["ls-remote", "--heads", "--", "origin", remoteRef], repoPath, bearerToken, ct);
        if (exitCode != 0)
        {
            logger.LogWarning(
                "Git ls-remote for one branch failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}",
                repoPath, branchName, exitCode, stdout, stderr);
            return (null, GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? $"Git ls-remote failed (exit code {exitCode})");
        }

        // Git matches the end of the name, so "team/refs/heads/x" is listed for "refs/heads/x" too.
        return ((stdout ?? "").Split('\n').Any(line => line.TrimEnd('\r').EndsWith($"\t{remoteRef}", StringComparison.Ordinal)), null);
    }

    public async Task<(string Verdict, string? ErrorMessage)> PublishBranchNameAsync(string repoPath, string branchName, string sha, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (PublishBranchNameVerdicts.Failed, "Invalid repository path");
        if (!GitRefArgument.IsSafe(branchName))
            return (PublishBranchNameVerdicts.Failed, GitRefArgument.NotValidMessage(branchName));
        if (!GitRefArgument.IsFullCommitId(sha))
            return (PublishBranchNameVerdicts.Failed, "The commit to publish is not a full commit id.");

        var remoteRef = $"refs/heads/{branchName}";
        var sw = Stopwatch.StartNew();
        // The empty lease means "only while this ref does not exist on the remote".
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(
            GitRemoteOperation.Push,
            ["push", "--porcelain", $"--force-with-lease={remoteRef}:", "--", "origin", $"{sha}:{remoteRef}"],
            repoPath,
            bearerToken,
            ct);
        sw.Stop();

        // One line per ref: <flag> TAB <from>:<to> TAB <summary>. "=" is up to date, "!" is rejected.
        var refLine = (stdout ?? "").Split('\n')
            .Select(l => l.TrimEnd('\r').Split('\t'))
            .FirstOrDefault(fields => fields.Length >= 2 && fields[1].EndsWith($":{remoteRef}", StringComparison.Ordinal));
        if (exitCode == 0)
        {
            var alreadyThere = refLine is not null && refLine[0] == "=";
            logger.LogInformation(
                "Git publish of branch name completed in {ElapsedMs}ms for {RepoPath}. Branch={Branch}, Sha={Sha}, AlreadyThere={AlreadyThere}",
                sw.ElapsedMilliseconds, repoPath, branchName, sha, alreadyThere);
            return (alreadyThere ? PublishBranchNameVerdicts.AlreadyOnRemote : PublishBranchNameVerdicts.Published, null);
        }

        var combined = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? $"Git push failed (exit code {exitCode})";
        logger.LogError(
            "Git publish of branch name failed in {ElapsedMs}ms for {RepoPath}. Branch={Branch}, Sha={Sha}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}",
            sw.ElapsedMilliseconds, repoPath, branchName, sha, exitCode, stdout, stderr);
        return refLine is not null && refLine[0] == "!" && IsForceWithLeaseRejected(string.Join('\t', refLine))
            ? (PublishBranchNameVerdicts.RemoteChanged, $"The branch '{branchName}' was created on origin in the meantime.")
            : (PublishBranchNameVerdicts.Failed, combined);
    }

    public async Task<(bool Success, string? ErrorMessage)> AbortMergeAsync(string repoPath, DateTime openMerge, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (false, GitRemoteIntegrateService.AbortFailedMessage("Invalid repository path"));

        return await runner.WithRepoWriteLockAsync(repoPath, AbortOwnMergeAsync, ct);

        async Task<(bool Success, string? ErrorMessage)> AbortOwnMergeAsync(CancellationToken c)
        {
            var gitDir = await GitDirectoryLocator.ResolveGitDirAsync(runner, repoPath, c);
            if (gitDir is null)
                return (false, GitRemoteIntegrateService.AbortFailedMessage("The git directory of the repository could not be found."));

            var openNow = GitOperationInProgress.MergeOpenedAt(gitDir);
            if (openNow is null)
            {
                logger.LogInformation("Nothing to abort for {RepoPath}: the merge of the pull is not open any more", repoPath);
                return (true, null);
            }

            if (openNow != openMerge)
            {
                logger.LogWarning("Git merge --abort not run for {RepoPath}: the open merge is not the one of the pull", repoPath);
                return (false, GitRemoteIntegrateService.AnotherMergeOpenMessage);
            }

            var (aborted, abortError) = await AbortMergeHoldingLockAsync(repoPath, c);
            return (aborted, aborted ? null : GitRemoteIntegrateService.AbortFailedMessage(abortError));
        }
    }

    /// <summary>
    /// Aborts whatever merge is open. The caller holds the repository's write lock and knows that it is the merge of its pull.
    /// </summary>
    private async Task<(bool Success, string? ErrorMessage)> AbortMergeHoldingLockAsync(string repoPath, CancellationToken ct)
    {
        var (exitCode, stdout, stderr) = await runner.RunHoldingLockAsync("git", ["merge", "--abort"], repoPath, null, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git merge --abort failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return (false, CombineOutput(stdout, stderr) ?? $"git merge --abort failed (exit code {exitCode})");
        }

        var (known, operation) = await GetOperationInProgressAsync(repoPath, ct);
        if (!known || operation is not null || await HasUnmergedEntriesAsync(repoPath, ct) != false)
        {
            logger.LogError("Git merge --abort reported success for {RepoPath}, but the checkout is not clean of the merge. GitDirKnown={Known}, Operation={Operation}", repoPath, known, operation);
            return (false, "git merge --abort reported success, but the merge is still there or could not be checked.");
        }

        logger.LogInformation("Git merge aborted for {RepoPath}", repoPath);
        return (true, null);
    }

    public async Task<(bool Success, bool HasConflicts, IReadOnlyList<string> ConflictFiles, string? ErrorMessage)> MergeFromRemoteAsync(string repoPath, string remoteBranch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (false, false, Array.Empty<string>(), "Invalid repository path");

        var sw = Stopwatch.StartNew();
        if (!GitRefArgument.IsSafe(remoteBranch))
            return (false, false, Array.Empty<string>(), GitRefArgument.NotValidMessage(remoteBranch));

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"merge --no-edit {remoteBranch}", repoPath, ct);
        sw.Stop();

        if (exitCode == 0)
        {
            logger.LogInformation("Git merge completed in {ElapsedMs}ms for {RepoPath}. Branch={Branch}", sw.ElapsedMilliseconds, repoPath, remoteBranch);
            return (true, false, Array.Empty<string>(), null);
        }

        // Exit code 1 with conflict markers = merge conflict; repo is left in MERGE_HEAD state.
        if (GitResiliencePipelines.IsMergeConflict(stdout, stderr))
        {
            logger.LogWarning("Git merge conflict detected in {ElapsedMs}ms for {RepoPath}. Branch={Branch}", sw.ElapsedMilliseconds, repoPath, remoteBranch);
            var conflictFiles = await GetConflictFilesAsync(repoPath, ct);
            return (false, true, conflictFiles, null);
        }

        var combined = CombineOutput(stdout, stderr) ?? "Merge failed";
        logger.LogError("Git merge failed in {ElapsedMs}ms for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, remoteBranch, exitCode, stdout, stderr);
        return (false, false, Array.Empty<string>(), combined);
    }

    private async Task<IReadOnlyList<string>> GetConflictFilesAsync(string repoPath, CancellationToken ct)
    {
        // Read-only: runs immediately after MergeFromRemoteAsync's own write-locked merge attempt has
        // already completed and released the lock, purely to enumerate the conflicted paths for the
        // caller. Matches the precedent already shipped in GitCliRepositoryGitChangesService, where a
        // write-locked mutation (stage/unstage/discard) is immediately followed by a Read-intent status
        // call to build the response snapshot - no caller of MergeFromRemoteAsync (only
        // UpdateBranchFromDefaultCommand) does anything else with the repo after this call returns, so
        // there is nothing for the write lock to order this against.
        var (exitCode, stdout, _) = await runner.RunAsync("git", "--no-optional-locks status --porcelain", repoPath, ct, intent: GitLockIntent.Read);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return Array.Empty<string>();

        return stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length >= 2 && (line[0] == 'U' || line[1] == 'U'
                || (line[0] == 'A' && line[1] == 'A')
                || (line[0] == 'D' && line[1] == 'D')))
            .Select(line => line.Substring(3).Trim())
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .ToList();
    }




    public async Task<IReadOnlyList<string>> GetRemoteBranchesAsync(string repoPath, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<string>();

        const string args = "ls-remote --heads origin";
        var logArgs = args;

        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(GitRemoteOperation.LsRemote, args, repoPath, bearerToken, ct);
        sw.Stop();
        if (exitCode != 0)
        {
            LogIfAuthFailure("ls-remote", repoPath, stdout, stderr);
            logger.LogWarning("Git ls-remote failed in {ElapsedMs}ms for {RepoPath}. Args={Args}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", sw.ElapsedMilliseconds, repoPath, logArgs, exitCode, stdout, stderr);
            return Array.Empty<string>();
        }

        var branches = (stdout ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line) && line.Contains("refs/heads/"))
            .Select(line =>
            {
                var parts = line.Split(new[] { '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[1].StartsWith("refs/heads/"))
                    return parts[1].Substring("refs/heads/".Length);
                return null;
            })
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .OrderBy(b => b!)
            .ToList();

        return branches!;
    }

    public async Task<(bool Success, string? ErrorMessage)> CheckoutBranchAsync(string repoPath, string branchName, CancellationToken ct, bool skipHooks = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName))
            return (false, "Invalid repository path or branch name");
        if (!GitRefArgument.IsSafe(branchName))
            return (false, GitRefArgument.NotValidMessage(branchName));

        var hooksPrefix = GetHooksConfigPrefix(skipHooks);

        if (await reader.RefExistsAsync(repoPath, $"refs/heads/{branchName}", ct))
        {
            var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"{hooksPrefix}checkout {branchName}", repoPath, ct);
            if (exitCode != 0)
            {
                logger.LogError("Git checkout failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, branchName, exitCode, stdout, stderr);
                return (false, CombineOutput(stdout, stderr));
            }
        }
        else
        {
            if (await reader.RefExistsAsync(repoPath, $"origin/{branchName}", ct))
            {
                var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"{hooksPrefix}checkout -b {branchName} origin/{branchName}", repoPath, ct);
                if (exitCode != 0)
                {
                    logger.LogError("Git checkout failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, branchName, exitCode, stdout, stderr);
                    return (false, CombineOutput(stdout, stderr));
                }
            }
            else if (!await reader.RefExistsAsync(repoPath, "HEAD", ct))
            {
                // A repository without commits has no branch to check out: a branch there is only the name the
                // unborn HEAD points at ("pathspec did not match"). The name it is already on is a success, any
                // other name moves the unborn HEAD, which keeps the index and the files.
                if (!string.Equals(await reader.GetCurrentBranchNameAsync(repoPath, ct), branchName, StringComparison.Ordinal))
                {
                    var (exitCode, stdout, stderr) = await runner.RunAsync("git", [.. GetHooksConfigArgs(skipHooks), "checkout", "-b", branchName, "--"], repoPath, null, ct);
                    if (exitCode != 0)
                    {
                        logger.LogError("Git checkout failed for {RepoPath}, which has no commits. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, branchName, exitCode, stdout, stderr);
                        return (false, CombineOutput(stdout, stderr));
                    }
                }
            }
            else
            {
                var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"{hooksPrefix}checkout {branchName}", repoPath, ct);
                if (exitCode != 0)
                {
                    logger.LogError("Git checkout failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, branchName, exitCode, stdout, stderr);
                    return (false, CombineOutput(stdout, stderr));
                }
            }
        }

        logger.LogInformation("Git checkout completed for {RepoPath}. Branch={Branch}", repoPath, branchName);
        return (true, null);
    }

    public async Task<CreateBranchResult> CreateBranchAsync(string repoPath, string newBranchName, string baseBranchName, CancellationToken ct, bool skipHooks = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(newBranchName) || string.IsNullOrWhiteSpace(baseBranchName))
            return new CreateBranchResult(false, "Invalid repository path or branch name", false);
        if (!GitRefArgument.IsSafe(newBranchName))
            return new CreateBranchResult(false, GitRefArgument.NotValidMessage(newBranchName), false);
        if (!GitRefArgument.IsSafe(baseBranchName))
            return new CreateBranchResult(false, GitRefArgument.NotValidMessage(baseBranchName), false);

        var hooksArgs = GetHooksConfigArgs(skipHooks);

        // A branch of that name is already there: it is checked out as it is, the requested base is not used, and
        // the caller is told through AlreadyExisted so it can say so. Decided before the create, so a create that
        // fails for any other reason (a bad base, local changes in the way) is a failure and never ends on another branch.
        if (await reader.RefExistsAsync(repoPath, $"refs/heads/{newBranchName}", ct))
        {
            logger.LogWarning("Branch {Branch} already exists in {RepoPath}; checking out the existing branch, base {BaseBranch} is not used.", newBranchName, repoPath, baseBranchName);
            var (coExit, coOut, coErr) = await runner.RunAsync("git", [.. hooksArgs, "checkout", newBranchName, "--"], repoPath, null, ct);
            if (coExit != 0)
            {
                logger.LogError("Git checkout of existing branch failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}", repoPath, newBranchName, coExit);
                return new CreateBranchResult(false, CombineOutput(coOut, coErr), true);
            }
            return new CreateBranchResult(true, null, true);
        }

        var trimmedBase = baseBranchName.Trim();
        if (trimmedBase.StartsWith('-'))
            return new CreateBranchResult(false, $"'{trimmedBase}' is not a branch name", false);
        var startPoint = trimmedBase;
        var remoteCandidate = trimmedBase.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
            ? trimmedBase
            : "origin/" + trimmedBase;

        if (await reader.RefExistsAsync(repoPath, remoteCandidate, ct))
            startPoint = remoteCandidate;

        // A repository without commits has no base to branch from ("'main' is not a commit"). Its current branch is
        // only a name, so the new branch takes its place: git moves the unborn HEAD and keeps the index and the files.
        // Only when the base is missing too; a base that exists is used as in any other repository.
        if (!await reader.RefExistsAsync(repoPath, "HEAD", ct) && !await reader.RefExistsAsync(repoPath, startPoint, ct))
        {
            var (unbornExit, unbornOut, unbornErr) = await runner.RunAsync("git", [.. hooksArgs, "checkout", "-b", newBranchName, "--"], repoPath, null, ct);
            if (unbornExit != 0)
            {
                logger.LogError("Git create branch failed for {RepoPath}, which has no commits. NewBranch={NewBranch}, ExitCode={ExitCode}", repoPath, newBranchName, unbornExit);
                return new CreateBranchResult(false, CombineOutput(unbornOut, unbornErr), false);
            }

            logger.LogInformation("Git branch {NewBranch} set as the current branch of {RepoPath}, which has no commits; base {BaseBranch} is not used.", newBranchName, repoPath, baseBranchName);
            return new CreateBranchResult(true, null, false);
        }

        // The start point is resolved to one commit first and the branch is created at exactly that commit, so the
        // recorded baseline is the commit the branch really starts on.
        var (revExit, revOut, revErr) = await runner.RunAsync("git", ["rev-parse", "--verify", "--quiet", startPoint + "^{commit}"], repoPath, null, ct, GitLockIntent.Read);
        var baseCommitSha = (revOut ?? "").Trim();
        if (revExit != 0 || string.IsNullOrEmpty(baseCommitSha))
        {
            logger.LogError("Git create branch failed for {RepoPath}: start point {StartPoint} is not a commit. ExitCode={ExitCode}", repoPath, startPoint, revExit);
            return new CreateBranchResult(false, CombineOutput(revOut, revErr) ?? $"'{baseBranchName}' is not a commit", false);
        }

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", [.. hooksArgs, "checkout", "-b", newBranchName, "--no-track", baseCommitSha, "--"], repoPath, null, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git create branch failed for {RepoPath}. NewBranch={NewBranch}, BaseBranch={BaseBranch}, ExitCode={ExitCode}", repoPath, newBranchName, baseBranchName, exitCode);
            return new CreateBranchResult(false, CombineOutput(stdout, stderr), false);
        }

        logger.LogInformation("Git branch created for {RepoPath}. NewBranch={NewBranch}, BaseBranch={BaseBranch}, StartRef={StartRef}, BaseCommit={BaseCommit}", repoPath, newBranchName, baseBranchName, startPoint, baseCommitSha);
        return new CreateBranchResult(true, null, false, startPoint, baseCommitSha);
    }

    public async Task<(bool Success, string? ErrorMessage)> DeleteBranchAsync(string repoPath, string branchName, bool isRemote, bool force, CancellationToken ct, bool skipHooks = false, string? bearerToken = null, string? expectedSha = null)
    {
        var result = await DeleteBranchDetailedAsync(repoPath, branchName, isRemote, force, ct, skipHooks, bearerToken, expectedSha);
        return (result.Success, result.ErrorMessage);
    }

    /// <inheritdoc />
    public async Task<BranchDeleteResult> DeleteBranchDetailedAsync(string repoPath, string branchName, bool isRemote, bool force, CancellationToken ct, bool skipHooks = false, string? bearerToken = null, string? expectedSha = null)
    {
        var details = new BranchDeleteDetails();
        var (success, errorMessage) = await DeleteBranchCoreAsync(repoPath, branchName, isRemote, force, ct, skipHooks, bearerToken, expectedSha, details);
        return new BranchDeleteResult(
            success,
            errorMessage,
            success ? null : details.FailureKind ?? BranchDeleteFailureKinds.Failed,
            details.BranchSha,
            details.HasUpstream,
            details.AlreadyAbsent);
    }

    /// <summary>What <see cref="DeleteBranchCoreAsync"/> learned on the way, for the detailed result.</summary>
    private sealed class BranchDeleteDetails
    {
        public string? FailureKind { get; set; }
        public string? BranchSha { get; set; }
        public bool? HasUpstream { get; set; }
        public bool AlreadyAbsent { get; set; }
    }

    private async Task<(bool Success, string? ErrorMessage)> DeleteBranchCoreAsync(string repoPath, string branchName, bool isRemote, bool force, CancellationToken ct, bool skipHooks, string? bearerToken, string? expectedSha, BranchDeleteDetails details)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName))
            return (false, "Invalid repository path or branch name");
        if (!GitRefArgument.IsSafe(branchName))
            return (false, GitRefArgument.NotValidMessage(branchName));

        if (isRemote)
        {
            var name = branchName.Trim();
            if (name.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
                name = name.Substring("origin/".Length);
            if (string.IsNullOrWhiteSpace(name))
                return (false, "Invalid branch name");

            var defaultBranch = await reader.GetDefaultBranchNameAsync(repoPath, ct);
            if (!string.IsNullOrWhiteSpace(defaultBranch)
                && name.Equals(defaultBranch.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Refusing to delete default branch {Branch} in {RepoPath}", name, repoPath);
                details.FailureKind = BranchDeleteFailureKinds.Protected;
                return (false, "Cannot delete the repository default branch.");
            }

            var hooksPrefix = GetHooksConfigPrefix(skipHooks);

            // Lease-based delete (D4): fetch so the lease compares against the current remote tip, then
            // push a delete that refuses when origin/<name> is no longer at expectedSha.
            if (!string.IsNullOrWhiteSpace(expectedSha))
            {
                // Ask the remote first. When the host already deleted the branch (e.g. GitHub's delete-on-merge)
                // there is nothing to fetch or push: just drop the stale tracking ref and report success, instead
                // of running a fetch and a push that are both guaranteed to fail noisily.
                if (await IsRemoteBranchAbsentAsync(repoPath, name, bearerToken, ct))
                {
                    var trackingRef = $"refs/remotes/origin/{name}";
                    if (await reader.RefExistsAsync(repoPath, trackingRef, ct))
                        await runner.RunAsync("git", $"{hooksPrefix}update-ref -d {trackingRef}", repoPath, ct);
                    logger.LogInformation("Git remote branch already absent on origin for {RepoPath}. Branch={Branch}; pruned stale tracking ref.", repoPath, name);
                    details.AlreadyAbsent = true;
                    return (true, null);
                }

                // Always fetch this branch's remote tip (plus default when known) so the lease compares
                // against current origin state, even when the local branch has no upstream configured.
                var (fetchOk, fetchErr) = await FetchMinimalAsync(
                    repoPath, name, $"origin/{name}", bearerToken, ct, skipUpstreamCheck: true);
                if (!fetchOk)
                {
                    logger.LogWarning(
                        "Fetch before lease remote delete failed for {RepoPath}. Branch={Branch}, Error={Error}",
                        repoPath, name, fetchErr);
                    return (false, string.IsNullOrWhiteSpace(fetchErr)
                        ? "Could not fetch remote before deleting the branch."
                        : fetchErr);
                }

                var leaseSpec = $"refs/heads/{name}:{expectedSha.Trim()}";
                var leaseArgs = $"{hooksPrefix}push --force-with-lease={leaseSpec} origin :{name}";
                // The failure output is not mirrored as red stderr up front: a branch the host already deleted
                // (delete-on-merge) is a success, so only a real failure is shown red, below.
                var (leaseExit, leaseStdout, leaseStderr) = await runner.RunRemoteAsync(GitRemoteOperation.Push, leaseArgs, repoPath, bearerToken, ct, mirrorFailureOutputAsStderr: false);
                if (leaseExit != 0)
                {
                    var combined = GitRemoteAuth.WithAuthHint(CombineOutput(leaseStdout, leaseStderr)) ?? "";
                    if (IsRemoteBranchAlreadyDeleted(combined))
                    {
                        logger.LogInformation("Git remote branch already deleted for {RepoPath}. Branch={Branch}", repoPath, name);
                        details.AlreadyAbsent = true;
                        return (true, null);
                    }

                    CommandLineService.MirrorCombinedOutputAsStderr(leaseStdout, leaseStderr);

                    if (IsForceWithLeaseRejected(combined))
                    {
                        details.FailureKind = BranchDeleteFailureKinds.LeaseRefused;
                        logger.LogWarning(
                            "Git force-with-lease remote delete refused for {RepoPath}. Branch={Branch}",
                            repoPath, name);
                        return (false, "Remote branch tip no longer matches this Feature. Someone else may have pushed; remote branch was kept.");
                    }

                    logger.LogWarning(
                        "Git force-with-lease remote delete failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}",
                        repoPath, name, leaseExit);
                    return (false, combined);
                }

                logger.LogInformation("Git remote branch deleted with lease for {RepoPath}. Branch={Branch}", repoPath, name);
                return (true, null);
            }

            var args = $"{hooksPrefix}push origin --delete {name}";
            // Not mirrored as red stderr up front: a branch the host already deleted (e.g. the PR merge deleted it)
            // is a success here, so only a real failure is shown red, below.
            var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(GitRemoteOperation.Push, args, repoPath, bearerToken, ct, mirrorFailureOutputAsStderr: false);
            if (exitCode != 0)
            {
                var combined = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? "";
                if (IsRemoteBranchAlreadyDeleted(combined))
                {
                    logger.LogInformation("Git remote branch already deleted for {RepoPath}. Branch={Branch}", repoPath, name);
                    details.AlreadyAbsent = true;
                    return (true, null);
                }
                CommandLineService.MirrorCombinedOutputAsStderr(stdout, stderr);
                logger.LogWarning("Git push --delete failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}", repoPath, name, exitCode);
                return (false, combined);
            }
            logger.LogInformation("Git remote branch deleted for {RepoPath}. Branch={Branch}", repoPath, name);
            return (true, null);
        }

        var localName = branchName.Trim();
        if (localName.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
            localName = localName.Substring("origin/".Length);
        if (string.IsNullOrWhiteSpace(localName))
            return (false, "Invalid branch name");

        // One process says whether the branch exists and whether it is the one checked out here: "%(HEAD)" is "*"
        // for the current branch. They were two processes, for every repository of a removed Feature.
        var localRef = $"refs/heads/{localName}";
        var (exitRef, stdoutRef, _) = await runner.RunAsync(
            "git", ["for-each-ref", "--format=%(HEAD)%(refname)%09%(objectname)%09%(upstream)", "--", localRef], repoPath, null, ct, GitLockIntent.Read);
        // The pattern also lists branches below this name ("team" lists "team/login"), so the line must name this ref.
        // Tab-separated: the HEAD marker ("*" or a space) and the ref, then the tip, then the upstream.
        var refLine = exitRef != 0
            ? null
            : (stdoutRef ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd('\r').Split('\t'))
                .FirstOrDefault(fields => fields[0].Length == localRef.Length + 1 && fields[0].EndsWith(localRef, StringComparison.Ordinal));
        if (refLine is null)
        {
            logger.LogWarning("Branch {Branch} does not exist in {RepoPath}", localName, repoPath);
            details.FailureKind = BranchDeleteFailureKinds.NotFound;
            return (false, "Branch does not exist.");
        }

        details.BranchSha = refLine.Length > 1 && refLine[1].Length > 0 ? refLine[1] : null;
        details.HasUpstream = refLine.Length > 2 && refLine[2].Length > 0;

        if (refLine[0][0] == '*')
        {
            logger.LogWarning("Cannot delete current branch {Branch} in {RepoPath}", localName, repoPath);
            details.FailureKind = BranchDeleteFailureKinds.CheckedOut;
            return (false, "Cannot delete the current branch. Check out another branch first.");
        }

        // The caller decided for a particular tip (the one it reviewed, or the one a merged pull request merged). A
        // branch that has moved since is another branch as far as that decision goes, and is kept.
        if (!string.IsNullOrWhiteSpace(expectedSha)
            && !string.Equals(details.BranchSha, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Branch {Branch} in {RepoPath} is no longer at the expected commit; not deleting.", localName, repoPath);
            details.FailureKind = BranchDeleteFailureKinds.TipChanged;
            return (false, $"The branch '{localName}' has new commits since it was checked, so it was kept.");
        }

        // The reference-transaction hook reports the branch lists to the App. A caller that updates them itself skips it.
        var localHooksPrefix = GetHooksConfigPrefix(skipHooks);

        if (force)
        {
            var (exitForce, stdoutForce, stderrForce) = await runner.RunAsync("git", $"{localHooksPrefix}branch -D {localName}", repoPath, ct);
            if (exitForce != 0)
            {
                logger.LogWarning("Git branch force delete failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}", repoPath, localName, exitForce);
                return (false, CombineOutput(stdoutForce, stderrForce));
            }
            logger.LogInformation("Git branch force deleted for {RepoPath}. Branch={Branch}", repoPath, localName);
            return (true, null);
        }

        // Merged means reachable from HEAD or from origin/<default>. Plain `git branch -d` would also accept the
        // branch's own (possibly stale) remote-tracking ref, which is how a branch not yet merged into the checked-out
        // branch got deleted with a "not yet merged to HEAD" warning. Decide here, then delete.
        var mergedIntoHead = await IsAncestorAsync(repoPath, $"refs/heads/{localName}", "HEAD", ct);
        if (!mergedIntoHead)
        {
            var defaultOriginRef = await reader.GetDefaultBranchOriginRefAsync(repoPath, ct);
            var mergedIntoDefault = false;
            if (!string.IsNullOrWhiteSpace(defaultOriginRef))
            {
                var defaultRef = defaultOriginRef!.StartsWith("refs/", StringComparison.Ordinal)
                    ? defaultOriginRef
                    : $"refs/remotes/{defaultOriginRef}";
                mergedIntoDefault = await IsAncestorAsync(repoPath, $"refs/heads/{localName}", defaultRef, ct);
            }

            if (!mergedIntoDefault)
            {
                logger.LogWarning("Branch {Branch} is not fully merged in {RepoPath}; not deleting.", localName, repoPath);
                details.FailureKind = BranchDeleteFailureKinds.NotFullyMerged;
                return (false, $"error: The branch '{localName}' is not fully merged.");
            }

            var (exitMerged, stdoutMerged, stderrMerged) = await runner.RunAsync("git", $"{localHooksPrefix}branch -D {localName}", repoPath, ct);
            if (exitMerged != 0)
            {
                logger.LogWarning("Git branch delete failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}", repoPath, localName, exitMerged);
                return (false, CombineOutput(stdoutMerged, stderrMerged));
            }
            logger.LogInformation("Git branch deleted (merged into default branch) for {RepoPath}. Branch={Branch}", repoPath, localName);
            return (true, null);
        }

        var (exitCodeLocal, stdoutLocal, stderrLocal) = await runner.RunAsync("git", $"{localHooksPrefix}branch -d {localName}", repoPath, ct);
        if (exitCodeLocal != 0)
        {
            logger.LogWarning("Git branch delete failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}", repoPath, localName, exitCodeLocal);
            return (false, CombineOutput(stdoutLocal, stderrLocal));
        }

        logger.LogInformation("Git branch deleted for {RepoPath}. Branch={Branch}", repoPath, localName);
        return (true, null);
    }



    public async Task<(bool Success, string? ErrorMessage)> FetchTagsAsync(string repoPath, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (true, null);

        var sw = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(GitRemoteOperation.Fetch, "fetch origin --tags", repoPath, bearerToken, ct);
        sw.Stop();
        if (exitCode != 0)
        {
            var combined = GitRemoteAuth.WithAuthHint(CombineOutput(stdout, stderr)) ?? $"Git fetch tags failed (exit code {exitCode})";
            logger.LogWarning("Git fetch tags failed in {ElapsedMs}ms for {RepoPath}. ExitCode={ExitCode}", sw.ElapsedMilliseconds, repoPath, exitCode);
            return (false, combined);
        }
        logger.LogDebug("Git fetch tags completed in {ElapsedMs}ms for {RepoPath}", sw.ElapsedMilliseconds, repoPath);
        return (true, null);
    }

    public async Task<(bool Success, string? ErrorMessage)> CheckoutTagAsync(string repoPath, string tagName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(tagName))
            return (false, "Invalid repository path or tag name");

        var name = tagName.Trim();
        if (!GitRefArgument.IsSafe(name))
            return (false, $"'{name}' is not a valid tag name.");
        if (!await reader.RefExistsAsync(repoPath, $"refs/tags/{name}", ct))
            return (false, $"Tag '{name}' does not exist.");

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"-c advice.detachedHead=false checkout refs/tags/{name}", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git checkout tag failed for {RepoPath}. Tag={Tag}, ExitCode={ExitCode}", repoPath, name, exitCode);
            return (false, CombineOutput(stdout, stderr));
        }

        logger.LogInformation("Git checkout tag completed for {RepoPath}. Tag={Tag}", repoPath, name);
        return (true, null);
    }

    public async Task<(bool Success, string? ErrorMessage)> CheckoutCommitAsync(string repoPath, string commit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || !WorkspaceDefinitionTagPin.IsFullCommitHash(commit))
            return (false, "Invalid repository path or commit hash");

        var sha = commit.Trim().ToLowerInvariant();
        if (!await reader.RefExistsAsync(repoPath, $"{sha}^{{commit}}", ct))
            return (false, $"Commit '{sha}' does not exist in the repository.");

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"-c advice.detachedHead=false checkout --detach {sha}", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git checkout commit failed for {RepoPath}. Commit={Commit}, ExitCode={ExitCode}", repoPath, sha, exitCode);
            return (false, CombineOutput(stdout, stderr));
        }

        var head = await reader.GetHeadCommitAsync(repoPath, ct);
        if (!string.Equals(head, sha, StringComparison.OrdinalIgnoreCase))
            return (false, $"Checkout of commit '{sha}' left HEAD at '{head ?? "(none)"}'.");

        logger.LogInformation("Git checkout commit completed for {RepoPath}. Commit={Commit}", repoPath, sha);
        return (true, null);
    }

    public async Task<(bool Success, string? ErrorMessage)> CheckoutBranchAtCommitAsync(string repoPath, string branchName, string commit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || !WorkspaceDefinitionTagPin.IsFullCommitHash(commit))
            return (false, "Invalid repository path or commit hash");

        var branch = branchName?.Trim();
        if (!WorkspaceDefinitionRevisionPin.IsPlainBranchName(branch))
            return (false, $"'{branchName}' is not a valid branch name.");

        var sha = commit.Trim().ToLowerInvariant();
        if (!await reader.RefExistsAsync(repoPath, $"{sha}^{{commit}}", ct))
            return (false, $"Commit '{sha}' does not exist in the repository.");

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"checkout -B {branch} {sha}", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git checkout of a branch at a commit failed for {RepoPath}. Branch={Branch}, Commit={Commit}, ExitCode={ExitCode}", repoPath, branch, sha, exitCode);
            return (false, CombineOutput(stdout, stderr));
        }

        var head = await reader.GetHeadCommitAsync(repoPath, ct);
        if (!string.Equals(head, sha, StringComparison.OrdinalIgnoreCase))
            return (false, $"Checkout of branch '{branch}' at commit '{sha}' left HEAD at '{head ?? "(none)"}'.");

        // Without an upstream the branch could not pull. A branch the remote no longer has stays without one.
        if (await reader.RefExistsAsync(repoPath, $"refs/remotes/origin/{branch}", ct))
        {
            var (upstreamExit, upstreamOut, upstreamErr) = await runner.RunAsync("git", $"branch --set-upstream-to=origin/{branch} {branch}", repoPath, ct);
            if (upstreamExit != 0)
            {
                logger.LogError("Git set upstream failed for {RepoPath}. Branch={Branch}, ExitCode={ExitCode}", repoPath, branch, upstreamExit);
                return (false, CombineOutput(upstreamOut, upstreamErr));
            }
        }

        logger.LogInformation("Git checkout of a branch at a commit completed for {RepoPath}. Branch={Branch}, Commit={Commit}", repoPath, branch, sha);
        return (true, null);
    }




    public async Task SetDivergenceBaseBranchAsync(string repoPath, string? divergenceBaseBranch, CancellationToken ct)
    {
        var path = await GitDirectoryLocator.ResolveDivergenceBaseFilePathAsync(runner, repoPath, ct);
        if (path is null)
            return;

        if (string.IsNullOrWhiteSpace(divergenceBaseBranch))
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }

        var name = divergenceBaseBranch.Trim();
        if (name.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
            name = name["origin/".Length..];
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, name + "\n", ct);
    }















    public async Task<(bool Success, bool Committed, string? ErrorMessage)> StageAndCommitAsync(string repoPath, IReadOnlyList<string> pathsToStage, string commitMessage, CancellationToken ct, bool skipHooks = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (false, false, "Invalid repository path");
        if (pathsToStage == null || pathsToStage.Count == 0)
            return (false, false, "No paths to stage");
        if (string.IsNullOrWhiteSpace(commitMessage))
            return (false, false, "Commit message is required");

        var paths = new List<string>(pathsToStage.Count);
        foreach (var requested in pathsToStage.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            var validation = GitRepositoryPathValidator.Validate(repoPath, requested);
            if (!validation.IsValid)
                return (false, false, validation.ErrorMessage);
            if (!paths.Contains(validation.NormalizedRelativePath!, StringComparer.Ordinal))
                paths.Add(validation.NormalizedRelativePath!);
        }
        if (paths.Count == 0)
            return (false, false, "No paths to stage");

        var hooksArgs = GetHooksConfigArgs(skipHooks);

        GitStageSelection selection;
        try
        {
            var classifyStart = Stopwatch.GetTimestamp();
            using var session = ignore.Open(repoPath);
            selection = session.SelectStageable(paths);
            logger.LogDebug(
                "Git ignore classification: repo={RepoPath} elapsedMs={ElapsedMs} requested={Requested} excludedUntracked={Excluded} stageable={Stageable}",
                repoPath, (long)Stopwatch.GetElapsedTime(classifyStart).TotalMilliseconds, paths.Count, selection.ExcludedUntracked.Count, selection.Stageable.Count);
        }
        catch (GitIgnoreException ex)
        {
            logger.LogError(ex, "Git ignore classification failed for {RepoPath}", repoPath);
            return (false, false, ex.Message);
        }

        if (selection.ExcludedUntracked.Count > 0)
            logger.LogInformation("Skipping {Count} gitignored path(s) in {RepoPath}", selection.ExcludedUntracked.Count, repoPath);

        if (selection.Stageable.Count > 0)
        {
            var addPrefix = hooksArgs.Concat(["--literal-pathspecs", "add"]).ToArray();
            var addError = await runner.WithRepoWriteLockAsync(repoPath, async token =>
            {
                if (await ConflictGuard(repoPath).GetCommitRefusalAsync("StageFailed", token) is { } conflict)
                    return conflict.Message;
                if (await LinkGuard(repoPath).GetStageRefusalAsync(selection.Stageable, token) is { } refusal)
                    return refusal;

                var (addExit, addOut, addErr) = await RunPathspecOperationHoldingLockAsync(repoPath, addPrefix, selection.Stageable, token);
                return addExit == 0 ? null : (addErr ?? addOut ?? "").Trim();
            }, ct);
            if (addError is not null)
            {
                logger.LogError("Git add failed for {RepoPath}. {Error}", repoPath, addError);
                return (false, false, addError);
            }
        }

        var (stagedExit, _, stagedErr) = await runner.RunAsync("git", "diff --cached --quiet", repoPath, ct);
        if (stagedExit == 0)
        {
            logger.LogInformation("Git stage and commit skipped for {RepoPath}: nothing staged to commit", repoPath);
            return (true, false, null);
        }
        if (stagedExit != 1)
        {
            var err = (stagedErr ?? "").Trim();
            logger.LogError("Git staged diff check failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, stagedExit, err);
            return (false, false, string.IsNullOrWhiteSpace(err) ? "Failed to verify staged changes before commit." : err);
        }

        var messageNormalized = commitMessage.Replace("\r\n", "\n").Replace("\r", "\n").TrimEnd();
        var messageBytes = Encoding.UTF8.GetBytes(messageNormalized);
        var commitArgs = hooksArgs.Concat(["commit", "-F", "-"]).ToArray();
        var (commitExit, commitOut, commitErr) = await runner.RunAsync("git", commitArgs, repoPath, messageBytes, ct);
        if (commitExit != 0)
        {
            var err = (commitErr ?? commitOut ?? "").Trim();
            logger.LogError("Git commit failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, commitExit, err);
            return (false, false, err);
        }

        logger.LogInformation("Git stage and commit completed for {RepoPath}", repoPath);
        return (true, true, null);
    }

    private GitLinkGuard LinkGuard(string repoPath) =>
        new(repoPath, (arguments, token) => runner.RunHoldingLockAsync("git", arguments, repoPath, null, token));

    private GitConflictGuard ConflictGuard(string repoPath) =>
        new((arguments, token) => runner.RunHoldingLockAsync("git", arguments, repoPath, null, token));

    public async Task<(bool Success, string? ErrorMessage)> ResetToRemoteAsync(string repoPath, string branchName, bool keepChanges, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName))
            return (false, "Invalid repository path or branch name");

        if (!GitRefArgument.IsSafe(branchName))
            return (false, GitRefArgument.NotValidMessage(branchName));

        // git reset moves whatever is checked out. The branch name comes from the caller's stored state, which is
        // behind when the branch was switched outside GrayMoon: resetting then would move the other branch to this
        // branch's remote ref and, without keepChanges, discard its commits and files. So the checkout is read
        // first, and anything but the named branch is refused before git changes anything.
        var checkedOut = await reader.GetCurrentBranchNameAsync(repoPath, ct);
        if (string.IsNullOrWhiteSpace(checkedOut))
            return (false, $"The repository is not on a branch, so the commits of '{branchName}' cannot be undone here. Nothing was changed.");
        if (!string.Equals(checkedOut.Trim(), branchName.Trim(), StringComparison.Ordinal))
            return (false, $"The repository is on branch '{checkedOut.Trim()}', not '{branchName.Trim()}'. Sync it and try again. Nothing was changed.");

        // A branch that was never pushed has no origin ref to go back to. Its outgoing commits are counted against
        // the no-upstream compare refs, so the undo goes back to where the branch left them. Never push here:
        // pushing first would publish the very commits being undone and leave the reset with nothing to do.
        var target = $"origin/{branchName}";
        if (!await reader.RefExistsAsync(repoPath, target, ct))
        {
            var compareRefs = await reader.GetNoUpstreamCompareRefsAsync(repoPath, branchName.Trim(), ct);
            if (compareRefs is null)
                return (false, $"Git could not list the branches that '{branchName}' is compared with. Try again. Nothing was changed.");
            if (compareRefs.Count == 0)
                return (false, $"Branch '{branchName}' was never pushed and no base branch was found to undo to. Sync the repository and try again. Nothing was changed.");

            // With HEAD first, git answers the best common commits of HEAD with any of the others: of a local parent
            // branch and the one on origin, the nearer merge base.
            var compared = string.Join(", ", compareRefs);
            var (baseExit, baseOut, baseErr) = await runner.RunAsync(
                "git", ["merge-base", "--all", "--end-of-options", "HEAD", .. compareRefs], repoPath, null, ct, GitLockIntent.Read);
            var mergeBases = (baseOut ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (baseExit != 0 || mergeBases.Length == 0)
            {
                logger.LogError("Git merge-base HEAD {CompareRefs} failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", compared, repoPath, baseExit, baseErr);
                return (false, $"Branch '{branchName}' was never pushed and has no common commit with '{compared}'. To undo by hand, run 'git reset' with the commit you want in a terminal. Nothing was changed.");
            }

            // Neither of two is nearer when the branch merged both: going back to one drops commits of the other.
            if (mergeBases.Length > 1)
                return (false, $"Branch '{branchName}' was never pushed and has merged commits of its base branch from more than one line of work, so there is no single commit to undo to. To undo by hand, run 'git reset' with the commit you want in a terminal. Nothing was changed.");

            var mergeBase = mergeBases[0];

            logger.LogInformation("Remote ref origin/{BranchName} not found in {RepoPath} - undoing to merge base {MergeBase} with {CompareRefs}", branchName, repoPath, mergeBase, compared);
            target = mergeBase;
        }

        var mode = keepChanges ? "--mixed" : "--hard";
        string[] args = ["reset", mode, target];

        var sw = Stopwatch.StartNew();
        string? refusal = null;
        var (exitCode, stdout, stderr) = await runner.WithRepoWriteLockAsync(repoPath, async token =>
        {
            // The target belongs to the branch that was checked out above. A checkout in a terminal can have moved HEAD since.
            var head = await runner.RunHoldingLockAsync("git", ["branch", "--show-current"], repoPath, null, token);
            if (head.ExitCode != 0)
                return head;
            if ((head.Stdout ?? "").Trim() != branchName.Trim())
            {
                refusal = $"The repository is no longer on branch '{branchName.Trim()}'. Sync it and try again. Nothing was changed.";
                return default;
            }

            // A reset that keeps the changes touches no file, but it takes every conflict out of the index.
            if (keepChanges)
            {
                refusal = (await ConflictGuard(repoPath).GetUndoKeepingChangesRefusalAsync("UndoFailed", token))?.Message;
                return refusal is null ? await runner.RunHoldingLockAsync("git", args, repoPath, null, token) : default;
            }

            // The check and the reset get the same commit: a Workspace and its Features share the remote branches, but not this lock,
            // so a fetch in another one can move the branch in between.
            var resolved = await runner.RunHoldingLockAsync("git", ["rev-parse", "--verify", $"{target}^{{commit}}"], repoPath, null, token);
            if (resolved.ExitCode != 0)
                return resolved;
            var commit = (resolved.Stdout ?? "").Trim();
            refusal = await LinkGuard(repoPath).GetUndoRefusalAsync(commit, token);
            return refusal is null ? await runner.RunHoldingLockAsync("git", ["reset", mode, commit], repoPath, null, token) : default;
        }, ct);
        sw.Stop();
        if (refusal is not null)
        {
            logger.LogWarning("Git reset {Mode} {Target} refused for {RepoPath}. {Refusal}", mode, target, repoPath, refusal);
            return (false, refusal);
        }

        if (exitCode != 0)
        {
            var combined = CombineOutput(stdout, stderr) ?? "";
            logger.LogError("Git reset failed in {ElapsedMs}ms for {RepoPath}. Args={Args}, ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}",
                sw.ElapsedMilliseconds, repoPath, string.Join(' ', args), exitCode, stdout, stderr);
            return (false, combined);
        }

        logger.LogInformation("Git reset {Mode} {Target} completed in {ElapsedMs}ms for {RepoPath}", mode, target, sw.ElapsedMilliseconds, repoPath);
        return (true, null);
    }

    public async Task<GitCloneResult> CloneIntoAsync(string targetDir, string cloneUrl, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
            throw new ArgumentException("Target directory is required.", nameof(targetDir));
        if (string.IsNullOrWhiteSpace(cloneUrl))
            throw new ArgumentException("Clone URL is required.", nameof(cloneUrl));

        if (!Directory.Exists(targetDir))
            Directory.CreateDirectory(targetDir);

        string[] args = ["clone", .. CloneLongPathsOption, "--progress", "--", cloneUrl, "."];

        if (Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            logger.LogError("Git clone of {Url} refused: destination {Dir} is not empty.", cloneUrl, targetDir);
            return GitCloneResult.FromFailure(new GitRemoteFailure(128, GitRemoteFailureKind.Unknown,
                $"Cannot clone: the folder '{targetDir}' is not empty.", null, null, null));
        }

        // The folder was empty (or created here), so anything in it after a failed attempt is a partial clone.
        void DiscardPartialClone() => DeletePartialClone(targetDir, deleteRoot: false);

        var sw = Stopwatch.StartNew();
        var run = await runner.RunRemoteAsync(GitRemoteOperation.Clone, args, targetDir, bearerToken, ct, DiscardPartialClone);
        sw.Stop();
        if (run.ExitCode != 0)
        {
            DiscardPartialClone();
            var failure = GitHubSsoAuthorization.Describe(run.ExitCode, run.Stdout, run.Stderr, run.AuthorizationUrl);
            LogIfAuthFailure("clone", targetDir, run.Stdout, run.Stderr);
            logger.LogError("Git clone into {Dir} failed after retries in {ElapsedMs}ms. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", targetDir, sw.ElapsedMilliseconds, run.ExitCode, run.Stdout, run.Stderr);
            return GitCloneResult.FromFailure(failure);
        }
        logger.LogInformation("Git clone completed in {ElapsedMs}ms: {Url} -> {Dir}", sw.ElapsedMilliseconds, cloneUrl, targetDir);
        return GitCloneResult.Succeeded(run.ExitCode);
    }

    public async Task<(bool Success, string? Error)> InitAsync(string repoPath, CancellationToken ct)
    {
        var (exitCode, stdout, stderr) = await runner.RunAsync("git", "init", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git init failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return (false, BuildProcessError(stderr, stdout, $"Git init failed (exit code {exitCode})"));
        }
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> AddRemoteAsync(string repoPath, string name, string url, CancellationToken ct)
    {
        var (exitCode, stdout, stderr) = await runner.RunAsync("git", ["remote", "add", "--", name, url], repoPath, null, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git remote add failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return (false, BuildProcessError(stderr, stdout, $"Git remote add failed (exit code {exitCode})"));
        }
        return (true, null);
    }

    public async Task<string?> GetRemoteDefaultBranchAsync(string repoPath, string? bearerToken, CancellationToken ct)
    {
        const string headRefPrefix = "ref: refs/heads/";
        var (exitCode, stdout, stderr) = await runner.RunRemoteAsync(GitRemoteOperation.LsRemote, "ls-remote --symref origin HEAD", repoPath, bearerToken, ct);
        if (exitCode != 0)
        {
            LogIfAuthFailure("ls-remote --symref", repoPath, stdout, stderr);
            logger.LogWarning("Git ls-remote --symref failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return null;
        }

        foreach (var line in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(headRefPrefix, StringComparison.Ordinal))
                continue;
            var name = line[headRefPrefix.Length..].Split('\t', ' ')[0];
            if (name.Length > 0)
                return name;
        }
        return null;
    }

    /// <summary>How long a repository is left alone after a repair attempt that did not repair it.</summary>
    private static readonly long OriginHeadRepairRetryMs = (long)TimeSpan.FromMinutes(15).TotalMilliseconds;

    /// <summary>Last unsuccessful repair attempt per repository path (<see cref="Environment.TickCount64"/>).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _originHeadRepairAttempts = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> RepairOriginHeadAsync(string repoPath, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return false;

        // A repository whose remote cannot answer (an empty remote, a HEAD pointing at an unborn branch, a branch
        // that was not fetched) would otherwise cost a network round trip on every sync. The attempt is recorded
        // before the question is asked, so a hang or a failure is not retried until the interval has passed.
        var key = Path.GetFullPath(repoPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var now = Environment.TickCount64;
        if (_originHeadRepairAttempts.TryGetValue(key, out var last) && now - last < OriginHeadRepairRetryMs)
        {
            logger.LogDebug("Skipping origin/HEAD repair for {RepoPath}: tried {AgoMs}ms ago without success", repoPath, now - last);
            return false;
        }

        _originHeadRepairAttempts[key] = now;

        try
        {
            var branch = await GetRemoteDefaultBranchAsync(repoPath, bearerToken, ct);
            if (string.IsNullOrWhiteSpace(branch) || !OriginDefaultRef.IsPlainRefName(branch))
            {
                logger.LogDebug("Remote of {RepoPath} did not name a default branch; origin/HEAD left as it is", repoPath);
                return false;
            }

            // Explicit name, so no second network call. set-head refuses a branch that has no remote-tracking
            // ref here (not fetched), which is exactly the case where repointing would only trade one dangling
            // pointer for another.
            var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"remote set-head origin {branch}", repoPath, ct);
            if (exitCode != 0)
            {
                logger.LogDebug("git remote set-head origin {Branch} did not apply for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", branch, repoPath, exitCode, stdout, stderr);
                return false;
            }

            _originHeadRepairAttempts.TryRemove(key, out _);
            logger.LogInformation("Repointed origin/HEAD to origin/{Branch} for {RepoPath}: the remote's default branch had changed", branch, repoPath);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Repairing a pointer is never a reason to fail a sync.
            logger.LogWarning(ex, "Could not repair origin/HEAD for {RepoPath}", repoPath);
            return false;
        }
    }

    public async Task<(bool Success, bool RefusedByGit, string? Error)> CheckoutTrackingAsync(string repoPath, string branch, CancellationToken ct)
    {
        if (!GitRefArgument.IsSafe(branch))
            return (false, false, GitRefArgument.NotValidMessage(branch));

        // By default git replaces a file that is ignored without a word; an ignored file is still a file of the person.
        var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"checkout --no-overwrite-ignore -b \"{branch}\" --track \"origin/{branch}\"", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git checkout --track failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return (false, exitCode == 1, BuildProcessError(stderr, stdout, $"Git checkout failed (exit code {exitCode})"));
        }

        return (true, false, null);
    }

    public async Task<KeepFilesCheckoutResult> CheckoutTrackingKeepingFilesAsync(string repoPath, string branch, CancellationToken ct)
    {
        if (!OriginDefaultRef.IsPlainRefName(branch))
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.InvalidBranchName);

        // The steps below set the branch and empty the index, so there must be nothing in either that could be lost.
        // This is checked here and not only by the caller: it is the one place that moves a branch without a checkout.
        var head = await reader.ReadHeadCommitAsync(repoPath, ct);
        if (head.Kind != CommitReadKind.None)
            return KeepFilesCheckoutResult.Failed(head.Kind == CommitReadKind.Commit ? KeepFilesCheckoutFailure.HasCommits : KeepFilesCheckoutFailure.HeadNotReadable);
        var staged = await reader.GetIndexedFilesAsync(repoPath, ct);
        if (staged is null)
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.StagedFilesNotReadable);
        if (staged.Count > 0)
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.HasStagedFiles, staged);

        var origin = await reader.RevParseAsync(repoPath, $"refs/remotes/origin/{branch}", ct);
        if (!GitRefArgument.IsFullCommitId(origin))
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.OriginBranchNotReadable);
        var existing = await reader.ReadLocalBranchCommitAsync(repoPath, branch, ct);
        if (existing.Kind == CommitReadKind.NotReadable)
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.BranchNotReadable);
        if (existing.Kind == CommitReadKind.Commit && !string.Equals(existing.Sha, origin, StringComparison.Ordinal))
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.BranchAtAnotherCommit);

        // Git compares the old value in the same step as it writes. Empty means "must not exist"; a branch that is already
        // at the commit of origin (an attach that stopped halfway) is written with the value it has.
        var expected = existing.Kind == CommitReadKind.Commit ? origin! : "";

        // From here a cancel would leave the repository half checked out, so the steps run to their end. Each one keeps
        // the time limit of the runner.
        ct = CancellationToken.None;

        // The branch and the index are set without touching the working tree, so a file that is already there
        // is never overwritten. Each step is plumbing with its own argument list.
        // The first step writes the empty index as it is: it fails on an index.lock that a stopped git left behind. Found
        // only at the reset, the branch would be set already and every file would show as deleted.
        string[][] steps =
        [
            ["read-tree", "--empty"],
            ["update-ref", $"refs/heads/{branch}", origin!, expected],
            ["symbolic-ref", "HEAD", $"refs/heads/{branch}"],
            ["branch", $"--set-upstream-to=origin/{branch}", branch],
            ["reset", "-q"],
        ];
        foreach (var step in steps)
        {
            var (exitCode, stdout, stderr) = await runner.RunAsync("git", step, repoPath, null, ct);
            if (exitCode != 0)
            {
                logger.LogError("Git {Step} failed while keeping existing files for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", step[0], repoPath, exitCode, stdout, stderr);
                return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.GitFailed, gitMessage: BuildProcessError(stderr, stdout, $"Git {step[0]} failed (exit code {exitCode})"));
            }
        }

        // Without -f this writes only the files that are missing; it reports each existing file, so its exit
        // code is not the answer. The check below is.
        await runner.RunAsync("git", ["checkout-index", "-a"], repoPath, null, ct);

        var missing = await runner.RunAsync("git", ["ls-files", "--deleted"], repoPath, null, ct);
        if (missing.ExitCode != 0 || !string.IsNullOrWhiteSpace(missing.Stdout))
        {
            logger.LogError("Git checkout-index left files missing for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, missing.ExitCode, missing.Stdout, missing.Stderr);
            return KeepFilesCheckoutResult.Failed(KeepFilesCheckoutFailure.GitFailed, gitMessage: BuildProcessError(missing.Stderr, null, "Some files of the repository could not be written to the folder."));
        }

        var modified = await runner.RunAsync("git", ["-c", "core.quotepath=false", "ls-files", "--modified"], repoPath, null, ct);
        var kept = modified.ExitCode == 0
            ? (modified.Stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        logger.LogInformation("Checked out {Branch} in {RepoPath} keeping {KeptCount} existing file(s) that differ from the repository", branch, repoPath, kept.Length);
        return KeepFilesCheckoutResult.Done(kept);
    }

    public async Task<(bool Success, string? Error)> SetUnbornHeadAsync(string repoPath, string branch, CancellationToken ct)
    {
        if (!GitRefArgument.IsSafe(branch))
            return (false, GitRefArgument.NotValidMessage(branch));

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", $"symbolic-ref HEAD \"refs/heads/{branch}\"", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git symbolic-ref failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return (false, BuildProcessError(stderr, stdout, $"Git symbolic-ref failed (exit code {exitCode})"));
        }
        return (true, null);
    }

    // Sync hooks have one owner, GitSyncHooks; these two members only forward to it.
    private readonly GitSyncHooks _syncHooks = new(options.Value.ListenPort, logger, runner, access);

    public Task WriteSyncHooksAsync(string repoPath, int workspaceId, int repositoryId, CancellationToken ct) =>
        _syncHooks.InstallAsync(repoPath, workspaceId, repositoryId, ct);

    public Task<SyncHookRemovalTarget> ResolveSyncHookRemovalAsync(string repoPath, CancellationToken ct) =>
        _syncHooks.ResolveRemovalTargetAsync(repoPath, ct);

    public SyncHookRemovalResult RemoveSyncHooks(SyncHookRemovalTarget target) => _syncHooks.Remove(target);
    // Remote authentication lives in GitRemoteAuth + GitProcessRunner.RunRemoteAsync: every clone, fetch, pull,
    // push and ls-remote goes through RunRemoteAsync, which takes the connector token explicitly and applies it
    // (environment transport on git 2.31+, command-line fallback otherwise). Do not run those git subcommands
    // through runner.RunAsync directly. A missing/expired token still fails fast (GIT_TERMINAL_PROMPT=0,
    // GCM_INTERACTIVE=never) and the error is prefixed with GitRemoteAuth.AuthFailureHint.

    private void LogIfAuthFailure(string operation, string path, string? stdout, string? stderr)
    {
        var output = CombineOutput(stdout, stderr);
        if (GitHubSsoAuthorization.IsSsoRequired(output))
        {
            logger.LogWarning("Git {Operation} requires GitHub SSO reauthorization for {Path}.", operation, path);
            return;
        }

        if (GitRemoteAuth.IsAuthFailure(output))
            logger.LogWarning("Git {Operation} failed authentication for {Path}. {Hint}", operation, path, GitRemoteAuth.AuthFailureHint);
    }


    private static bool ShouldAttemptDotNetToolRestore(string fileName, string? stderr, string? stdout)
    {
        if (!string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
            return false;
        var output = string.Concat(stderr ?? string.Empty, "\n", stdout ?? string.Empty);
        if (string.IsNullOrWhiteSpace(output))
            return false;
        return output.Contains("could not execute because the specified command or file was not found", StringComparison.OrdinalIgnoreCase)
            || output.Contains("dotnet-gitversion does not exist", StringComparison.OrdinalIgnoreCase)
            || output.Contains("no executable found matching command", StringComparison.OrdinalIgnoreCase)
            || output.Contains("is not recognized as an internal or external command", StringComparison.OrdinalIgnoreCase)
            || output.Contains("run 'dotnet tool restore'", StringComparison.OrdinalIgnoreCase)
            || output.Contains("run \"dotnet tool restore\"", StringComparison.OrdinalIgnoreCase);
    }

    private static string EmptyHooksPath =>
        _emptyHooksPath ??= CreateEmptyHooksPath();

    private static string CreateEmptyHooksPath()
    {
        var path = Path.Combine(Path.GetTempPath(), "GrayMoon-empty-hooks");
        Directory.CreateDirectory(path);
        return path.Replace('\\', '/');
    }

    private static string GetHooksConfigPrefix(bool skipHooks)
    {
        if (!skipHooks)
            return string.Empty;
        var escaped = EmptyHooksPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"-c core.hooksPath=\"{escaped}\" ";
    }

    private static List<string> GetHooksConfigArgs(bool skipHooks)
    {
        if (!skipHooks)
            return [];
        return ["-c", $"core.hooksPath={EmptyHooksPath}"];
    }

    /// <summary>The caller holds the write lock of the repository.</summary>
    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunPathspecOperationHoldingLockAsync(
        string repoPath,
        IReadOnlyList<string> commandPrefix,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var stdinBytes = GitPathspecStdinWriter.BuildNulDelimitedUtf8(paths);
        var args = commandPrefix.Concat(["--pathspec-from-file=-", "--pathspec-file-nul"]).ToArray();
        var result = await runner.RunHoldingLockAsync("git", args, repoPath, stdinBytes, cancellationToken);
        if (result.ExitCode == 0)
            return result;

        if (!IsUnknownOptionError(result.Stderr, result.Stdout))
            return result;

        return await RunBoundedPathspecBatchesHoldingLockAsync(repoPath, commandPrefix, paths, cancellationToken);
    }

    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunBoundedPathspecBatchesHoldingLockAsync(
        string repoPath,
        IReadOnlyList<string> commandPrefix,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var batches = GitPathspecStdinWriter.BuildBoundedBatches(paths);
        for (var i = 0; i < batches.Count; i++)
        {
            var args = commandPrefix.Concat(["--"]).Concat(batches[i]).ToArray();
            var result = await runner.RunHoldingLockAsync("git", args, repoPath, null, cancellationToken);
            if (result.ExitCode != 0)
            {
                var error = $"Batch {i + 1} of {batches.Count} failed: {(result.Stderr ?? result.Stdout ?? "git failed").Trim()}";
                return (result.ExitCode, result.Stdout, error);
            }
        }

        return (0, null, null);
    }

    private static bool IsUnknownOptionError(string? stderr, string? stdout)
    {
        var text = (stderr ?? string.Empty) + " " + (stdout ?? string.Empty);
        return text.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unrecognized argument", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> IsAncestorAsync(string repoPath, string ancestor, string descendant, CancellationToken ct)
    {
        var (exit, _, _) = await runner.RunAsync("git", $"merge-base --is-ancestor {ancestor} {descendant}", repoPath, ct);
        return exit == 0;
    }

    /// <summary>True only when ls-remote succeeded and origin has no such branch; any failure returns false so the normal delete path decides.</summary>
    private async Task<bool> IsRemoteBranchAbsentAsync(string repoPath, string name, string? bearerToken, CancellationToken ct)
    {
        var (exit, stdout, _) = await runner.RunRemoteAsync(GitRemoteOperation.LsRemote, $"ls-remote --heads origin refs/heads/{name}", repoPath, bearerToken, ct);
        return exit == 0 && string.IsNullOrWhiteSpace(stdout);
    }

    private static bool IsRemoteBranchAlreadyDeleted(string output)
        => output.Contains("remote ref does not exist", StringComparison.OrdinalIgnoreCase)
        || (output.Contains("unable to delete", StringComparison.OrdinalIgnoreCase)
            && output.Contains("does not exist", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when git refused a force-with-lease push because the remote tip moved (D4).</summary>
    private static bool IsForceWithLeaseRejected(string output)
        => output.Contains("stale info", StringComparison.OrdinalIgnoreCase)
        || output.Contains("rejected", StringComparison.OrdinalIgnoreCase)
            && output.Contains("force-with-lease", StringComparison.OrdinalIgnoreCase)
        || (output.Contains("failed to push some refs", StringComparison.OrdinalIgnoreCase)
            && (output.Contains("force-with-lease", StringComparison.OrdinalIgnoreCase)
                || output.Contains("but expected", StringComparison.OrdinalIgnoreCase)));
}
