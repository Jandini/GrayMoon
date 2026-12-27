using System.Text;
using GrayMoon.Common;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Services.GitEvidence;

/// <summary>
/// Collects bounded, read-only Git evidence for one repository. Cheap first: one inventory diff
/// (<c>--raw --numstat -z</c>) says which files changed and how much; files are classified and ranked before any patch is
/// read; then one diff limited to the chosen paths reads hunks, stopped at a byte cap, plus a few capped single-file
/// reads for large high-value files. Nothing here writes the index, the working tree or refs, and nothing fetches.
/// </summary>
public sealed class GitEvidenceCollector(IBoundedProcessRunner runner)
{
    /// <summary>The empty tree: the base of a repository whose branch has no commit yet.</summary>
    internal const string EmptyTreeOid = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    private const int MaxPatchFiles = 16;
    private const int LargeFileChurn = 1_000;
    private const int MaxLargeFiles = 3;
    private const int MaxUntrackedStatFiles = 50;
    private const int MaxUntrackedStatBytes = 262_144;
    // A history record is an oid, a time, a subject and a shortstat line: about 150 bytes, so this rarely stops early.
    private const int HistoryBytesPerCommit = 400;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    // Read-only, deterministic output: raw UTF-8 paths, no color, no external diff or textconv programs, no optional locks.
    private static readonly string[] GitPrefix = ["-c", "core.quotepath=false", "-c", "color.ui=never", "-c", "diff.renames=true", "--no-optional-locks"];
    private static readonly string[] DiffFlags = ["--no-ext-diff", "--no-textconv", "-M"];

    public async Task<RepositoryGitEvidence> CollectCommitAsync(
        string repositoryPath,
        GitEvidenceRepositoryScope scope,
        GitCommitEvidenceMode mode,
        GitEvidenceLimits limits,
        CancellationToken cancellationToken)
    {
        var evidence = NewEvidence(scope);

        // Independent reads run together: HEAD with recent subjects, and (Commit All) the untracked listing.
        var logTask = GitAsync(repositoryPath, ["log", $"-n{Math.Max(1, limits.MaxRecentSubjects)}", "--format=%H%x1f%s", "-z", "HEAD"], 65_536, cancellationToken);
        var untrackedTask = mode == GitCommitEvidenceMode.All
            ? CollectUntrackedAsync(repositoryPath, cancellationToken)
            : Task.FromResult(new List<GitEvidenceFile>());
        var log = await logTask;
        if (log.ExitCode == 0)
        {
            var records = SplitNul(log.StdoutText);
            for (var i = 0; i < records.Count; i++)
            {
                var separator = records[i].IndexOf('\x1f');
                if (separator < 0)
                    continue;
                if (i == 0)
                    evidence.HeadOid = records[i][..separator].Trim();
                evidence.RecentSubjects.Add(records[i][(separator + 1)..]);
            }
        }
        else
        {
            var verify = await GitAsync(repositoryPath, ["rev-parse", "--verify", "-q", "HEAD"], 4_096, cancellationToken);
            if (verify.ExitCode == 0)
            {
                await untrackedTask;
                return Fail(evidence, GitEvidenceErrorCodes.GitFailed, FirstLine(log.Stderr, "git log failed."));
            }

            evidence.IsUnbornHead = true;
        }

        var baseTree = evidence.IsUnbornHead ? EmptyTreeOid : "HEAD";
        // Staged compares HEAD with the index only; All compares HEAD with the final working tree, which already
        // includes staged content, so staged and unstaged patches are never added up as separate changes.
        string[] range = mode == GitCommitEvidenceMode.Staged ? ["--cached", baseTree] : [baseTree];

        var inventory = await GitAsync(repositoryPath, ["diff", .. range, "--raw", "--numstat", "-z", .. DiffFlags], limits.MaxRawDiffBytes, cancellationToken);
        var untracked = await untrackedTask;
        if (inventory.ExitCode != 0 && !inventory.StdoutTruncated)
            return Fail(evidence, GitEvidenceErrorCodes.GitFailed, FirstLine(inventory.Stderr, "git diff failed."));

        var files = GitDiffInventoryParser.Parse(inventory.StdoutText).Select(ToFile).ToList();
        if (mode == GitCommitEvidenceMode.All)
            CloseLinkedFiles(repositoryPath, files);
        files.AddRange(untracked);

        ApplyInventory(evidence, files, limits);
        evidence.PatchReadTruncated |= inventory.StdoutTruncated;

        await ReadPatchesAsync(repositoryPath, range, evidence, limits, cancellationToken);
        return evidence;
    }

    /// <summary>
    /// Pull request evidence for one repository. <see cref="GitEvidencePhase.Full"/> reads the inventory, the history
    /// and the patches of the ranked files; <see cref="GitEvidencePhase.Discovery"/> stops before any patch, and when the
    /// resolved commits equal <see cref="GitEvidenceRepositoryScope.ExpectedHeadOid"/> and
    /// <see cref="GitEvidenceRepositoryScope.ExpectedBaseOid"/> it reads nothing after the refs and answers
    /// <see cref="RepositoryGitEvidence.Unchanged"/>.
    /// </summary>
    public async Task<RepositoryGitEvidence> CollectPullRequestAsync(
        string repositoryPath,
        GitEvidenceRepositoryScope scope,
        GitEvidenceLimits limits,
        CancellationToken cancellationToken,
        GitEvidencePhase phase = GitEvidencePhase.Full)
    {
        var evidence = NewEvidence(scope);
        var head = scope.HeadBranch?.Trim();
        var target = scope.BaseBranch?.Trim();
        if (!IsSafeBranchName(head) || !IsSafeBranchName(target))
            return Fail(evidence, GitEvidenceErrorCodes.InvalidBranchName, "The source or target branch name is not valid.");

        evidence.HeadRef = head;
        evidence.BaseRef = $"origin/{target}";

        // Full refs: a tag or another ref with the same short name can never be picked by accident. The target is the
        // remote-tracking branch, the same branch GitHub compares the pull request against.
        var headTask = RevParseAsync(repositoryPath, $"refs/heads/{head}^{{commit}}", cancellationToken);
        var baseTask = RevParseAsync(repositoryPath, $"refs/remotes/origin/{target}^{{commit}}", cancellationToken);
        evidence.HeadOid = await headTask;
        evidence.BaseOid = await baseTask;
        if (evidence.HeadOid is null)
            return Fail(evidence, GitEvidenceErrorCodes.SourceBranchNotFound, $"The source branch {head} was not found in this repository.");
        if (evidence.BaseOid is null)
            return Fail(evidence, GitEvidenceErrorCodes.TargetBranchNotFound,
                $"The target branch origin/{target} is not in the local repository. Refresh the branches and try again.");

        // The App holds evidence for exactly these commits: everything below is a function of them, so nothing is read.
        if (phase == GitEvidencePhase.Discovery
            && string.Equals(scope.ExpectedHeadOid, evidence.HeadOid, StringComparison.Ordinal)
            && string.Equals(scope.ExpectedBaseOid, evidence.BaseOid, StringComparison.Ordinal))
        {
            evidence.Unchanged = true;
            return evidence;
        }

        var mergeBase = await GitAsync(repositoryPath, ["merge-base", evidence.BaseOid, evidence.HeadOid], 4_096, cancellationToken);
        evidence.MergeBaseOid = mergeBase.ExitCode == 0 ? mergeBase.StdoutText.Trim() : null;
        if (string.IsNullOrEmpty(evidence.MergeBaseOid))
        {
            // Exit 1 with no output is git's "no common ancestor"; anything else is a failure, not an answer.
            if (mergeBase.ExitCode != 1 || mergeBase.TimedOut)
                return Fail(evidence, GitEvidenceErrorCodes.GitFailed, FirstLine(mergeBase.Stderr, "git merge-base failed."));
            var shallow = await GitAsync(repositoryPath, ["rev-parse", "--is-shallow-repository"], 1_024, cancellationToken);
            var hint = shallow.StdoutText.Trim() == "true" ? " The repository is a shallow clone, so the shared history may be missing." : string.Empty;
            return Fail(evidence, GitEvidenceErrorCodes.NoMergeBase, $"{head} and origin/{target} have no common history.{hint}");
        }

        var historyTask = ReadHistoryAsync(repositoryPath, evidence.BaseOid, evidence.HeadOid, limits, cancellationToken);
        // Three-dot semantics, as on GitHub: the source tip against the merge base, so commits that are only on the
        // target (or older parent history) never show up as part of this change.
        string[] range = [evidence.MergeBaseOid, evidence.HeadOid];
        var inventoryTask = GitAsync(repositoryPath, ["diff", .. range, "--raw", "--numstat", "-z", .. DiffFlags], limits.MaxRawDiffBytes, cancellationToken);

        var history = await historyTask;
        var inventory = await inventoryTask;
        if (history.CountFailure is { } countFailure)
            return Fail(evidence, GitEvidenceErrorCodes.GitFailed, countFailure);

        evidence.CommitCount = history.Total;
        if (evidence.CommitCount == 0)
            return Fail(evidence, GitEvidenceErrorCodes.NoCommitsAhead, $"{head} has no commits that origin/{target} does not have.");

        evidence.HistoryStatus = history.Status;
        evidence.MergeCommitCount = history.Merges;
        evidence.Commits = history.Commits;
        evidence.CommitsOmitted = history.CommitsOmitted;
        evidence.DependencyCommits = history.DependencyCommits;
        evidence.DependencyCommitsOmitted = history.DependencyCommitsOmitted;

        if (inventory.ExitCode != 0 && !inventory.StdoutTruncated)
            return Fail(evidence, GitEvidenceErrorCodes.GitFailed, FirstLine(inventory.Stderr, "git diff failed."));

        ApplyInventory(evidence, GitDiffInventoryParser.Parse(inventory.StdoutText).Select(ToFile).ToList(), limits);
        // A cut inventory is reported as such: its totals are lower bounds. It says nothing about patches.
        evidence.InventoryStatus = inventory.StdoutTruncated ? GitEvidenceReadStatus.Truncated : GitEvidenceReadStatus.Complete;
        if (phase == GitEvidencePhase.Full)
        {
            evidence.PatchReadTruncated |= inventory.StdoutTruncated;
            await ReadPatchesAsync(repositoryPath, range, evidence, limits, cancellationToken);
        }

        return evidence;
    }

    /// <summary>
    /// Enrichment: the patches of selected files between two immutable commits a discovery returned. Nothing is resolved
    /// from a name. Both commits must be full object ids that exist here, every path must be a plain relative path, and
    /// content of a sensitive path is never read. One git process reads all files; each section is checked against the
    /// counts the inventory listed, so only a section read completely gets a <see cref="GitEvidenceFile.PatchHash"/>.
    /// </summary>
    public async Task<RepositoryGitEvidence> CollectEnrichmentAsync(
        string repositoryPath,
        GitEvidenceRepositoryScope scope,
        GitEvidenceLimits limits,
        int patchBudget,
        CancellationToken cancellationToken)
    {
        var evidence = NewEvidence(scope);
        if (!IsObjectId(scope.HeadOid) || !IsObjectId(scope.MergeBaseOid))
            return Fail(evidence, GitEvidenceErrorCodes.InvalidComparison, "The comparison does not name two commits.");

        var asked = scope.Files ?? [];
        if (asked.Count > MaxEnrichmentFiles || asked.Any(f => !IsSafeRelativePath(f.Path) || (f.OldPath is not null && !IsSafeRelativePath(f.OldPath))))
            return Fail(evidence, GitEvidenceErrorCodes.InvalidComparison, "A requested path is not a plain relative path, or too many files were requested.");

        // A sensitive path is never read, whatever the App asked.
        var requests = asked
            .Where(f => !GitEvidenceClassifier.IsSensitive(f.Path!) && (f.OldPath is null || !GitEvidenceClassifier.IsSensitive(f.OldPath)))
            .GroupBy(f => f.Path!, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        var headCheck = GitAsync(repositoryPath, ["cat-file", "-e", $"{scope.HeadOid}^{{commit}}"], 1_024, cancellationToken);
        var baseCheck = GitAsync(repositoryPath, ["cat-file", "-e", $"{scope.MergeBaseOid}^{{commit}}"], 1_024, cancellationToken);
        if ((await headCheck).ExitCode != 0 || (await baseCheck).ExitCode != 0)
            return Fail(evidence, GitEvidenceErrorCodes.InvalidComparison, "A compared commit is not in this repository any more. Collect the evidence again.");

        evidence.HeadOid = scope.HeadOid;
        evidence.MergeBaseOid = scope.MergeBaseOid;
        if (requests.Count == 0)
            return evidence;

        var paths = requests.SelectMany(f => f.OldPath is null ? new[] { f.Path! } : [f.OldPath, f.Path!]).Distinct(StringComparer.Ordinal);
        var diff = await GitAsync(repositoryPath,
            ["diff", scope.MergeBaseOid!, scope.HeadOid!, "-U3", "--no-color", .. DiffFlags, "--", .. paths.Select(p => ":(literal)" + p)],
            limits.MaxRawDiffBytes, cancellationToken);
        if (diff.ExitCode != 0 && !diff.StdoutTruncated)
            return Fail(evidence, GitEvidenceErrorCodes.GitFailed, FirstLine(diff.Stderr, "git diff failed."));

        evidence.PatchReadTruncated = diff.StdoutTruncated;
        var sections = UnifiedDiffSplitter.Split(diff.StdoutText, requests.ToDictionary(f => f.Path!, f => f.OldPath, StringComparer.Ordinal));
        var perFile = Math.Max(256, limits.MaxPatchBytesPerFile);
        var remaining = Math.Max(0, patchBudget);
        foreach (var request in requests.OrderBy(r => r.HashOnly).ThenBy(r => r.Path, StringComparer.Ordinal))
        {
            var file = new GitEvidenceFile
            {
                Path = request.Path!,
                OldPath = request.OldPath,
                Added = request.Added,
                Deleted = request.Deleted,
                Category = GitEvidenceClassifier.Classify(request.Path!),
            };
            evidence.Files.Add(file);
            if (!sections.TryGetValue(request.Path!, out var hunks))
                continue;

            var (added, deleted) = CountChangedLines(hunks);
            var complete = request.Added == added && request.Deleted == deleted;
            if (complete)
                file.PatchHash = EvidenceFingerprint.Of(hunks);
            if (request.HashOnly || remaining < 256)
                continue;

            file.Patch = UnifiedDiffSplitter.Trim(hunks, Math.Min(perFile, remaining), out var cut);
            file.PatchTruncated = cut || !complete;
            remaining -= file.Patch.Length;
        }

        evidence.Files = [.. evidence.Files.OrderBy(f => f.Path, StringComparer.Ordinal)];
        return evidence;
    }

    /// <summary>Files one enrichment reads in one repository; the App plans far fewer.</summary>
    internal const int MaxEnrichmentFiles = 400;

    /// <summary>
    /// One metadata scan of the branch (no stats, no bodies), then the size of the chosen commits in one more process.
    /// Merges are counted and never listed; dependency updates are recognized by their subject only (a body line that
    /// starts with <c>chore(deps)</c> does not make one); the other commits are chosen across the whole branch by
    /// <see cref="CommitCandidateSelector"/>. A scan cut at its cap is counted with <c>rev-list</c> and marked truncated;
    /// a failed scan is marked failed, never read as an empty history.
    /// </summary>
    private async Task<HistoryRead> ReadHistoryAsync(
        string repositoryPath,
        string baseOid,
        string headOid,
        GitEvidenceLimits limits,
        CancellationToken cancellationToken)
    {
        var commitRange = $"{baseOid}..{headOid}";
        var scan = await GitAsync(repositoryPath,
            ["log", "--no-color", $"--format={GitCommitMetadataParser.Format}", commitRange],
            Math.Max(4_096, limits.MaxHistoryMetadataBytes), cancellationToken);
        var status = scan is { ExitCode: 0, StdoutTruncated: false } ? GitEvidenceReadStatus.Complete
            : scan.StdoutTruncated ? GitEvidenceReadStatus.Truncated
            : GitEvidenceReadStatus.Failed;
        var newestFirst = status == GitEvidenceReadStatus.Failed ? [] : GitCommitMetadataParser.Parse(scan.StdoutText, scan.StdoutTruncated);

        int total;
        int merges;
        if (status == GitEvidenceReadStatus.Complete)
        {
            total = newestFirst.Count;
            merges = newestFirst.Count(c => c.IsMerge);
        }
        else
        {
            var totalTask = GitAsync(repositoryPath, ["rev-list", "--count", commitRange], 1_024, cancellationToken);
            var mergesTask = GitAsync(repositoryPath, ["rev-list", "--count", "--merges", commitRange], 1_024, cancellationToken);
            var totalRead = await totalTask;
            var mergesRead = await mergesTask;
            if (totalRead.ExitCode != 0 || !int.TryParse(totalRead.StdoutText.Trim(), out total))
                return HistoryRead.Failed(FirstLine(totalRead.Stderr, "The commits of the branch could not be counted."));
            merges = mergesRead.ExitCode == 0 && int.TryParse(mergesRead.StdoutText.Trim(), out var counted)
                ? counted
                : newestFirst.Count(c => c.IsMerge);
        }

        var oldestFirst = newestFirst.Where(c => !c.IsMerge).Reverse().ToList();
        var dependency = oldestFirst.Where(c => DependencyUpdateCommits.IsDependencyUpdate(c.Subject)).ToList();
        var other = oldestFirst.Where(c => !DependencyUpdateCommits.IsDependencyUpdate(c.Subject)).ToList();
        var picked = CommitCandidateSelector.Select(other.Select(c => c.Subject).ToList(), Math.Max(1, limits.MaxHistoryCommits))
            .Select(i => other[i])
            .ToList();
        var samples = dependency.Skip(Math.Max(0, dependency.Count - Math.Max(0, limits.MaxDependencySamples))).ToList();

        var stats = await ReadCommitStatsAsync(repositoryPath, picked.Concat(samples).Select(c => c.Oid).ToList(), cancellationToken);
        GitEvidenceCommit ToCommit(GitCommitMetadata c) => stats.TryGetValue(c.Oid, out var s)
            ? new GitEvidenceCommit { Oid = c.Oid, CommittedAt = c.CommittedAt, Subject = c.Subject, FilesChanged = s.FilesChanged, Added = s.Added, Deleted = s.Deleted }
            : new GitEvidenceCommit { Oid = c.Oid, CommittedAt = c.CommittedAt, Subject = c.Subject, StatsUnknown = true };

        // Commits the scan did not reach are not classified; they are counted with the other commits as not listed.
        var unread = Math.Max(0, total - merges - oldestFirst.Count);
        return new HistoryRead(
            status,
            total,
            merges,
            picked.Select(ToCommit).ToList(),
            other.Count - picked.Count + unread,
            samples.Select(ToCommit).ToList(),
            dependency.Count - samples.Count,
            CountFailure: null);
    }

    /// <summary>Size of each named commit, in one git process that reads the ids from stdin. Missing entries mean unknown.</summary>
    private async Task<Dictionary<string, GitEvidenceCommit>> ReadCommitStatsAsync(string repositoryPath, IReadOnlyList<string> oids, CancellationToken cancellationToken)
    {
        if (oids.Count == 0)
            return [];
        var result = await RunAsync(Request(repositoryPath,
            ["log", "--no-walk=unsorted", "--stdin", "--no-color", $"--format={GitCommitLogParser.Format}", "--shortstat"],
            oids.Count * HistoryBytesPerCommit + 4_096) with { Stdin = Encoding.ASCII.GetBytes(string.Join('\n', oids) + "\n") }, cancellationToken);
        if (result.ExitCode != 0 && !result.StdoutTruncated)
            return [];
        return GitCommitLogParser.Parse(result.StdoutText, result.StdoutTruncated)
            .GroupBy(c => c.Oid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    private sealed record HistoryRead(
        GitEvidenceReadStatus Status,
        int Total,
        int Merges,
        List<GitEvidenceCommit> Commits,
        int CommitsOmitted,
        List<GitEvidenceCommit> DependencyCommits,
        int DependencyCommitsOmitted,
        string? CountFailure)
    {
        public static HistoryRead Failed(string message) => new(GitEvidenceReadStatus.Failed, 0, 0, [], 0, [], 0, message);
    }

    /// <summary>
    /// A short branch name that is safe as part of a full ref and as a git argument: never an option, never a revision
    /// expression. Stricter than <c>git check-ref-format</c> on purpose.
    /// </summary>
    internal static bool IsSafeBranchName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255)
            return false;
        if (name[0] is '-' or '/' || name.EndsWith('/') || name.EndsWith('.') || name.EndsWith(".lock", StringComparison.Ordinal))
            return false;
        if (name.Contains("..", StringComparison.Ordinal) || name.Contains("@{", StringComparison.Ordinal) || name.Contains("//", StringComparison.Ordinal))
            return false;
        foreach (var c in name)
        {
            if (char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\')
                return false;
        }

        return true;
    }

    private static RepositoryGitEvidence NewEvidence(GitEvidenceRepositoryScope scope) => new()
    {
        RepositoryId = scope.RepositoryId,
        RepositoryName = scope.RepositoryName ?? string.Empty,
    };

    private static RepositoryGitEvidence Fail(RepositoryGitEvidence evidence, string code, string message)
    {
        evidence.Success = false;
        evidence.ErrorCode = code;
        evidence.ErrorMessage = message;
        return evidence;
    }

    private static GitEvidenceFile ToFile(GitDiffInventoryEntry entry) => new()
    {
        Path = entry.Path,
        OldPath = entry.OldPath,
        Change = entry.Change,
        Added = entry.Added,
        Deleted = entry.Deleted,
        IsBinary = entry.IsBinary,
        IsSubmodule = entry.IsSubmodule,
        IsSymlink = entry.IsSymlink,
        Category = GitEvidenceClassifier.Classify(entry.Path),
        IsSensitive = GitEvidenceClassifier.IsSensitive(entry.Path),
    };

    private static void ApplyInventory(RepositoryGitEvidence evidence, List<GitEvidenceFile> files, GitEvidenceLimits limits)
    {
        evidence.TotalFiles = files.Count;
        evidence.TotalAdded = files.Sum(f => f.Added ?? 0);
        evidence.TotalDeleted = files.Sum(f => f.Deleted ?? 0);
        evidence.ConflictedPaths = files.Where(f => f.Change == GitEvidenceChange.Unmerged).Select(f => f.Path).ToList();

        var ranked = GitEvidenceClassifier.Rank(files).ToList();
        evidence.Files = ranked.Take(Math.Max(0, limits.MaxInventoryFiles)).ToList();
        evidence.OmittedFilesByCategory = ranked.Skip(evidence.Files.Count)
            .GroupBy(f => f.Category)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// Untracked, not ignored files (what <c>git add --all</c> would add). Paths come from git and are validated before
    /// anything is read; line counts are read for the most relevant ones only, so a new folder of thousands of files costs
    /// a listing, not thousands of reads. A file that is a link, or that a link above it leads to outside of the repository, is
    /// named as a link and never opened: these texts go to an AI provider.
    /// </summary>
    private async Task<List<GitEvidenceFile>> CollectUntrackedAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var listing = await GitAsync(repositoryPath, ["ls-files", "--others", "--exclude-standard", "-z"], 1_048_576, cancellationToken);
        var files = SplitNul(listing.StdoutText)
            .Where(p => p.Length > 0 && !p.EndsWith('/'))
            .Select(path => new GitEvidenceFile
            {
                Path = path,
                Change = GitEvidenceChange.Added,
                IsUntracked = true,
                Category = GitEvidenceClassifier.Classify(path),
                IsSensitive = GitEvidenceClassifier.IsSensitive(path),
            })
            .ToList();

        var containment = new RepositoryPathContainment(repositoryPath);
        foreach (var file in files.OrderByDescending(f => GitEvidenceClassifier.Weight(f.Category)).ThenBy(f => f.Path, StringComparer.Ordinal).Take(MaxUntrackedStatFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (info, isLink) = ResolveUntracked(repositoryPath, containment, file.Path);
            file.IsSymlink = isLink;
            if (info is null)
                continue;

            if (file.IsSensitive || info.Length > MaxUntrackedStatBytes)
                continue;

            var bytes = await File.ReadAllBytesAsync(info.FullName, cancellationToken);
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8_192)) >= 0)
            {
                file.IsBinary = true;
                continue;
            }

            file.Added = CountLines(bytes);
            file.Deleted = 0;
        }

        return files;
    }

    /// <summary>
    /// Git for Windows reads through a junction: when a folder of the last commit was replaced by one, its diff has the lines of the
    /// files the junction leads to. Such a file is named as a link, and a link has no patch.
    /// </summary>
    private static void CloseLinkedFiles(string repositoryPath, List<GitEvidenceFile> files)
    {
        var containment = new RepositoryPathContainment(repositoryPath);
        foreach (var file in files.Where(f => f.Change != GitEvidenceChange.Deleted))
        {
            if (GitRepositoryPathValidator.Validate(repositoryPath, file.Path) is { IsValid: true, FullPath: { } fullPath }
                && containment.GetFolderEscapeReason(fullPath) is null)
                continue;
            file.IsSymlink = true;
            file.Added = file.Deleted = null;
        }
    }

    private async Task ReadPatchesAsync(string repositoryPath, string[] range, RepositoryGitEvidence evidence, GitEvidenceLimits limits, CancellationToken cancellationToken)
    {
        var perFile = Math.Max(256, limits.MaxPatchBytesPerFile);
        var budget = Math.Max(perFile, limits.MaxPatchBytesPerRepository);

        // Choose before reading: ranked files that can say something, until the expected patch size covers the budget
        // with some headroom for trimming at hunk boundaries.
        var chosen = new List<GitEvidenceFile>();
        var expected = 0;
        foreach (var file in evidence.Files)
        {
            if (chosen.Count >= MaxPatchFiles || expected >= budget * 2)
                break;
            if (GitEvidenceClassifier.Score(file) <= 0 || file.Churn == 0)
                continue;
            chosen.Add(file);
            expected += Math.Min(file.Churn * 50, perFile);
        }

        var untracked = chosen.Where(f => f.IsUntracked).ToList();
        var large = chosen.Where(f => !f.IsUntracked && f.Churn > LargeFileChurn).Take(MaxLargeFiles).ToList();
        var regular = chosen.Where(f => !f.IsUntracked && f.Churn <= LargeFileChurn).ToList();

        // At most 1 + MaxLargeFiles git processes and a few small file reads for this repository, all at once; each
        // fills only its own files, so they never race on the same evidence entry.
        var reads = new List<Task>();
        if (regular.Count > 0)
        {
            reads.Add(Task.Run(async () =>
            {
                var paths = regular.SelectMany(f => f.OldPath is null ? new[] { f.Path } : [f.OldPath, f.Path]).Distinct(StringComparer.Ordinal);
                var diff = await GitAsync(repositoryPath,
                    ["diff", .. range, "-U3", "--no-color", .. DiffFlags, "--", .. paths.Select(p => ":(literal)" + p)],
                    limits.MaxRawDiffBytes, cancellationToken);
                if (diff.StdoutTruncated)
                    evidence.PatchReadTruncated = true;
                ApplyPatches(regular, diff.StdoutText, perFile, partialRead: diff.StdoutTruncated);
            }, cancellationToken));
        }

        foreach (var file in large)
        {
            reads.Add(Task.Run(async () =>
            {
                // A big file: read only the beginning of its diff and stop the process there.
                string[] paths = file.OldPath is null ? [file.Path] : [file.OldPath, file.Path];
                var diff = await GitAsync(repositoryPath,
                    ["diff", .. range, "-U2", "--no-color", .. DiffFlags, "--", .. paths.Select(p => ":(literal)" + p)],
                    perFile * 4, cancellationToken);
                ApplyPatches([file], diff.StdoutText, perFile, partialRead: true);
            }, cancellationToken));
        }

        if (untracked.Count > 0)
        {
            reads.Add(Task.Run(async () =>
            {
                var containment = new RepositoryPathContainment(repositoryPath);
                foreach (var file in untracked)
                {
                    var excerpt = await ReadUntrackedExcerptAsync(repositoryPath, containment, file, Math.Min(perFile, limits.MaxUntrackedReadBytes), cancellationToken);
                    if (excerpt is null)
                        continue;
                    file.Patch = excerpt.Value.Text;
                    file.PatchTruncated = excerpt.Value.Truncated;
                }
            }, cancellationToken));
        }

        await Task.WhenAll(reads);
    }

    private static void ApplyPatches(IReadOnlyList<GitEvidenceFile> files, string diff, int perFile, bool partialRead)
    {
        var expected = files.ToDictionary(f => f.Path, f => f.OldPath, StringComparer.Ordinal);
        var sections = UnifiedDiffSplitter.Split(diff, expected);
        foreach (var file in files)
        {
            if (!sections.TryGetValue(file.Path, out var hunks))
                continue;
            file.Patch = UnifiedDiffSplitter.Trim(hunks, perFile, out var cut);
            file.PatchTruncated = cut || (partialRead && file.Churn > CountDiffLines(file.Patch));
            var (added, deleted) = CountChangedLines(hunks);
            if (!file.IsUntracked && file.Added == added && file.Deleted == deleted)
                file.PatchHash = EvidenceFingerprint.Of(hunks);
        }
    }

    private static async Task<(string Text, bool Truncated)?> ReadUntrackedExcerptAsync(
        string repositoryPath, RepositoryPathContainment containment, GitEvidenceFile file, int maxBytes, CancellationToken cancellationToken)
    {
        if (file.IsSensitive || file.IsBinary || file.IsSymlink)
            return null;
        var (info, _) = ResolveUntracked(repositoryPath, containment, file.Path);
        if (info is null)
            return null;

        var buffer = new byte[Math.Min(maxBytes, (int)Math.Min(info.Length, int.MaxValue))];
        await using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4_096, useAsync: true))
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
                if (n == 0)
                    break;
                read += n;
            }

            Array.Resize(ref buffer, read);
        }

        var text = new UTF8Encoding(false, false).GetString(buffer).Replace("\r\n", "\n");
        var lines = text.Split('\n');
        var truncated = info.Length > buffer.Length;
        if (truncated && lines.Length > 1)
            lines = lines[..^1];
        var hunk = new StringBuilder($"@@ new file @@\n");
        foreach (var line in lines)
            hunk.Append('+').Append(line).Append('\n');
        var trimmed = UnifiedDiffSplitter.Trim(hunk.ToString(), maxBytes, out var cut);
        return (trimmed, truncated || cut);
    }

    /// <summary>The file to open; null when there is none, or when it is a link or behind one that leaves the repository.</summary>
    private static (FileInfo? File, bool IsLink) ResolveUntracked(string repositoryPath, RepositoryPathContainment containment, string relativePath)
    {
        var validation = GitRepositoryPathValidator.Validate(repositoryPath, relativePath);
        if (!validation.IsValid || validation.FullPath is null)
            return (null, false);
        if (containment.GetEscapeReason(validation.FullPath) is not null)
            return (null, true);
        var info = new FileInfo(validation.FullPath);
        if (!info.Exists)
            return (null, false);
        return info.LinkTarget is null ? (info, false) : (null, true);
    }

    private async Task<string?> RevParseAsync(string repositoryPath, string revision, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repositoryPath, ["rev-parse", "--verify", "-q", revision], 4_096, cancellationToken);
        var oid = result.StdoutText.Trim();
        return result.ExitCode == 0 && oid.Length >= 40 ? oid : null;
    }

    private Task<BoundedProcessResult> GitAsync(string repositoryPath, string[] arguments, int maxStdoutBytes, CancellationToken cancellationToken) =>
        RunAsync(Request(repositoryPath, arguments, maxStdoutBytes), cancellationToken);

    private static BoundedProcessRequest Request(string repositoryPath, string[] arguments, int maxStdoutBytes) =>
        new("git", [.. GitPrefix, .. arguments])
        {
            WorkingDirectory = repositoryPath,
            MaxStdoutBytes = maxStdoutBytes,
            Timeout = GitTimeout,
            Environment = new Dictionary<string, string?>
            {
                ["GIT_TERMINAL_PROMPT"] = "0",
                ["GCM_INTERACTIVE"] = "never",
                ["GIT_OPTIONAL_LOCKS"] = "0",
                ["GIT_PAGER"] = "cat",
            },
        };

    /// <summary>
    /// Every git process of this collector passes the gate of the request that started it (<see cref="UseProcessGate"/>),
    /// so repositories collected in parallel never start more git processes together than the request allows.
    /// </summary>
    private async Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
    {
        var gate = ProcessGate.Value;
        if (gate is null)
            return await runner.RunAsync(request, cancellationToken);

        await gate.WaitAsync(cancellationToken);
        try
        {
            return await runner.RunAsync(request, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly AsyncLocal<SemaphoreSlim?> ProcessGate = new();

    /// <summary>
    /// Bounds the git processes started by the collections that run inside the returned scope (and the tasks they start)
    /// to <paramref name="gate"/>. Dispose the scope when the request is done.
    /// </summary>
    public static IDisposable UseProcessGate(SemaphoreSlim gate)
    {
        var previous = ProcessGate.Value;
        ProcessGate.Value = gate;
        return new GateScope(previous);
    }

    private sealed class GateScope(SemaphoreSlim? previous) : IDisposable
    {
        public void Dispose() => ProcessGate.Value = previous;
    }

    internal static bool IsObjectId(string? oid) =>
        oid is { Length: 40 or 64 } && oid.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// A path from an inventory: relative, no <c>.</c> or <c>..</c> segment, no control characters. It is always passed
    /// as a <c>:(literal)</c> pathspec after <c>--</c>, so no pathspec magic or option can ride on it.
    /// </summary>
    internal static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4_096 || path[0] is '/' or '\\' || (path.Length > 1 && path[1] == ':'))
            return false;
        if (path.Any(char.IsControl))
            return false;
        foreach (var segment in path.Split('/', '\\'))
        {
            if (segment is "" or "." or "..")
                return false;
        }

        return true;
    }

    private static (int Added, int Deleted) CountChangedLines(string hunks)
    {
        var added = 0;
        var deleted = 0;
        foreach (var line in hunks.Split('\n'))
        {
            if (line.Length == 0 || line.StartsWith("@@", StringComparison.Ordinal))
                continue;
            if (line[0] == '+')
                added++;
            else if (line[0] == '-')
                deleted++;
        }

        return (added, deleted);
    }

    private static List<string> SplitNul(string text) =>
        text.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static int CountLines(byte[] bytes)
    {
        if (bytes.Length == 0)
            return 0;
        var lines = bytes.Count(b => b == (byte)'\n');
        return bytes[^1] == (byte)'\n' ? lines : lines + 1;
    }

    private static int CountDiffLines(string? patch) =>
        patch is null ? 0 : patch.Split('\n').Count(l => l.Length > 0 && l[0] is '+' or '-');

    private static string FirstLine(string? text, string fallback)
    {
        var line = (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(line) ? fallback : line.Length > 300 ? line[..300] : line;
    }
}
