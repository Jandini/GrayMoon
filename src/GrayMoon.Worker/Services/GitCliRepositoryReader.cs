using GrayMoon.Worker.Models;
using System.Diagnostics;
using System.Text.RegularExpressions;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Git CLI implementation of <see cref="IGitRepositoryReader"/>: local, read-only repository inspection through
/// <c>git.exe</c> on the read lane (see <c>RunGitReadAsync</c>). Holds the consolidated, process-reduced queries
/// (ref snapshot, commit-count probes, local-ref default-branch resolution) exactly as they were in
/// <see cref="GitService"/>. Never mutates repository state and never contacts a remote.
/// </summary>
public sealed partial class GitCliRepositoryReader(GitProcessRunner runner, ILogger<GitCliRepositoryReader> logger, IRepositoryAccess? access = null) : IGitRepositoryReader
{
    [GeneratedRegex(@"ahead (\d+)")]
    private static partial Regex TrackAheadRegex { get; }
    [GeneratedRegex(@"behind (\d+)")]
    private static partial Regex TrackBehindRegex { get; }

    /// <summary>
    /// Every read goes through the read lane: no per-repository write lock, and <c>--no-optional-locks</c> in front
    /// of the subcommand so git never attempts an opportunistic index refresh that could collide with a concurrent
    /// writer's <c>index.lock</c>. This is a CLI implementation detail and is not part of <see cref="IGitRepositoryReader"/>.
    /// </summary>
    private Task<(int ExitCode, string? Stdout, string? Stderr)> RunGitReadAsync(
        string arguments,
        string repoPath,
        CancellationToken ct,
        bool? streamStderrAsStdout = null,
        bool? mirrorFailureOutputAsStderr = null)
        => runner.RunAsync(
            "git",
            "--no-optional-locks " + arguments,
            repoPath,
            ct,
            streamStderrAsStdout,
            mirrorFailureOutputAsStderr,
            GitLockIntent.Read);

    /// <summary>
    /// The read lane for a command that carries a ref, branch or revision name. The name is its own argument (never
    /// part of a command line string), so quotes or spaces in it cannot become further arguments, and callers put
    /// <c>--end-of-options</c> in front of it so a name that starts with <c>-</c> is not read as an option.
    /// </summary>
    private Task<(int ExitCode, string? Stdout, string? Stderr)> RunGitReadAsync(
        IReadOnlyList<string> arguments,
        string repoPath,
        CancellationToken ct,
        bool? streamStderrAsStdout = null,
        bool? mirrorFailureOutputAsStderr = null)
        => runner.RunAsync(
            "git",
            ["--no-optional-locks", .. arguments],
            repoPath,
            null,
            ct,
            GitLockIntent.Read,
            streamStderrAsStdout,
            mirrorFailureOutputAsStderr);

    public async Task<string?> GetCurrentBranchNameAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        var (exitCode, stdout, _) = await RunGitReadAsync("branch --show-current", repoPath, ct);
        if (exitCode != 0)
            return null;

        var name = (stdout ?? "").Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public async Task<string?> GetHeadCommitAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        var (exitCode, stdout, _) = await runner.RunAsync("git", ["rev-parse", "HEAD"], repoPath, null, ct);
        if (exitCode != 0)
            return null;

        var sha = (stdout ?? "").Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    public async Task<CommitRead> ReadHeadCommitAsync(string repoPath, CancellationToken ct)
    {
        var read = await ReadRevisionAsync(repoPath, "HEAD", ct);
        if (read.Kind != CommitReadKind.None)
            return read;

        // A damaged ref file also answers "there is nothing" above, but then git cannot say which branch HEAD is on.
        var (exitCode, stdout, _) = await RunGitReadAsync(["symbolic-ref", "-q", "HEAD"], repoPath, ct);
        var branchRef = (stdout ?? "").Trim();
        return exitCode == 0 && branchRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? await NoneUnlessItHadCommitsAsync(repoPath, branchRef, ct)
            : new CommitRead(CommitReadKind.NotReadable);
    }

    public async Task<CommitRead> ReadLocalBranchCommitAsync(string repoPath, string branch, CancellationToken ct)
    {
        if (!GitRefArgument.IsSafe(branch))
            return new CommitRead(CommitReadKind.NotReadable);

        var branchRef = $"refs/heads/{branch}";
        var read = await ReadRevisionAsync(repoPath, branchRef, ct);
        return read.Kind == CommitReadKind.None ? await NoneUnlessItHadCommitsAsync(repoPath, branchRef, ct) : read;
    }

    public async Task<CommitRead> ReadCommitAsync(string repoPath, string sha, CancellationToken ct) =>
        GitRefArgument.IsFullCommitId(sha) ? await ReadRevisionAsync(repoPath, sha, ct) : new CommitRead(CommitReadKind.NotReadable);

    private async Task<CommitRead> ReadRevisionAsync(string repoPath, string revision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return new CommitRead(CommitReadKind.NotReadable);

        // ^{commit} makes git open the commit: without it git prints the id of a commit that is missing.
        var (exitCode, stdout, stderr) = await RunGitReadAsync(["rev-parse", "--verify", "--quiet", $"{revision}^{{commit}}"], repoPath, ct);
        var sha = (stdout ?? "").Trim();
        if (exitCode == 0 && GitRefArgument.IsFullCommitId(sha))
            return new CommitRead(CommitReadKind.Commit, sha);

        // Exactly 1 is git's "not there"; a timeout is -1 and an unusable repository 128. The second read tells a ref
        // that is not there from a ref whose commit is missing.
        if (exitCode != 1)
            return new CommitRead(CommitReadKind.NotReadable, Error: string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim());
        var (refExit, _, _) = await RunGitReadAsync(["rev-parse", "--verify", "--quiet", revision], repoPath, ct);
        return new CommitRead(refExit == 1 ? CommitReadKind.None : CommitReadKind.NotReadable);
    }

    /// <summary>
    /// A branch whose ref file is gone answers like one that never had a commit. Its reflog is what is left of it, so
    /// only git's plain "there is no reflog" (exit 1) proves that nothing was lost.
    /// </summary>
    private async Task<CommitRead> NoneUnlessItHadCommitsAsync(string repoPath, string branchRef, CancellationToken ct)
    {
        var (exitCode, _, _) = await RunGitReadAsync(["reflog", "exists", branchRef], repoPath, ct);
        return new CommitRead(exitCode == 1 ? CommitReadKind.None : CommitReadKind.NotReadable);
    }

    public async Task<IReadOnlyList<string>?> GetIndexedFilesAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        var (exitCode, stdout, _) = await RunGitReadAsync(["ls-files", "--cached", "-z"], repoPath, ct);
        return exitCode == 0 ? (stdout ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries) : null;
    }

    public async Task<HeadState> GetHeadStateAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return HeadState.None;

        // Prints the commit, then "refs/heads/<branch>" on a branch or "HEAD" when detached. Fails when unborn.
        var (exitCode, stdout, _) = await RunGitReadAsync("rev-parse HEAD --symbolic-full-name HEAD", repoPath, ct);
        if (exitCode != 0)
            return HeadState.None;

        var lines = (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != 2)
            return HeadState.None;

        const string headsPrefix = "refs/heads/";
        if (lines[1].StartsWith(headsPrefix, StringComparison.Ordinal))
            return new HeadState(lines[0], lines[1][headsPrefix.Length..], null);

        var (descExit, described, _) = await RunGitReadAsync("describe --tags --exact-match", repoPath, ct);
        var tag = descExit == 0 ? (described ?? "").Trim() : "";
        return new HeadState(lines[0], null, tag.Length == 0 ? null : tag);
    }

    public async Task<IReadOnlyList<string>> FindBranchCollisionsAsync(string repoPath, string branchName, CancellationToken ct)
        => (await ReadFeatureStartRefsAsync(repoPath, branchName, currentBranch: null, ct)).Collisions;

    public async Task<FeatureStartRefs> ReadFeatureStartRefsAsync(string repoPath, string newBranch, string? currentBranch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(newBranch))
            return FeatureStartRefs.None;

        var name = newBranch.Trim();
        var trackingRef = string.IsNullOrWhiteSpace(currentBranch) ? null : $"refs/remotes/origin/{currentBranch.Trim()}";
        List<string> arguments = ["for-each-ref", "--format=%(refname)%09%(refname:short)", $"refs/heads/{name}", $"refs/remotes/*/{name}"];
        if (trackingRef is not null)
            arguments.Add(trackingRef);
        var (exitCode, stdout, _) = await runner.RunAsync("git", arguments, repoPath, null, ct);
        if (exitCode != 0)
            return FeatureStartRefs.None;

        // A pattern also lists the refs below its name ("origin/team" lists "origin/team/login"), and git lists a ref once
        // whichever patterns it matches. What only the current branch's pattern asked for is not a collision.
        static bool IsAtOrBelow(string refName, string pattern) =>
            refName.StartsWith(pattern, StringComparison.Ordinal) && (refName.Length == pattern.Length || refName[pattern.Length] == '/');

        var collisions = new List<string>();
        var tracked = false;
        foreach (var line in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('\t');
            if (fields.Length != 2)
                continue;
            tracked |= string.Equals(fields[0], trackingRef, StringComparison.Ordinal);
            if (trackingRef is null || !IsAtOrBelow(fields[0], trackingRef) || IsAtOrBelow(fields[0], $"refs/remotes/origin/{name}"))
                collisions.Add(fields[1]);
        }

        // Git cannot hold "team" and "team/login" as local branches at once, so an existing local branch named like a
        // folder-path prefix of the new name blocks it too. The pattern above only finds names below the new one.
        var segments = name.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var length = 1; length < segments.Length; length++)
        {
            var ancestor = string.Join('/', segments.Take(length));
            var (ancestorExit, ancestorOut, _) = await runner.RunAsync(
                "git",
                ["for-each-ref", "--format=%(refname)", $"refs/heads/{ancestor}"],
                repoPath,
                null,
                ct);
            if (ancestorExit != 0)
                continue;

            var exact = (ancestorOut ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(r => string.Equals(r, $"refs/heads/{ancestor}", StringComparison.Ordinal));
            if (exact && !collisions.Contains(ancestor, StringComparer.Ordinal))
                collisions.Add(ancestor);
        }

        return new FeatureStartRefs(collisions, tracked);
    }

    public async Task<int?> CountCommitsNotOnOriginAsync(string repoPath, string sha, CancellationToken ct, string? exceptBranch = null)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(sha))
            return null;

        // --end-of-options would also end --not and --remotes, so the commit id itself is checked by the caller.
        string[] origin = exceptBranch is null
            ? ["--remotes=origin"]
            : [$"--exclude=refs/remotes/origin/{exceptBranch}", "--glob=refs/remotes/origin"];
        var (exitCode, stdout, stderr) = await RunGitReadAsync(
            ["rev-list", "--count", sha.Trim(), "--not", .. origin], repoPath, ct);
        if (exitCode == 0 && int.TryParse((stdout ?? "").Trim(), out var count))
            return count;

        logger.LogError("Git rev-list against origin failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, exitCode, stderr);
        return null;
    }

    public async Task<int?> CountCommitsNotOnRefAsync(string repoPath, string sha, string refName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        var (exitCode, stdout, stderr) = await RunGitReadAsync(ParentBranchRefs.CountArguments(sha, [refName]), repoPath, ct);
        if (exitCode == 0 && int.TryParse((stdout ?? "").Trim(), out var count))
            return count;

        logger.LogError("Git rev-list against {RefName} failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", refName, repoPath, exitCode, stderr);
        return null;
    }

    public async Task<string?> RevParseAsync(string repoPath, string rev, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(rev))
            return null;

        var (exitCode, stdout, _) = await runner.RunAsync("git", ["rev-parse", rev.Trim()], repoPath, null, ct);
        if (exitCode != 0)
            return null;

        var sha = (stdout ?? "").Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    public async Task<string?> GetRemoteOriginUrlAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        // In-process read of the raw effective value (the same one "git config --get" prints: no url.*.insteadOf
        // expansion). Native git remains the fallback where libgit2 cannot be shown to agree; see LibGit2SharpConfigReader.
        var inProcess = LibGit2SharpConfigReader.TryGetString(repoPath, "remote.origin.url", access, ct);
        if (inProcess.Handled)
        {
            if (inProcess.Value is null)
                logger.LogDebug("No remote.origin.url is configured for {RepoPath}.", repoPath);
            return inProcess.Value?.Trim();
        }

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", "config --get remote.origin.url", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogError("Git config remote.origin.url failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return null;
        }

        return (stdout ?? "").Trim();
    }

    public async Task<(int? Outgoing, int? Incoming, bool HasUpstream)> GetCommitCountsAsync(string repoPath, string branchName, string? defaultBranchOriginRef, CancellationToken ct, bool skipUpstreamCheck = false)
    {
        var probe = await ProbeCommitCountsAsync(repoPath, branchName, defaultBranchOriginRef, ct, skipUpstreamCheck);
        return (probe.Outgoing, probe.Incoming, probe.HasUpstream);
    }

    public async Task<IReadOnlyList<string>?> GetNoUpstreamCompareRefsAsync(string repoPath, string branchName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return [];

        return await ResolveNoUpstreamCompareRefsAsync(repoPath, null, await GetParentBranchRefsAsync(repoPath, branchName, ct), ct);
    }

    public async Task<IReadOnlyList<string>?> GetParentBranchRefsAsync(string repoPath, string? branchName, CancellationToken ct)
        => await FindExistingRefsAsync(repoPath, ParentBranchRefs.Candidates(await GetDivergenceBaseBranchAsync(repoPath, ct), branchName), ct);

    public async Task<CommitCountsProbeResult> ProbeCommitCountsAsync(string repoPath, string branchName, string? defaultBranchOriginRef, CancellationToken ct, bool skipUpstreamCheck = false)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath) || string.IsNullOrWhiteSpace(branchName))
            return CommitCountsProbeResult.Unknown;

        var sw = Stopwatch.StartNew();

        // Whether the branch has a configured upstream is only knowable when we actually ask git for it.
        var upstreamProbed = !skipUpstreamCheck;

        // The divergence base is a file read. It is looked up first because every path without a usable upstream
        // needs the refs of that branch, and they ride along in the one listing below instead of costing their own
        // existence probes.
        var parentCandidates = ParentBranchRefs.Candidates(await GetDivergenceBaseBranchAsync(repoPath, ct), branchName);

        BranchTracking? tracking = skipUpstreamCheck
            ? null
            : await ReadBranchTrackingAsync(repoPath, branchName, parentCandidates, ct);
        var upstreamRef = tracking?.Upstream;
        if (string.IsNullOrWhiteSpace(upstreamRef))
        {
            var parentRefs = tracking?.ParentRefs ?? await FindExistingRefsAsync(repoPath, parentCandidates, ct);
            var compareRefs = await ResolveNoUpstreamCompareRefsAsync(repoPath, defaultBranchOriginRef, parentRefs, ct);
            return await CountAheadOfCompareRefsAsync(repoPath, branchName, compareRefs, upstreamProbed, sw, "no upstream", ct);
        }

        var originBranch = upstreamRef!;

        // The listing already said whether the upstream still exists ("gone" when its remote-tracking ref was
        // pruned or never fetched), so there is no separate existence probe.
        if (tracking!.UpstreamGone)
        {
            var parentRefs = tracking.ParentRefs ?? await FindExistingRefsAsync(repoPath, parentCandidates, ct);
            var compareRefs = await ResolveNoUpstreamCompareRefsAsync(repoPath, defaultBranchOriginRef, parentRefs, ct);
            if (compareRefs is { Count: 0 })
            {
                logger.LogDebug("Configured upstream for {Branch}, but remote {OriginBranch} not found and no compare ref for {RepoPath}, skipping commit counts", branchName, originBranch, repoPath);
                return new CommitCountsProbeResult(null, null, false, CountsProbed: false, UpstreamProbed: upstreamProbed);
            }

            return await CountAheadOfCompareRefsAsync(repoPath, branchName, compareRefs, upstreamProbed, sw, "missing remote upstream", ct);
        }

        // The checked-out branch: its ahead/behind against its upstream is what the rev-list below prints for
        // "<upstream>...HEAD", and the listing carries it already. Only when HEAD really is this branch - for any
        // other branch (a version provider can report a name that is not checked out, HEAD can be broken
        // mid-checkout) the counts have to be taken against HEAD, so those fall through to the rev-list.
        if (tracking.IsHead && tracking.CountsKnown)
        {
            sw.Stop();
            logger.LogDebug("GetCommitCounts completed in {ElapsedMs}ms for {RepoPath} (up{Outgoing} dn{Incoming}, from branch listing)", sw.ElapsedMilliseconds, repoPath, tracking.Ahead, tracking.Behind);
            return new CommitCountsProbeResult(tracking.Ahead, tracking.Behind, true, CountsProbed: true, UpstreamProbed: upstreamProbed);
        }

        // Single atomic call: left=incoming (in originBranch not HEAD), right=outgoing (in HEAD not originBranch).
        // originBranch is known to exist, but HEAD can still be unborn (no commits yet) right
        // after a checkout - an expected, already-handled miss here (falls back to unknown counts below),
        // not a real command failure, so it must not be mirrored to the overlay as a red stderr line.
        var (exitLR, stdoutLR, stderrLR) = await RunGitReadAsync(
            ["rev-list", "--left-right", "--count", "--end-of-options", $"{originBranch}...HEAD"],
            repoPath,
            ct,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitLR != 0)
        {
            logger.LogWarning("Git rev-list --left-right (commit counts) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitLR, stdoutLR, stderrLR);
            return new CommitCountsProbeResult(null, null, true, CountsProbed: false, UpstreamProbed: upstreamProbed);
        }

        var parts = (stdoutLR ?? "").Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
        var inVal = parts.Length >= 1 && int.TryParse(parts[0], out var ic) ? ic : (int?)null;
        var outVal = parts.Length >= 2 && int.TryParse(parts[1], out var oc) ? oc : (int?)null;
        sw.Stop();
        logger.LogDebug("GetCommitCounts completed in {ElapsedMs}ms for {RepoPath} (up{Outgoing} dn{Incoming})", sw.ElapsedMilliseconds, repoPath, outVal, inVal);
        return new CommitCountsProbeResult(outVal, inVal, true, CountsProbed: true, UpstreamProbed: upstreamProbed);
    }

    public async Task<(int? DefaultBehind, int? DefaultAhead, string? DefaultBranchName)> GetCommitCountsVsDefaultAsync(string repoPath, string? defaultBranchOriginRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return (null, null, null);

        var defaultBranch = defaultBranchOriginRef ?? await GetDefaultBranchAsync(repoPath, ct);
        if (defaultBranch == null)
        {
            logger.LogDebug("GetCommitCountsVsDefault: no default branch for {RepoPath}", repoPath);
            return (null, null, null);
        }

        var sw = Stopwatch.StartNew();

        // Single call: --left-right gives both counts atomically; left=behind (in defaultBranch not HEAD), right=ahead (in HEAD not defaultBranch).
        // defaultBranch may be stale (resolved earlier, or not yet fetched) and simply not exist locally -
        // that is an expected, already-handled miss here, not a real command failure, so it must not be
        // mirrored to the overlay as a red stderr line (see RefExistsAsync for the same policy).
        var (exitCode, stdout, stderr) = await RunGitReadAsync(
            ["rev-list", "--left-right", "--count", "--end-of-options", $"{defaultBranch}...HEAD"],
            repoPath,
            ct,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitCode != 0)
        {
            logger.LogDebug("GetCommitCountsVsDefault failed for {RepoPath}. ExitCode={ExitCode}", repoPath, exitCode);
            return (null, null, null);
        }

        var parts = (stdout ?? "").Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
        var behind = parts.Length >= 1 && int.TryParse(parts[0], out var b) ? b : (int?)null;
        var ahead = parts.Length >= 2 && int.TryParse(parts[1], out var a) ? a : (int?)null;
        var defaultBranchName = defaultBranch.StartsWith("origin/") ? defaultBranch.Substring("origin/".Length) : defaultBranch;
        sw.Stop();
        logger.LogDebug("GetCommitCountsVsDefault completed in {ElapsedMs}ms for {RepoPath}: behind={Behind}, ahead={Ahead}", sw.ElapsedMilliseconds, repoPath, behind, ahead);
        return (behind, ahead, defaultBranchName);
    }

    public async Task<IReadOnlyList<string>> GetLocalBranchesAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<string>();

        // strip=2 is the branch name itself; refname:short would turn a branch that shares its name with a tag into
        // "heads/<name>", which checks out as a detached HEAD.
        var (exitCode, stdout, stderr) = await RunGitReadAsync("for-each-ref refs/heads --format=%(refname:strip=2)", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogWarning("Git for-each-ref refs/heads failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return Array.Empty<string>();
        }

        return (stdout ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .OrderBy(b => b)
            .ToList();
    }

    public async Task<RefSnapshot?> GetRefSnapshotAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        // One listing over the three namespaces. The fields (tab separated; a ref name cannot contain a tab):
        //   %(HEAD)            "*" on the local branch HEAD is attached to, otherwise " " (also " " when detached)
        //   %(refname)         full name; tells the namespaces apart and gives the origin branch names
        //   %(refname:strip=2) what "git tag" prints, and the local branch name "git branch --show-current" prints
        //   %(symref)          where a symbolic ref points; only refs/remotes/origin/HEAD is one that matters here,
        //                      and it is what the default branch is read from
        // Branch names are the full names below refs/heads/ and refs/remotes/origin/, never git's disambiguated
        // %(refname:short) ("heads/dup" when a tag is also called dup, "remotes/origin/x" when a local branch is
        // called origin/x), so they can be checked out and compared as they are.
        // --sort=-creatordate is "git tag --sort=-creatordate" applied to every ref; only the tags' relative order
        // is used, and the branch lists are sorted below exactly as the single-purpose reads sort them.
        var (exitCode, stdout, stderr) = await RunGitReadAsync(
            "for-each-ref --sort=-creatordate --format=%(HEAD)%09%(refname)%09%(refname:strip=2)%09%(symref) refs/heads refs/remotes/origin refs/tags",
            repoPath,
            ct);
        if (exitCode != 0)
        {
            // Callers fall back to the single-purpose reads, which keep their own failure handling.
            logger.LogDebug("Git for-each-ref (ref snapshot) failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, exitCode, stderr);
            return null;
        }

        const string remoteRefPrefix = "refs/remotes/origin/";
        var tags = new List<string>();
        var local = new List<string>();
        var remote = new List<string>();
        string? checkedOutBranch = null;

        // What the default-branch probes would have looked at, taken from the full ref names so the answer does
        // not depend on how git abbreviates an ambiguous name. A dangling origin/HEAD (its branch was pruned or
        // renamed on the remote) is not listed at all, which is the same answer the existence probe gave.
        var remoteBranchNames = new HashSet<string>(StringComparer.Ordinal);
        string? originHeadSymref = null;

        foreach (var rawLine in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.TrimEnd('\r').Split('\t');
            if (parts.Length != 4)
                continue;

            var isHead = parts[0] == "*";
            var fullName = parts[1];
            var strippedName = parts[2].Trim();

            if (fullName.StartsWith("refs/tags/", StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(strippedName))
                    tags.Add(strippedName);
            }
            else if (fullName.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(strippedName))
                    local.Add(strippedName);
                if (isHead && !string.IsNullOrWhiteSpace(strippedName))
                    checkedOutBranch = strippedName;
            }
            else if (fullName.StartsWith(remoteRefPrefix, StringComparison.Ordinal))
            {
                var remoteName = fullName[remoteRefPrefix.Length..];
                if (remoteName == "HEAD")
                {
                    originHeadSymref = parts[3];
                }
                else if (!string.IsNullOrWhiteSpace(remoteName))
                {
                    remoteBranchNames.Add(remoteName);
                    remote.Add(remoteName);
                }
            }
        }

        var originHeadTarget = OriginDefaultRef.HeadTargetBranch(originHeadSymref);
        var defaultOriginRef = OriginDefaultRef.Pick(originHeadTarget, remoteBranchNames.Contains);

        return new RefSnapshot(
            tags,
            local.OrderBy(b => b).ToList(),
            remote.OrderBy(b => b).ToList(),
            checkedOutBranch,
            defaultOriginRef,
            originHeadTarget != null && remoteBranchNames.Contains(originHeadTarget));
    }

    public async Task<IReadOnlyList<string>> GetRemoteBranchesFromRefsAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<string>();

        // strip=3 is the name below refs/remotes/origin/; refname:short would turn it into "remotes/origin/<name>"
        // when a local branch is literally called origin/<name>, and the branch would drop out of the list.
        var (exitCode, stdout, stderr) = await RunGitReadAsync("for-each-ref refs/remotes/origin --format=%(refname:strip=3)", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogDebug("Git for-each-ref refs/remotes/origin failed for {RepoPath}. ExitCode={ExitCode}", repoPath, exitCode);
            return Array.Empty<string>();
        }

        return (stdout ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(b => !string.IsNullOrWhiteSpace(b) && b != "HEAD")
            .OrderBy(b => b)
            .ToList();
    }

    public async Task<string?> GetDefaultBranchNameAsync(string repoPath, CancellationToken ct)
    {
        var defaultBranch = await GetDefaultBranchAsync(repoPath, ct);
        if (defaultBranch == null)
            return null;
        if (defaultBranch.StartsWith("origin/"))
            return defaultBranch.Substring("origin/".Length);
        return defaultBranch;
    }

    public async Task<IReadOnlyList<string>> GetTagsAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return Array.Empty<string>();

        var (exitCode, stdout, stderr) = await RunGitReadAsync("tag --sort=-creatordate", repoPath, ct);
        if (exitCode != 0)
        {
            logger.LogDebug("Git tag list failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, exitCode, stderr);
            return Array.Empty<string>();
        }

        return (stdout ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
    }

    public async Task<string?> GetCheckedOutTagAsync(string repoPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return null;

        var (symExit, _, _) = await RunGitReadAsync("symbolic-ref -q HEAD", repoPath, ct);
        if (symExit == 0)
            return null;

        var (descExit, stdout, _) = await RunGitReadAsync("describe --tags --exact-match", repoPath, ct);
        if (descExit != 0)
            return null;

        var tag = (stdout ?? "").Trim();
        return string.IsNullOrWhiteSpace(tag) ? null : tag;
    }

    public Task<string?> GetDefaultBranchOriginRefAsync(string repoPath, CancellationToken ct)
        => GetDefaultBranchAsync(repoPath, ct);

    public async Task<string?> GetDivergenceBaseBranchAsync(string repoPath, CancellationToken ct)
    {
        var path = await GitDirectoryLocator.ResolveDivergenceBaseFilePathAsync(runner, repoPath, ct);
        if (path is null || !File.Exists(path))
            return null;

        var text = (await File.ReadAllTextAsync(path, ct)).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    /// Default branch as <c>origin/&lt;name&gt;</c>, or null. One listing answers the common cases: it shows
    /// where <c>origin/HEAD</c> points and whether <c>origin/main</c> / <c>origin/master</c> exist. Only when
    /// <c>origin/HEAD</c> points at some other branch is that branch's existence probed separately, and when the
    /// listing itself fails the original probe-by-probe lookup runs, so a failure here is never "no default".
    /// Sync does not come through here: it reads the same answer from its ref snapshot.
    /// </summary>
    private async Task<string?> GetDefaultBranchAsync(string repoPath, CancellationToken ct)
    {
        const string remoteRefPrefix = "refs/remotes/origin/";

        // A missing pattern is not an error for for-each-ref (exit 0, no line), and a dangling origin/HEAD is
        // silently left out, so the usual "not there" answers cost no failed process and paint nothing red.
        var (exit, stdout, _) = await RunGitReadAsync(
            "for-each-ref --format=%(refname)%09%(symref) refs/remotes/origin/HEAD refs/remotes/origin/main refs/remotes/origin/master",
            repoPath,
            ct,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exit != 0)
            return await GetDefaultBranchByProbesAsync(repoPath, ct);

        var existing = new HashSet<string>(StringComparer.Ordinal);
        string? headSymref = null;
        foreach (var rawLine in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.TrimEnd('\r').Split('\t');
            if (parts.Length != 2 || !parts[0].StartsWith(remoteRefPrefix, StringComparison.Ordinal))
                continue;

            var name = parts[0][remoteRefPrefix.Length..];
            if (name == "HEAD")
                headSymref = parts[1];
            else
                existing.Add(name);
        }

        var headTarget = OriginDefaultRef.HeadTargetBranch(headSymref);
        if (headTarget != null && headTarget != "main" && headTarget != "master")
        {
            // The listing only looked at main and master, so it cannot say whether this branch exists.
            if (await RefExistsAsync(repoPath, $"origin/{headTarget}", ct))
                return $"origin/{headTarget}";
            headTarget = null;
        }

        return OriginDefaultRef.Pick(headTarget, existing.Contains);
    }

    /// <summary>The original lookup: one probe per step. Kept as the fallback for when the listing fails.</summary>
    private async Task<string?> GetDefaultBranchByProbesAsync(string repoPath, CancellationToken ct)
    {
        var (exitHead, stdoutHead, _) = await RunGitReadAsync(
            "symbolic-ref -q refs/remotes/origin/HEAD",
            repoPath,
            ct,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitHead == 0 && !string.IsNullOrWhiteSpace(stdoutHead))
        {
            var refName = stdoutHead.Trim();
            if (refName.StartsWith("refs/remotes/origin/"))
            {
                var branch = refName.Substring("refs/remotes/origin/".Length);
                if (!string.IsNullOrEmpty(branch) && branch != "HEAD")
                {
                    var originRef = $"origin/{branch}";
                    if (await RefExistsAsync(repoPath, originRef, ct))
                        return originRef;
                }
            }
        }

        if (await RefExistsAsync(repoPath, "origin/main", ct))
            return "origin/main";

        if (await RefExistsAsync(repoPath, "origin/master", ct))
            return "origin/master";

        return null;
    }

    public async Task<string?> GetUpstreamRefAsync(string repoPath, string branchName, CancellationToken ct)
    {
        var (exitCode, stdout, _) = await RunGitReadAsync(
            ["for-each-ref", "--format=%(upstream:short)", "--", $"refs/heads/{branchName}"],
            repoPath,
            ct);

        if (exitCode != 0)
            return null;

        var name = (stdout ?? "").Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>
    /// Existence probe for a revision. Uses <c>rev-parse --verify --quiet</c> so a missing ref is a silent
    /// non-zero exit instead of <c>fatal: Needed a single revision</c> on the overlay (red). Overlay
    /// remirroring on failure is also off: these checks are expected to miss (try local, then remote;
    /// try origin/main, then origin/master).
    /// </summary>
    public async Task<bool> RefExistsAsync(string repoPath, string revision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revision))
            return false;

        var (exit, _, _) = await RunGitReadAsync(
            ["rev-parse", "--verify", "--quiet", "--end-of-options", revision],
            repoPath,
            ct,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        return exit == 0;
    }

    /// <summary>
    /// What a branch with no usable upstream is compared with: the refs of its parent branch
    /// (<see cref="ParentBranchRefs"/>), or the default branch on <c>origin</c> when there is none. Empty when that
    /// is not known either. Null when <paramref name="parentRefs"/> is: git failed, and the default branch would be a guess.
    /// </summary>
    private async Task<IReadOnlyList<string>?> ResolveNoUpstreamCompareRefsAsync(
        string repoPath,
        string? defaultBranchOriginRef,
        IReadOnlyList<string>? parentRefs,
        CancellationToken ct)
    {
        if (parentRefs is not { Count: 0 })
            return parentRefs;

        return (defaultBranchOriginRef ?? await GetDefaultBranchAsync(repoPath, ct)) is { } defaultRef ? [defaultRef] : [];
    }

    /// <summary>The refs of <paramref name="candidates"/> (full names) that exist, in the same order. Null when git failed.</summary>
    private async Task<IReadOnlyList<string>?> FindExistingRefsAsync(string repoPath, IReadOnlyList<string> candidates, CancellationToken ct)
    {
        if (candidates.Count == 0)
            return [];

        // One listing for plain names. Any other name could be read as a pattern, so each gets its own probe.
        if (candidates.All(OriginDefaultRef.IsPlainRefName))
        {
            var (exitCode, stdout, stderr) = await RunGitReadAsync(["for-each-ref", "--format=%(refname)", "--", .. candidates], repoPath, ct);
            if (exitCode != 0)
            {
                logger.LogWarning("Git for-each-ref (parent branch refs) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
                return null;
            }

            var listed = (stdout ?? "").Split('\n').Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
            return [.. candidates.Where(listed.Contains)];
        }

        var existing = new List<string>();
        foreach (var candidate in candidates)
        {
            // Exactly 1 is git's "not there"; anything else is a failure.
            var (exitCode, stdout, stderr) = await RunGitReadAsync(["rev-parse", "--verify", "--quiet", "--end-of-options", candidate], repoPath, ct);
            if (exitCode == 0)
            {
                existing.Add(candidate);
            }
            else if (exitCode != 1)
            {
                logger.LogWarning("Git rev-parse (parent branch ref {Ref}) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", candidate, repoPath, exitCode, stdout, stderr);
                return null;
            }
        }

        return existing;
    }

    /// <summary>
    /// What one <c>for-each-ref</c> says about a branch's upstream. <paramref name="Upstream"/> is null when the
    /// branch has none (or does not exist). <paramref name="Ahead"/>/<paramref name="Behind"/> are only to be used
    /// when <paramref name="CountsKnown"/> is set and the branch is the one HEAD is on.
    /// <paramref name="ParentRefs"/> are the refs of the parent branch that exist, null when they were not part of the listing.
    /// </summary>
    private sealed record BranchTracking(
        string? Upstream,
        bool UpstreamGone,
        bool IsHead,
        bool CountsKnown,
        int Ahead,
        int Behind,
        IReadOnlyList<string>? ParentRefs);

    /// <summary>
    /// One <c>for-each-ref</c> for a branch: its configured upstream, whether that upstream is gone, whether HEAD
    /// is on the branch, and - for the checked-out branch - how far ahead and behind it is, which is what the
    /// separate upstream lookup, existence probe and <c>rev-list --left-right</c> used to answer in three
    /// processes. The refs of the parent branch are listed too, so their existence needs no probe either. Null when the
    /// command fails, which callers treat as "no upstream", exactly as a failed upstream lookup always was.
    /// </summary>
    private async Task<BranchTracking?> ReadBranchTrackingAsync(
        string repoPath,
        string branchName,
        IReadOnlyList<string> parentCandidates,
        CancellationToken ct)
    {
        var branchRef = $"refs/heads/{branchName}";

        // The parent branch only joins the listing when it is a plain name that cannot be mistaken for several
        // arguments or a pattern; otherwise its refs keep their own probes. Patterns match a ref exactly or up
        // to a slash, so lines are matched on the full ref name below, never taken as they come.
        var parentListed = parentCandidates.All(OriginDefaultRef.IsPlainRefName);
        string[] patterns = parentListed ? [branchRef, .. parentCandidates] : [branchRef];

        var (exitCode, stdout, _) = await RunGitReadAsync(
            ["for-each-ref", "--format=%(HEAD)%09%(refname)%09%(upstream:short)%09%(upstream:track)", "--", .. patterns],
            repoPath,
            ct);
        if (exitCode != 0)
            return null;

        string? upstream = null;
        var gone = false;
        var isHead = false;
        var countsKnown = false;
        var ahead = 0;
        var behind = 0;
        var listed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawLine in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.TrimEnd('\r').Split('\t');
            if (parts.Length != 4)
                continue;

            var fullName = parts[1];
            listed.Add(fullName);
            if (fullName != branchRef)
                continue;

            isHead = parts[0] == "*";
            var name = parts[2].Trim();
            upstream = string.IsNullOrWhiteSpace(name) ? null : name;

            // "[ahead 1, behind 2]", "[ahead 1]", "[behind 2]", "[gone]", or empty when level with the upstream.
            // The brackets are stripped here rather than asked of git (":nobracket" needs a newer git).
            var track = parts[3].Trim().Trim('[', ']');
            gone = track == "gone";
            var aheadMatch = TrackAheadRegex.Match(track);
            var behindMatch = TrackBehindRegex.Match(track);
            if (aheadMatch.Success)
                ahead = int.Parse(aheadMatch.Groups[1].Value);
            if (behindMatch.Success)
                behind = int.Parse(behindMatch.Groups[1].Value);

            // Empty means level with the upstream. Anything else that is not ahead/behind/gone is something this
            // code does not know, and a zero would be a wrong answer - leave the counts to the rev-list.
            countsKnown = track.Length == 0 || gone || aheadMatch.Success || behindMatch.Success;
        }

        return new BranchTracking(upstream, gone, isHead, countsKnown, ahead, behind, parentListed ? [.. parentCandidates.Where(listed.Contains)] : null);
    }

    private async Task<CommitCountsProbeResult> CountAheadOfCompareRefsAsync(
        string repoPath,
        string branchName,
        IReadOnlyList<string>? compareRefs,
        bool upstreamProbed,
        Stopwatch sw,
        string reason,
        CancellationToken ct)
    {
        if (compareRefs == null)
            return new CommitCountsProbeResult(null, null, false, CountsProbed: false, UpstreamProbed: upstreamProbed);

        if (compareRefs.Count == 0)
        {
            logger.LogDebug("No compare ref found for {RepoPath} ({Reason}), skipping commit counts for {Branch}", repoPath, reason, branchName);
            return new CommitCountsProbeResult(null, null, false, CountsProbed: false, UpstreamProbed: upstreamProbed);
        }

        // A compare ref may be stale (resolved earlier, or not yet fetched) and simply not exist locally -
        // that is an expected, already-handled miss here, not a real command failure, so it must not be
        // mirrored to the overlay as a red stderr line (see RefExistsAsync for the same policy).
        var (exitDefault, stdoutDefault, stderrDefault) = await RunGitReadAsync(
            ParentBranchRefs.CountArguments("HEAD", compareRefs),
            repoPath,
            ct,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        var compared = string.Join(", ", compareRefs);
        if (exitDefault != 0)
        {
            logger.LogWarning("Git rev-list (outgoing vs {CompareRef}) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", compared, repoPath, exitDefault, stdoutDefault, stderrDefault);
            return new CommitCountsProbeResult(null, null, false, CountsProbed: false, UpstreamProbed: upstreamProbed);
        }

        var aheadCount = int.TryParse((stdoutDefault ?? "").Trim(), out var ahead) ? ahead : (int?)null;
        sw.Stop();
        logger.LogDebug("GetCommitCounts (vs {CompareRef}, {Reason}) completed in {ElapsedMs}ms for {RepoPath}", compared, reason, sw.ElapsedMilliseconds, repoPath);
        return new CommitCountsProbeResult(aheadCount, null, false, CountsProbed: true, UpstreamProbed: upstreamProbed);
    }
}
