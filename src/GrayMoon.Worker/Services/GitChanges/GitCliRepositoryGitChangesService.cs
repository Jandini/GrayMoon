using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitEvidence;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Native-git-CLI implementation of <see cref="IRepositoryGitChangesService"/>. Every git invocation goes
/// through <see cref="GitProcessRunner"/>'s <c>ArgumentList</c> overload (never an interpolated argument
/// string) and every path is validated with <see cref="GitRepositoryPathValidator"/> before use.
/// </summary>
public sealed class GitCliRepositoryGitChangesService(
    GitProcessRunner runner,
    IGitIgnoreService ignore,
    ILogger<GitCliRepositoryGitChangesService> logger,
    TimeProvider? timeProvider = null,
    IRepositoryAccess? access = null,
    IOptions<GitChangesOptions>? options = null)
    : IRepositoryGitChangesService
{
    private const int SoftSizeLimitBytes = 5 * 1024 * 1024;

    /// <summary>Pauses before the 2nd and 3rd staging attempt of Commit All, so files still being written get time to settle.</summary>
    private static readonly TimeSpan[] StageRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(750)];

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private readonly GitChangesOptions _options = options?.Value ?? new GitChangesOptions();

    private readonly NewFileLineCounts _newFileLines = new(timeProvider ?? TimeProvider.System, access);

    // The .git directory for a given working-directory path is static for the lifetime of this process -
    // it only changes if the repo itself is deleted/recreated or its submodule-ness changes, neither of
    // which happens without the Worker restarting (a new clone gets a fresh path). Caching it here removes
    // a second "rev-parse --git-dir" process spawn from GetStatusAsync, which runs on every debounced
    // watcher event and every monitoring-sweep renewal for every actively-watched repository. No eviction
    // beyond what the git-changes watcher lifecycle already provides is needed: a repo path that stops
    // being watched simply stops being queried, so this cache's cardinality tracks watched-repo cardinality.
    private static readonly ConcurrentDictionary<string, string> GitDirCache = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public void Forget(string repoPath) => _newFileLines.Forget(repoPath);

    public Task<GitChangeStatusResult> GetStatusAsync(string repoPath, long snapshotVersion, CancellationToken cancellationToken, bool includeLineStats = false) =>
        ReadStatusAsync(repoPath, snapshotVersion, includeLineStats ? LineCount.All : LineCount.None, cancellationToken);

    private enum LineCount
    {
        None,

        /// <summary>Without opening a new file: when one is not counted yet, the lines that are not staged have no number and no reason.</summary>
        WhatIsKnown,

        All,
    }

    private async Task<GitChangeStatusResult> ReadStatusAsync(string repoPath, long snapshotVersion, LineCount lineCount, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            // Deleted already, but the removal is not over: the read is refused like one before the delete.
            if (!string.IsNullOrWhiteSpace(repoPath) && access?.IsUnderRemoval(repoPath) == true)
            {
                throw new PathUnderRemovalException(repoPath);
            }

            return new GitChangeStatusResult { Success = false, ErrorCode = "RepositoryNotFound", ErrorMessage = "Repository not found." };
        }

        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            ["--no-optional-locks", "status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all"],
            repoPath,
            null,
            cancellationToken,
            GitLockIntent.Read);
        if (exitCode != 0)
        {
            var error = (stderr ?? stdout ?? "git status failed").Trim();
            logger.LogError("Git status failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, exitCode, error);
            return new GitChangeStatusResult { Success = false, ErrorCode = "GitStatusFailed", ErrorMessage = error };
        }

        var parsed = GitPorcelainV2Parser.Parse(stdout);
        var (isMerging, isRebasing, isCherryPicking) = await GetOperationStateAsync(repoPath, cancellationToken);
        // For everything that this scan says about files, so each folder is asked about once. Git for Windows counts the lines behind a
        // junction; on Linux the files of a folder that is a link now are deleted, and those lines are of the last commit.
        var containment = new RepositoryPathContainment(repoPath);
        // After the status: a file saved in between has the newer stamp now, and the next scan finds the same one. Before the lines are
        // counted: a file saved in between has the older stamp here, so nobody takes its count for that of the next scan.
        var (changes, refused) = GitFileStamps.Add(repoPath, parsed.Changes, access, containment, cancellationToken);
        if (refused > 0)
        {
            logger.LogDebug("The time and size of {Refused} of {Count} changed files could not be read", refused, changes.Count);
        }

        if (_options.IsAboveSnapshotLimit(parsed.Changes.Count))
        {
            // A scan with so many files is refused, so nobody would see the numbers.
            lineCount = LineCount.None;
            _newFileLines.Forget(repoPath);
        }

        var (unstaged, staged) = lineCount == LineCount.None
            ? default
            : await CountLinesAsync(repoPath, parsed.Changes, containment, mayReadNewFiles: lineCount == LineCount.All, cancellationToken);

        var snapshot = new GitChangeSnapshot
        {
            Version = snapshotVersion,
            BranchName = parsed.BranchName,
            HeadCommit = parsed.HeadCommit,
            IsDetachedHead = parsed.IsDetachedHead,
            IsUnbornBranch = parsed.IsUnbornBranch,
            IsMerging = isMerging,
            IsRebasing = isRebasing,
            IsCherryPicking = isCherryPicking,
            Changes = changes,
            ScannedAt = DateTimeOffset.UtcNow,
            Insertions = unstaged.Insertions,
            Deletions = unstaged.Deletions,
            LineStatsReason = unstaged.Reason,
            StagedInsertions = staged.Insertions,
            StagedDeletions = staged.Deletions,
            StagedLineStatsReason = staged.Reason,
        };

        return new GitChangeStatusResult { Success = true, Snapshot = snapshot };
    }

    /// <param name="Reason">Why there are no numbers, one of <see cref="GitLineStatsReasons"/>; null without numbers when they are not counted yet.</param>
    /// <param name="Detail">More about the reason, for the log.</param>
    private readonly record struct LineStats(int? Insertions, int? Deletions, string? Reason, string? Detail);

    /// <summary>
    /// The lines that are not staged, with those of the new files, and the staged ones. Each of the two has its numbers or a reason; what fails here
    /// does not fail the scan.
    /// </summary>
    private async Task<(LineStats Unstaged, LineStats Staged)> CountLinesAsync(
        string repoPath, IReadOnlyList<GitChangeEntry> changes, RepositoryPathContainment containment, bool mayReadNewFiles, CancellationToken cancellationToken)
    {
        var unstagedTask = runner.RunAsync(
            "git", ["--no-optional-locks", "diff", "--numstat", "-z"], repoPath, null, cancellationToken, GitLockIntent.Read);
        var stagedTask = runner.RunAsync(
            "git", ["--no-optional-locks", "diff", "--cached", "--numstat"], repoPath, null, cancellationToken, GitLockIntent.Read);
        // Both, also when one throws: no git process of a scan runs on after its answer.
        await Task.WhenAll(unstagedTask, stagedTask);

        var unstaged = LineStatsOf(await unstagedTask, output => GitNumstatParser.ParseNulTerminated(
            output, path => !OperatingSystem.IsWindows() || containment.GetFolderEscapeReason(Path.Combine(repoPath, path)) is null));
        var staged = LineStatsOf(await stagedTask, GitNumstatParser.Parse);
        // Git leaves new files out. They count like files that are added, and not at all when the rest has no number.
        if (unstaged.Reason is null)
        {
            var added = await _newFileLines.CountAsync(repoPath, changes, containment, mayReadNewFiles, cancellationToken);
            unstaged = added.Lines is { } lines
                ? unstaged with { Insertions = unstaged.Insertions + lines }
                : new LineStats(null, null, added.Reason, added.Detail);
        }

        if (unstaged.Reason is not null || staged.Reason is not null)
        {
            logger.LogWarning(
                "The changed lines of {RepoPath} could not be counted. Not staged: {Reason} ({Detail}). Staged: {StagedReason} ({StagedDetail})",
                repoPath, unstaged.Reason ?? "counted", unstaged.Detail, staged.Reason ?? "counted", staged.Detail);
        }

        return (unstaged, staged);
    }

    private static LineStats LineStatsOf((int ExitCode, string? Stdout, string? Stderr) numstat, Func<string?, GitNumstatTotals> parse)
    {
        if (numstat.ExitCode != 0)
        {
            return new LineStats(null, null, GitLineStatsReasons.NumstatFailed, $"exit code {numstat.ExitCode}: {numstat.Stderr?.Trim()}");
        }

        var totals = parse(numstat.Stdout);
        return new LineStats(totals.Insertions, totals.Deletions, null, null);
    }

    public async Task<GitDiffDocument> GetDiffAsync(string repoPath, GitDiffRequest request, CancellationToken cancellationToken)
    {
        var validation = GitRepositoryPathValidator.Validate(repoPath, request.Path);
        if (!validation.IsValid)
        {
            return new GitDiffDocument
            {
                Path = request.Path ?? string.Empty,
                Comparison = request.Comparison,
                State = GitDiffContentState.Error,
                ErrorMessage = validation.ErrorMessage,
            };
        }

        if (request.Comparison == GitDiffComparison.WorkingTree)
        {
            return WorkingTreeDiffReader.Read(
                access ?? throw new InvalidOperationException("The working tree is read under a lease, and there is no owner of leases."), repoPath, request, cancellationToken);
        }

        // Two commits are compared by GitRevisionReader, which never reads the index or the working tree.
        if (request.Comparison is not (GitDiffComparison.Staged or GitDiffComparison.Unstaged))
        {
            return new GitDiffDocument
            {
                Path = request.Path ?? string.Empty,
                Comparison = request.Comparison,
                State = GitDiffContentState.Error,
                ErrorMessage = "Only staged and unstaged changes can be compared here.",
            };
        }

        var relativePath = validation.NormalizedRelativePath!;
        var fullPath = validation.FullPath!;
        var languageId = MonacoLanguageMapper.GetLanguageId(relativePath);

        // The last commit has a file that was renamed in the index under its old path.
        var headPath = relativePath;
        if (request is { Comparison: GitDiffComparison.Staged, OriginalPath: not null })
        {
            var original = GitRepositoryPathValidator.Validate(repoPath, request.OriginalPath);
            if (!original.IsValid)
            {
                return new GitDiffDocument
                {
                    Path = relativePath,
                    Comparison = request.Comparison,
                    State = GitDiffContentState.Error,
                    ErrorMessage = original.ErrorMessage,
                    LanguageId = languageId,
                };
            }

            headPath = original.NormalizedRelativePath!;
        }

        // Before git compares: it follows a junction as well. The staged side is only in the object database.
        if (request.Comparison == GitDiffComparison.Unstaged && RepositoryPathContainment.GetEscapeReason(repoPath, fullPath) is { } escape)
        {
            return new GitDiffDocument
            {
                Path = relativePath,
                Comparison = request.Comparison,
                State = GitDiffContentState.Error,
                ErrorMessage = escape,
                LanguageId = languageId,
            };
        }

        if (await IsBinaryAsync(repoPath, relativePath, request.Comparison, cancellationToken) is not { } isBinary)
        {
            return new GitDiffDocument
            {
                Path = relativePath,
                Comparison = request.Comparison,
                State = GitDiffContentState.Error,
                ErrorMessage = "Git could not read the change.",
                LanguageId = languageId,
            };
        }

        if (isBinary)
        {
            var (originalSize, modifiedSize) = await GetBinarySizesAsync(repoPath, relativePath, headPath, request.Comparison, fullPath, cancellationToken);
            return new GitDiffDocument
            {
                Path = relativePath,
                Comparison = request.Comparison,
                State = GitDiffContentState.Binary,
                OriginalSizeBytes = originalSize,
                ModifiedSizeBytes = modifiedSize,
                LanguageId = languageId,
            };
        }

        string? originalContent;
        string? modifiedContent;

        if (request.Comparison == GitDiffComparison.Unstaged)
        {
            originalContent = await ShowIndexContentAsync(repoPath, relativePath, cancellationToken);
            modifiedContent = await ReadWorkingTreeContentAsync(fullPath, cancellationToken);
        }
        else
        {
            originalContent = await ShowRefContentAsync(repoPath, "HEAD", headPath, cancellationToken);
            modifiedContent = await ShowIndexContentAsync(repoPath, relativePath, cancellationToken);
        }

        if (ContainsBinaryMarker(originalContent) || ContainsBinaryMarker(modifiedContent))
        {
            return new GitDiffDocument
            {
                Path = relativePath,
                Comparison = request.Comparison,
                State = GitDiffContentState.Binary,
                OriginalSizeBytes = originalContent != null ? Encoding.UTF8.GetByteCount(originalContent) : null,
                ModifiedSizeBytes = modifiedContent != null ? Encoding.UTF8.GetByteCount(modifiedContent) : null,
                LanguageId = languageId,
            };
        }

        var originalBytes = originalContent != null ? Encoding.UTF8.GetByteCount(originalContent) : 0;
        var modifiedBytes = modifiedContent != null ? Encoding.UTF8.GetByteCount(modifiedContent) : 0;

        if (originalBytes > SoftSizeLimitBytes || modifiedBytes > SoftSizeLimitBytes
            || GitRevisionReader.JsonSizeOf(originalContent) + GitRevisionReader.JsonSizeOf(modifiedContent) > GitRevisionReader.MaxDiffJsonBytes)
        {
            return new GitDiffDocument
            {
                Path = relativePath,
                Comparison = request.Comparison,
                State = GitDiffContentState.TooLarge,
                OriginalSizeBytes = originalBytes,
                ModifiedSizeBytes = modifiedBytes,
                LanguageId = languageId,
            };
        }

        var state = originalContent == null && modifiedContent != null
            ? GitDiffContentState.NewFile
            : originalContent != null && modifiedContent == null
                ? GitDiffContentState.DeletedFile
                : GitDiffContentState.Normal;

        return new GitDiffDocument
        {
            Path = relativePath,
            Comparison = request.Comparison,
            State = state,
            OriginalContent = originalContent ?? string.Empty,
            ModifiedContent = modifiedContent ?? string.Empty,
            OriginalSizeBytes = originalBytes,
            ModifiedSizeBytes = modifiedBytes,
            LanguageId = languageId,
        };
    }

    public async Task<GitMutationResult> StageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new GitMutationResult { Success = false, ErrorCode = "RepositoryNotFound", ErrorMessage = "Repository not found." };
        }

        if (IsWholeRepositoryScope(request.Scope))
        {
            var error = await runner.WithRepoWriteLockAsync(repoPath, async ct =>
            {
                if (await GetStageRefusalAsync(repoPath, null, isNamed: false, ct) is { } refusal)
                {
                    return refusal;
                }

                var (exitCode, stdout, stderr) = await runner.RunHoldingLockAsync("git", ["add", "--all"], repoPath, null, ct);
                return exitCode == 0 ? null : new GitRefusal("StageFailed", (stderr ?? stdout ?? "git add failed").Trim());
            }, cancellationToken);
            if (error != null)
            {
                return await MutationFailureAsync(repoPath, error.ErrorCode, error.Message, nextSnapshotVersion, cancellationToken);
            }
        }
        else
        {
            var normalized = ValidateAndNormalizePaths(repoPath, request.Paths, out var pathError);
            if (pathError != null)
            {
                return new GitMutationResult { Success = false, ErrorCode = "InvalidPath", ErrorMessage = pathError };
            }

            if (normalized.Count == 0)
            {
                return new GitMutationResult { Success = false, ErrorCode = "NoPaths", ErrorMessage = "No paths to stage." };
            }

            GitStageSelection selection;
            try
            {
                var classifyStart = System.Diagnostics.Stopwatch.GetTimestamp();
                using var session = ignore.Open(repoPath);
                selection = session.SelectStageable(normalized);
                logger.LogDebug(
                    "Git ignore classification: repo={RepoPath} elapsedMs={ElapsedMs} requested={Requested} excludedUntracked={Excluded} stageable={Stageable}",
                    repoPath, (long)System.Diagnostics.Stopwatch.GetElapsedTime(classifyStart).TotalMilliseconds, normalized.Count, selection.ExcludedUntracked.Count, selection.Stageable.Count);
            }
            catch (GitIgnoreException ex)
            {
                return await MutationFailureAsync(repoPath, "StageFailed", ex.Message, nextSnapshotVersion, cancellationToken);
            }

            if (selection.ExcludedUntracked.Count > 0)
            {
                logger.LogInformation("Skipping {Count} gitignored path(s) in {RepoPath}", selection.ExcludedUntracked.Count, repoPath);
            }

            if (selection.Stageable.Count > 0)
            {
                var error = await runner.WithRepoWriteLockAsync(repoPath, async ct =>
                {
                    if (await GetStageRefusalAsync(repoPath, selection.Stageable, request.Scope == GitChangeOperationScope.ExplicitPaths, ct) is { } refusal)
                    {
                        return refusal;
                    }

                    var (there, readFailure) = await FindStillThereHoldingLockAsync(repoPath, selection.Stageable, ct);
                    if (readFailure is not null)
                    {
                        return new GitRefusal("StageFailed", readFailure);
                    }

                    if (there.Count == 0)
                    {
                        return new GitRefusal("StageFailed", "Nothing was staged: the files have changed meanwhile.");
                    }

                    var (exitCode, stdout, stderr) = await RunPathspecOperationHoldingLockAsync(repoPath, ["--literal-pathspecs", "add"], there, ct);
                    return exitCode == 0 ? null : new GitRefusal("StageFailed", (stderr ?? stdout ?? "git add failed").Trim());
                }, cancellationToken);
                if (error != null)
                {
                    return await MutationFailureAsync(repoPath, error.ErrorCode, error.Message, nextSnapshotVersion, cancellationToken);
                }
            }
        }

        return await MutationSuccessAsync(repoPath, nextSnapshotVersion, cancellationToken);
    }

    public async Task<GitMutationResult> UnstageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new GitMutationResult { Success = false, ErrorCode = "RepositoryNotFound", ErrorMessage = "Repository not found." };
        }

        if (IsWholeRepositoryScope(request.Scope))
        {
            if (await UnstageAsync(repoPath, null, cancellationToken) is { } error)
            {
                return await MutationFailureAsync(repoPath, error.ErrorCode, error.Message, nextSnapshotVersion, cancellationToken);
            }
        }
        else
        {
            var normalized = ValidateAndNormalizePaths(repoPath, request.Paths, out var pathError);
            if (pathError != null)
            {
                return new GitMutationResult { Success = false, ErrorCode = "InvalidPath", ErrorMessage = pathError };
            }

            if (normalized.Count == 0)
            {
                return new GitMutationResult { Success = false, ErrorCode = "NoPaths", ErrorMessage = "No paths to unstage." };
            }

            if (await UnstageAsync(repoPath, normalized, cancellationToken) is { } error)
            {
                return await MutationFailureAsync(repoPath, error.ErrorCode, error.Message, nextSnapshotVersion, cancellationToken);
            }
        }

        return await MutationSuccessAsync(repoPath, nextSnapshotVersion, cancellationToken);
    }

    public async Task<GitMutationResult> DiscardAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new GitMutationResult { Success = false, ErrorCode = "RepositoryNotFound", ErrorMessage = "Repository not found." };
        }

        // Each is compared with what git lists, and never given to git.
        ValidateAndNormalizePaths(repoPath, request.ConfirmedPaths, out var confirmedError);
        if (confirmedError != null)
        {
            return new GitMutationResult { Success = false, ErrorCode = "InvalidPath", ErrorMessage = confirmedError };
        }

        if (IsWholeRepositoryScope(request.Scope))
        {
            var error = await runner.WithRepoWriteLockAsync(repoPath, async ct =>
            {
                var plan = await LinkGuard(repoPath).PrepareDiscardOfEverythingAsync(ConfirmedFiles.Of(request.ConfirmedPaths), ct);
                if (plan.Refusal is not null)
                {
                    return plan.Refusal;
                }

                var (cleanExit, cleanOut, cleanErr) = request.ConfirmedPaths is null
                    ? await runner.RunHoldingLockAsync("git", ["clean", "-f", "-d"], repoPath, null, ct)
                    : await RunBoundedBatchesHoldingLockAsync(repoPath, ["--literal-pathspecs", "clean", "-f", "-d"], plan.NewFiles, ct);
                if (cleanExit != 0)
                {
                    return WithDeleted(repoPath, (cleanErr ?? cleanOut ?? "git clean failed").Trim(), plan.RemovedLinks, plan.NewFiles);
                }

                if (request.ConfirmedPaths is not null)
                {
                    RemoveEmptyFolders(repoPath, plan.NewFiles);
                }

                if (plan.Restore.Count == 0)
                {
                    return null;
                }

                var (restoreExit, restoreOut, restoreErr) = await RunPathspecOperationHoldingLockAsync(repoPath, ["--literal-pathspecs", "restore"], plan.Restore, ct);
                return restoreExit == 0
                    ? null
                    : WithDeleted(repoPath, (restoreErr ?? restoreOut ?? "git restore failed").Trim(), plan.RemovedLinks, plan.NewFiles);
            }, cancellationToken);
            if (error != null)
            {
                return await MutationFailureAsync(repoPath, "DiscardFailed", error, nextSnapshotVersion, cancellationToken);
            }
        }
        else
        {
            var normalized = ValidateAndNormalizePaths(repoPath, request.Paths, out var pathError);
            if (pathError != null)
            {
                return new GitMutationResult { Success = false, ErrorCode = "InvalidPath", ErrorMessage = pathError };
            }

            if (normalized.Count == 0)
            {
                return new GitMutationResult { Success = false, ErrorCode = "NoPaths", ErrorMessage = "No paths to discard." };
            }

            var error = await runner.WithRepoWriteLockAsync(repoPath, async ct =>
            {
                var confirmed = request.Scope == GitChangeOperationScope.ExplicitPaths
                    ? ConfirmedFiles.Of([.. request.Paths.Select(p => p.Replace('\\', '/'))])
                    : ConfirmedFiles.Of(request.ConfirmedPaths);
                var (changes, classifyError) = await ListUnstagedAsync(repoPath, normalized, confirmed, ct);
                if ((classifyError ?? LinkGuard(repoPath).GetDiscardRefusal(changes)) is { } refusal)
                {
                    return refusal;
                }

                var trackedPaths = changes.Where(c => c.IsTracked).Select(c => c.Path).ToList();
                var untrackedPaths = changes.Where(c => !c.IsTracked).Select(c => c.Path).ToList();

                if (untrackedPaths.Count > 0)
                {
                    var (cleanExit, cleanOut, cleanErr) = await RunBoundedBatchesHoldingLockAsync(repoPath, ["--literal-pathspecs", "clean", "-f", "-d"], untrackedPaths, ct);
                    if (cleanExit != 0)
                    {
                        return WithDeleted(repoPath, (cleanErr ?? cleanOut ?? "git clean failed").Trim(), [], untrackedPaths);
                    }
                }

                if (trackedPaths.Count > 0)
                {
                    var (restoreExit, restoreOut, restoreErr) = await RunPathspecOperationHoldingLockAsync(repoPath, ["--literal-pathspecs", "restore"], trackedPaths, ct);
                    if (restoreExit != 0)
                    {
                        return WithDeleted(repoPath, (restoreErr ?? restoreOut ?? "git restore failed").Trim(), [], untrackedPaths);
                    }
                }

                return null;
            }, cancellationToken);
            if (error != null)
            {
                return await MutationFailureAsync(repoPath, "DiscardFailed", error, nextSnapshotVersion, cancellationToken);
            }
        }

        return await MutationSuccessAsync(repoPath, nextSnapshotVersion, cancellationToken);
    }

    public async Task<GitCommitResult> CommitAsync(string repoPath, GitCommitOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new GitCommitResult { Success = false, ErrorCode = "RepositoryNotFound", ErrorMessage = "Repository not found." };
        }

        if (string.IsNullOrWhiteSpace(request.CommitMessage))
        {
            return new GitCommitResult { Success = false, ErrorCode = "EmptyMessage", ErrorMessage = "Commit message is required." };
        }

        logger.LogInformation(
            "Git commit starting for {RepoPath}: StageAllFirst={StageAllFirst}",
            repoPath, request.StageAllFirst);

        // Hold the write lock across stage + verify + commit so a concurrent mutation cannot
        // unstage/partially restage between add and commit (and so Commit All's re-add retries
        // see a stable index). Nested git calls use RunHoldingLockAsync to avoid deadlock.
        return await runner.WithRepoWriteLockAsync(repoPath, async ct =>
        {
            var refusal = request.StageAllFirst
                ? await StageAllForCommitAsync(repoPath, ct)
                : await ConflictGuard(repoPath).GetCommitRefusalAsync("CommitFailed", ct);
            if (refusal != null)
            {
                logger.LogWarning("Nothing was committed in {RepoPath}: {ErrorCode} {ErrorMessage}", repoPath, refusal.ErrorCode, refusal.Message);
                var snapshot = await TryGetSnapshotAsync(repoPath, nextSnapshotVersion, ct);
                return new GitCommitResult
                {
                    Success = false,
                    ErrorCode = refusal.ErrorCode,
                    ErrorMessage = refusal.Message,
                    Snapshot = snapshot,
                };
            }

            var (stagedExit, _, _) = await runner.RunHoldingLockAsync(
                "git", ["diff", "--cached", "--quiet"], repoPath, null, ct);
            if (stagedExit == 0)
            {
                var snapshot = await TryGetSnapshotAsync(repoPath, nextSnapshotVersion, ct);
                return new GitCommitResult
                {
                    Success = false,
                    ErrorCode = "NothingStaged",
                    ErrorMessage = "No staged changes to commit.",
                    Snapshot = snapshot,
                };
            }

            var messageBytes = Encoding.UTF8.GetBytes(NormalizeCommitMessage(request.CommitMessage));
            var (commitExit, commitOut, commitErr) = await runner.RunHoldingLockAsync(
                "git", ["commit", "-F", "-"], repoPath, messageBytes, ct);
            if (commitExit != 0)
            {
                var snapshot = await TryGetSnapshotAsync(repoPath, nextSnapshotVersion, ct);
                var error = (commitErr ?? commitOut ?? "git commit failed").Trim();
                logger.LogError("Git commit failed for {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", repoPath, commitExit, error);
                return new GitCommitResult { Success = false, ErrorCode = "CommitFailed", ErrorMessage = error, Snapshot = snapshot };
            }

            var commitSha = await GetHeadCommitShaAsyncHoldingLockAsync(repoPath, ct);
            var parentSha = await GetSingleParentShaHoldingLockAsync(repoPath, commitSha, ct);
            var finalSnapshot = await TryGetSnapshotAsync(repoPath, nextSnapshotVersion, ct);
            logger.LogInformation("Git commit completed for {RepoPath}: {CommitSha}", repoPath, commitSha);
            return new GitCommitResult { Success = true, CommitSha = commitSha, ParentSha = parentSha, Snapshot = finalSnapshot };
        }, cancellationToken);
    }

    /// <summary>
    /// <c>git add --all</c>, then confirm the working tree has no remaining unstaged tracked edits
    /// or untracked files. Retries a few times under the caller's write lock, with a pause between attempts,
    /// so a large Commit All is not left half-staged when files are still settling (or the first add only
    /// partially caught up). A submodule with modified or untracked content inside it cannot be staged from
    /// this repository and never settles, so that case fails at once with its own message instead of being
    /// retried. A file in conflict is not staged: that would mark it as solved (<see cref="GitConflictGuard"/>).
    /// Returns null on success, or why it stopped.
    /// </summary>
    private async Task<GitRefusal?> StageAllForCommitAsync(string repoPath, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        string? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            // Each time: a link or a conflict can come in the pause before another attempt.
            const string stagedAlready = "Nothing was committed. Other changes are staged already.";
            if (await ConflictGuard(repoPath).GetCommitRefusalAsync(
                "StageFailed", cancellationToken, attempt == 1 ? GitConflictGuard.NothingCommitted : stagedAlready) is { } conflictRefusal)
            {
                return conflictRefusal;
            }

            if (await LinkGuard(repoPath).GetStageRefusalAsync(
                null, cancellationToken, attempt == 1 ? GitLinkGuard.NothingStaged : stagedAlready) is { } linkRefusal)
            {
                return new GitRefusal("StageFailed", linkRefusal);
            }

            var (addExit, addOut, addErr) = await runner.RunHoldingLockAsync(
                "git", ["add", "--all"], repoPath, null, cancellationToken);
            if (addExit != 0)
            {
                return new GitRefusal("StageFailed", (addErr ?? addOut ?? "git add failed").Trim());
            }

            var remaining = await GetRemainingWorktreeChangesAsync(repoPath, cancellationToken);
            if (remaining is { Count: 0 })
            {
                if (attempt > 1)
                {
                    logger.LogInformation(
                        "Commit All staging settled for {RepoPath} on attempt {Attempt}",
                        repoPath, attempt);
                }

                return null;
            }

            var dirtySubmodules = remaining?.Where(c => c.IsSubmodule).Select(c => c.Path).ToList() ?? [];
            if (remaining is { Count: > 0 } && dirtySubmodules.Count == remaining.Count)
            {
                logger.LogWarning(
                    "Commit All cannot stage {RepoPath}: submodule(s) with modified or untracked content: {Submodules}",
                    repoPath, string.Join(", ", dirtySubmodules));
                return new GitRefusal("StageFailed", DirtySubmoduleMessage(dirtySubmodules));
            }

            lastError = dirtySubmodules.Count > 0
                ? "Working tree still had unstaged or untracked changes after git add --all. " + DirtySubmoduleMessage(dirtySubmodules)
                : "Working tree still had unstaged or untracked changes after git add --all.";
            logger.LogWarning(
                "Commit All staging still dirty for {RepoPath} after attempt {Attempt} of {MaxAttempts}; retrying git add --all",
                repoPath, attempt, maxAttempts);

            if (attempt < maxAttempts)
            {
                await Task.Delay(StageRetryDelays[attempt - 1], _time, cancellationToken);
            }
        }

        return new GitRefusal("StageFailed", lastError!);
    }

    private static string DirtySubmoduleMessage(IReadOnlyList<string> submodulePaths) =>
        "Submodule " + string.Join(", ", submodulePaths)
        + " has modified or untracked files inside it, which cannot be committed from this repository. "
        + "Commit or discard the changes inside the submodule first.";

    /// <summary>Entries still changed in the working tree after the add, or null when git status itself failed (treated as not settled).</summary>
    private async Task<IReadOnlyList<GitChangeEntry>?> GetRemainingWorktreeChangesAsync(string repoPath, CancellationToken cancellationToken)
    {
        // Match the UI's "Changed" notion: any porcelain worktree/untracked entry after add --all.
        var (exitCode, stdout, _) = await runner.RunHoldingLockAsync(
            "git",
            ["--no-optional-locks", "status", "--porcelain=v2", "-z", "--untracked-files=all"],
            repoPath,
            null,
            cancellationToken);
        if (exitCode != 0)
        {
            return null;
        }

        return GitPorcelainV2Parser.Parse(stdout).Changes.Where(c => c.IsChanged).ToList();
    }

    private async Task<string?> GetHeadCommitShaAsyncHoldingLockAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, _) = await runner.RunHoldingLockAsync(
            "git", ["rev-parse", "HEAD"], repoPath, null, cancellationToken);
        if (exitCode != 0)
        {
            return null;
        }

        var sha = (stdout ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>
    /// The parent of a commit that has exactly one; null for a first commit, a merge commit, or a failed read. Read from
    /// the commit itself, whose parents never change. The caller holds the write lock of the repository.
    /// </summary>
    private async Task<string?> GetSingleParentShaHoldingLockAsync(string repoPath, string? commitSha, CancellationToken cancellationToken)
    {
        if (!GitEvidenceCollector.IsObjectId(commitSha))
        {
            return null;
        }

        var (exitCode, stdout, stderr) = await runner.RunHoldingLockAsync(
            "git", ["rev-list", "--parents", "-n", "1", commitSha!, "--"], repoPath, null, cancellationToken);
        if (exitCode != 0)
        {
            logger.LogWarning("The parents of commit {CommitSha} could not be read in {RepoPath}. ExitCode={ExitCode}, Stderr={Stderr}", commitSha, repoPath, exitCode, stderr);
            return null;
        }

        // The commit itself, then its parents.
        var commits = (stdout ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return commits.Length == 2 && GitEvidenceCollector.IsObjectId(commits[1]) ? commits[1] : null;
    }

    private static bool IsWholeRepositoryScope(GitChangeOperationScope scope) =>
        scope is GitChangeOperationScope.Repository or GitChangeOperationScope.EntireSection;

    private GitLinkGuard LinkGuard(string repoPath) =>
        new(repoPath, (arguments, ct) => runner.RunHoldingLockAsync("git", arguments, repoPath, null, ct));

    private GitConflictGuard ConflictGuard(string repoPath) =>
        new((arguments, ct) => runner.RunHoldingLockAsync("git", arguments, repoPath, null, ct));

    /// <summary>The caller holds the write lock of the repository.</summary>
    /// <param name="paths">What is staged, files and folders; null for everything.</param>
    /// <param name="isNamed"><see cref="GitConflictGuard.GetStageRefusalAsync"/></param>
    private async Task<GitRefusal?> GetStageRefusalAsync(string repoPath, IReadOnlyList<string>? paths, bool isNamed, CancellationToken cancellationToken)
    {
        if (await ConflictGuard(repoPath).GetStageRefusalAsync(paths, isNamed, "StageFailed", cancellationToken) is { } conflict)
        {
            return conflict;
        }

        return await LinkGuard(repoPath).GetStageRefusalAsync(paths, cancellationToken) is { } link ? new GitRefusal("StageFailed", link) : null;
    }

    /// <param name="paths">What is unstaged, files and folders; null for everything.</param>
    /// <returns>Why it was not unstaged, or null.</returns>
    private Task<GitRefusal?> UnstageAsync(string repoPath, IReadOnlyList<string>? paths, CancellationToken cancellationToken) =>
        runner.WithRepoWriteLockAsync(repoPath, async ct =>
        {
            if (await ConflictGuard(repoPath).GetUnstageRefusalAsync(paths, "UnstageFailed", ct) is { } refusal)
            {
                return refusal;
            }

            var (exitCode, stdout, stderr) = paths is null
                ? await UnstageAllHoldingLockAsync(repoPath, ct)
                : await UnstagePathsHoldingLockAsync(repoPath, paths, ct);
            return exitCode == 0 ? null : new GitRefusal("UnstageFailed", (stderr ?? stdout ?? "git restore failed").Trim());
        }, cancellationToken);

    /// <summary>
    /// The paths, files and folders, that "git add" still finds: on the disk, or in the index when they were deleted. The list of the page is as old as the last
    /// scan, and for one path that is gone since Git refuses all of them ("pathspec did not match any files"). The caller holds the write lock of the repository.
    /// </summary>
    private async Task<(IReadOnlyList<string> Paths, string? Failure)> FindStillThereHoldingLockAsync(
        string repoPath, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var missing = paths.Where(path => !IsOnDisk(Path.Combine(repoPath, path))).ToHashSet(StringComparer.Ordinal);
        if (missing.Count == 0)
        {
            return (paths, null);
        }

        var (exitCode, stdout, stderr) = await runner.RunHoldingLockAsync("git", ["ls-files", "--cached", "-z"], repoPath, null, cancellationToken);
        if (exitCode != 0)
        {
            return ([], (stderr ?? stdout ?? "git ls-files failed").Trim());
        }

        // With their folders, up to one that is there already. In the case that Git knows: it does not find another one.
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in (stdout ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = file;
            while (known.Add(path) && path.LastIndexOf('/') is > 0 and var slash)
            {
                path = path[..slash];
            }
        }

        missing.RemoveWhere(path => known.Contains(path.TrimEnd('/')));
        return ([.. paths.Where(path => !missing.Contains(path))], null);

        // A link that leads to nothing is there too.
        static bool IsOnDisk(string path) => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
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
        {
            return result;
        }

        // Older git (< 2.25) does not support --pathspec-from-file; fall back to bounded, char-count-limited
        // plain argument batches so a single invocation never exceeds Windows command-line length limits.
        if (!IsUnknownOptionError(result.Stderr, result.Stdout))
        {
            return result;
        }

        return await RunBoundedBatchesHoldingLockAsync(repoPath, commandPrefix, paths, cancellationToken);
    }

    /// <summary>The caller holds the write lock of the repository.</summary>
    private async Task<(int ExitCode, string? Stdout, string? Stderr)> UnstagePathsHoldingLockAsync(
        string repoPath,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var stdinBytes = GitPathspecStdinWriter.BuildNulDelimitedUtf8(paths);
        var result = await runner.RunHoldingLockAsync(
            "git",
            ["--literal-pathspecs", "restore", "--staged", "--pathspec-from-file=-", "--pathspec-file-nul"],
            repoPath,
            stdinBytes,
            cancellationToken);

        if (result.ExitCode == 0)
        {
            return result;
        }

        // `restore` fails on an unborn branch (no HEAD to restore from); `reset` clears the index safely
        // even when HEAD does not exist yet, and also supports --pathspec-from-file as a compatibility path.
        var freshStdinBytes = GitPathspecStdinWriter.BuildNulDelimitedUtf8(paths);
        var resetResult = await runner.RunHoldingLockAsync(
            "git",
            ["--literal-pathspecs", "reset", "--pathspec-from-file=-", "--pathspec-file-nul"],
            repoPath,
            freshStdinBytes,
            cancellationToken);

        if (resetResult.ExitCode == 0 || !IsUnknownOptionError(resetResult.Stderr, resetResult.Stdout))
        {
            return resetResult;
        }

        return await RunBoundedBatchesHoldingLockAsync(repoPath, ["--literal-pathspecs", "reset"], paths, cancellationToken);
    }

    /// <summary>The caller holds the write lock of the repository.</summary>
    private async Task<(int ExitCode, string? Stdout, string? Stderr)> UnstageAllHoldingLockAsync(string repoPath, CancellationToken cancellationToken)
    {
        var result = await runner.RunHoldingLockAsync("git", ["restore", "--staged", ":/"], repoPath, null, cancellationToken);
        if (result.ExitCode == 0)
        {
            return result;
        }

        // Unborn branch (no HEAD yet) - `git reset` with no arguments clears the index safely in that case too.
        return await runner.RunHoldingLockAsync("git", ["reset"], repoPath, null, cancellationToken);
    }

    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunBoundedBatchesHoldingLockAsync(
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
        var text = ((stderr ?? string.Empty) + " " + (stdout ?? string.Empty));
        return text.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unrecognized argument", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<GitMutationResult> MutationFailureAsync(string repoPath, string errorCode, string errorMessage, long nextSnapshotVersion, CancellationToken cancellationToken)
    {
        logger.LogError("Git changes mutation failed for {RepoPath}: {ErrorCode} {ErrorMessage}", repoPath, errorCode, errorMessage);
        var snapshot = await TryGetSnapshotAsync(repoPath, nextSnapshotVersion, cancellationToken);
        return new GitMutationResult { Success = false, ErrorCode = errorCode, ErrorMessage = errorMessage, Snapshot = snapshot };
    }

    private async Task<GitMutationResult> MutationSuccessAsync(string repoPath, long nextSnapshotVersion, CancellationToken cancellationToken)
    {
        var snapshot = await TryGetSnapshotAsync(repoPath, nextSnapshotVersion, cancellationToken);
        return new GitMutationResult { Success = true, Snapshot = snapshot };
    }

    /// <summary>The state after an action. A person waits for it, and the count of new files can take half a minute: the App asks for that afterwards.</summary>
    private async Task<GitChangeSnapshot?> TryGetSnapshotAsync(string repoPath, long snapshotVersion, CancellationToken cancellationToken)
    {
        var result = await ReadStatusAsync(repoPath, snapshotVersion, LineCount.WhatIsKnown, cancellationToken);
        return result.Success ? result.Snapshot : null;
    }

    private static IReadOnlyList<string> ValidateAndNormalizePaths(string repoPath, IReadOnlyList<string>? paths, out string? error)
    {
        error = null;
        if (paths == null || paths.Count == 0)
        {
            return [];
        }

        var normalized = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            var validation = GitRepositoryPathValidator.Validate(repoPath, path);
            if (!validation.IsValid)
            {
                error = validation.ErrorMessage;
                return [];
            }

            normalized.Add(validation.NormalizedRelativePath!);
        }

        return normalized;
    }

    /// <summary>
    /// The unstaged changes of the given (already-validated) paths: worktree edits and deletes to restore from the index, and new
    /// files to delete. A file with a conflict among them is an error, as for the whole repository.
    /// </summary>
    /// <param name="confirmed">The only ones of them that are taken; null for all. A conflict refuses whether it is one of them or not.</param>
    private async Task<(IReadOnlyList<GitChangeEntry> Changes, string? Error)> ListUnstagedAsync(
        string repoPath, IReadOnlyList<string> paths, ConfirmedFiles? confirmed, CancellationToken cancellationToken)
    {
        var changes = new List<GitChangeEntry>();
        foreach (var batch in GitPathspecStdinWriter.BuildBoundedBatches(paths))
        {
            if (await AddAsync(batch) is { } error)
            {
                return ([], error);
            }
        }

        if (confirmed is null)
        {
            return (changes, GitLinkGuard.GetConflictRefusal(changes));
        }

        // Git finds the old path of a renamed file only when it looks at both, and a page names the new one.
        if (changes.Exists(c => c is { IsTracked: true, WorktreeChange: GitChangeKind.Added }))
        {
            var named = changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
            changes.Clear();
            if (await AddAsync([]) is { } error)
            {
                return ([], error);
            }

            changes.RemoveAll(c => !named.Contains(c.Path));
        }

        var taken = confirmed.Take(changes);
        return (taken, GitLinkGuard.GetConflictRefusal(changes) ?? confirmed.GetNothingLeftRefusal(taken));

        async Task<string?> AddAsync(IReadOnlyList<string> pathspecs)
        {
            var (exitCode, stdout, stderr) = await runner.RunAsync(
                "git",
                ["--no-optional-locks", "--literal-pathspecs", "status", "--porcelain=v2", "-z", "--untracked-files=all", "--", .. pathspecs],
                repoPath, null, cancellationToken, GitLockIntent.Read);
            if (exitCode != 0)
            {
                return (stderr ?? stdout ?? "git status failed").Trim();
            }

            changes.AddRange(GitPorcelainV2Parser.Parse(stdout).Changes.Where(c => c.IsConflicted || c.WorktreeChange != GitChangeKind.None));
            return null;
        }
    }

    /// <summary>
    /// Git clean takes the folders of new files with them only when it is given the folder. Here it is given files, so the folders that are empty
    /// now go afterwards. Best effort: git lists no empty folder, and one that another program holds open stays.
    /// </summary>
    private void RemoveEmptyFolders(string repoPath, IReadOnlyList<string> deletedFiles)
    {
        foreach (var path in deletedFiles)
        {
            for (var end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
            {
                var folder = new DirectoryInfo(Path.Combine(repoPath, path[..end]));
                try
                {
                    if (!folder.Exists)
                    {
                        continue;
                    }

                    if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || folder.EnumerateFileSystemInfos().Any())
                    {
                        break;
                    }

                    folder.Delete(recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "The empty folder {Folder} stays", folder.FullName);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The error of a discard with what cannot be brought back any more. Which of the tracked files were restored is not known; the list
    /// of changes shows them.
    /// </summary>
    private static string WithDeleted(string repoPath, string error, IReadOnlyList<string> removedLinks, IReadOnlyList<string> newFiles)
    {
        const int maxNames = 5;
        static string Named(string what, IReadOnlyList<string> paths) =>
            $"{paths.Count} {what}{(paths.Count == 1 ? "" : "s")} ({string.Join(", ", paths.Take(maxNames))}{(paths.Count > maxNames ? $" and {paths.Count - maxNames} more" : "")})";

        var deleted = newFiles.Where(path => !Path.Exists(Path.Combine(repoPath, path))).ToList();
        var parts = new List<string>();
        if (removedLinks.Count > 0)
        {
            parts.Add(Named("link", removedLinks));
        }

        if (deleted.Count > 0)
        {
            parts.Add(Named("new file", deleted));
        }

        return parts.Count == 0 ? error : $"{error.TrimEnd('.')}. Already deleted: {string.Join(", ", parts)}.";
    }

    private async Task<(bool IsMerging, bool IsRebasing, bool IsCherryPicking)> GetOperationStateAsync(string repoPath, CancellationToken cancellationToken)
    {
        var gitDir = await ResolveGitDirAsync(repoPath, cancellationToken);
        if (gitDir == null)
        {
            return (false, false, false);
        }

        var isMerging = File.Exists(Path.Combine(gitDir, "MERGE_HEAD"));
        var isCherryPicking = File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD"));
        var isRebasing = Directory.Exists(Path.Combine(gitDir, "rebase-merge")) || Directory.Exists(Path.Combine(gitDir, "rebase-apply"));

        return (isMerging, isRebasing, isCherryPicking);
    }

    private async Task<string?> ResolveGitDirAsync(string repoPath, CancellationToken cancellationToken)
    {
        var cacheKey = GitChangesSnapshotCache.NormalizeKey(repoPath);
        if (GitDirCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var (exitCode, stdout, _) = await runner.RunAsync("git", ["--no-optional-locks", "rev-parse", "--git-dir"], repoPath, null, cancellationToken, GitLockIntent.Read);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var gitDir = stdout.Trim();
        var resolved = Path.IsPathRooted(gitDir) ? gitDir : Path.GetFullPath(Path.Combine(repoPath, gitDir));
        GitDirCache[cacheKey] = resolved;
        return resolved;
    }

    /// <summary>Null when git could not compare, for example because the repository is gone.</summary>
    private async Task<bool?> IsBinaryAsync(string repoPath, string relativePath, GitDiffComparison comparison, CancellationToken cancellationToken)
    {
        string[] args = comparison == GitDiffComparison.Staged
            ? ["--no-optional-locks", "--literal-pathspecs", "diff", "--cached", "--numstat", "--", relativePath]
            : ["--no-optional-locks", "--literal-pathspecs", "diff", "--numstat", "--", relativePath];

        var (exitCode, stdout, _) = await runner.RunAsync("git", args, repoPath, null, cancellationToken, GitLockIntent.Read);
        if (exitCode != 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        // git numstat reports "-\t-\t<path>" for binary files.
        return stdout.TrimStart().StartsWith("-\t-\t", StringComparison.Ordinal);
    }

    private async Task<(long? OriginalSize, long? ModifiedSize)> GetBinarySizesAsync(
        string repoPath,
        string relativePath,
        string headPath,
        GitDiffComparison comparison,
        string fullPath,
        CancellationToken cancellationToken)
    {
        long? originalSize = comparison == GitDiffComparison.Staged
            ? await GetBlobSizeAsync(repoPath, $"HEAD:{headPath}", cancellationToken)
            : await GetBlobSizeAsync(repoPath, $":0:{relativePath}", cancellationToken);

        long? modifiedSize = comparison == GitDiffComparison.Staged
            ? await GetBlobSizeAsync(repoPath, $":0:{relativePath}", cancellationToken)
            : (File.Exists(fullPath) ? new FileInfo(fullPath).Length : null);

        return (originalSize, modifiedSize);
    }

    private async Task<long?> GetBlobSizeAsync(string repoPath, string objectSpec, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, _) = await runner.RunAsync("git", ["--no-optional-locks", "cat-file", "-s", objectSpec], repoPath, null, cancellationToken, GitLockIntent.Read);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        return long.TryParse(stdout.Trim(), out var size) ? size : null;
    }

    private async Task<string?> ShowIndexContentAsync(string repoPath, string relativePath, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, _) = await runner.RunAsync("git", ["--no-optional-locks", "show", $":0:{relativePath}"], repoPath, null, cancellationToken, GitLockIntent.Read);
        return exitCode == 0 ? stdout ?? string.Empty : null;
    }

    private async Task<string?> ShowRefContentAsync(string repoPath, string refName, string relativePath, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, _) = await runner.RunAsync("git", ["--no-optional-locks", "show", $"{refName}:{relativePath}"], repoPath, null, cancellationToken, GitLockIntent.Read);
        return exitCode == 0 ? stdout ?? string.Empty : null;
    }

    private static async Task<string?> ReadWorkingTreeContentAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(fullPath))
        {
            return null;
        }

        return await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken);
    }

    private static bool ContainsBinaryMarker(string? content) => content != null && content.Contains('\0');

    private async Task<string?> GetHeadCommitShaAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, _) = await runner.RunAsync("git", ["rev-parse", "HEAD"], repoPath, null, cancellationToken);
        return exitCode == 0 ? stdout?.Trim() : null;
    }

    private static string NormalizeCommitMessage(string commitMessage) =>
        commitMessage.Replace("\r\n", "\n").Replace("\r", "\n").TrimEnd();
}
