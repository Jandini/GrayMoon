using System.Text;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using LibGit2Sharp;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// <see cref="IGitRevisionReader"/>. Refs, trees and file contents are read in process; one git process reads all
/// commits of a range with their files, and one compares two commits, because rename detection has to be Git's own.
/// Every one of them names commit ids, never refs.
/// </summary>
public sealed class GitRevisionReader(
    GitProcessRunner runner, BranchRangeResolver ranges, IRepositoryAccess access, TimeProvider? timeProvider = null) : IGitRevisionReader
{
    /// <summary>The largest file whose text is shown, the same as for a diff of the working tree.</summary>
    internal const int SoftSizeLimitBytes = 5 * 1024 * 1024;

    /// <summary>
    /// The most text of both sides together, as JSON. The hub refuses a message over 10 MiB and closes the connection.
    /// </summary>
    internal const int MaxDiffJsonBytes = 8 * 1024 * 1024;

    internal const string LfsPointerPrefix = "version https://git-lfs.github.com/spec/";

    /// <summary>
    /// A partial clone lacks contents that rename detection wants, and Git would fetch them from the remote. A read stays
    /// on this computer: with this, Git fails on a missing object. Git before 2.45 does not know the variable.
    /// </summary>
    private static readonly Dictionary<string, string> NoLazyFetch = new() { ["GIT_NO_LAZY_FETCH"] = "1" };

    private readonly RecentResults<List<GitHistoryCommit>> _logs = new(timeProvider ?? TimeProvider.System);
    private readonly RecentResults<List<GitRevisionFileChange>> _comparisons = new(timeProvider ?? TimeProvider.System);

    /// <summary>Estimated size of one page as JSON, well under the limit of the hub.</summary>
    internal int PageBudgetBytes { get; init; } = 3 * 1024 * 1024;

    internal int TreePageSize { get; init; } = 5000;

    public async Task<GitBranchHistory> GetBranchHistoryAsync(string repoPath, GitBranchHistoryRequest request, CancellationToken cancellationToken)
    {
        if (request.Continuation is { } next)
            return await ReadNextPageAsync(repoPath, next, cancellationToken);

        try
        {
            var (history, shallow) = ranges.Resolve(repoPath, request, cancellationToken);
            if (history.RangeKey.Length > 0 && history.RangeKey == request.KnownRangeKey)
                return history with { NotModified = true };
            if (history.RangePolicy == GitHistoryRangePolicy.None || history.ExcludedShas.Contains(history.HeadSha!))
                return history;

            var commits = await ReadLogAsync(repoPath, history.HeadSha!, history.ExcludedShas, shallow, cancellationToken);
            var (page, following) = Paginate(commits, new GitHistoryContinuation
            {
                RangeKey = history.RangeKey,
                RangePolicy = history.RangePolicy,
                Coverage = history.Coverage,
                HeadSha = history.HeadSha!,
                ExcludedShas = history.ExcludedShas,
                SkipCommits = 0,
                SkipFiles = 0,
            });
            if (following is not null)
                _logs.Add(CacheKey(repoPath, history.RangeKey), commits, SizeOf(commits));

            return history with
            {
                Commits = page,
                Next = following,
                IntegrationMergeShas = history.RangePolicy is GitHistoryRangePolicy.ParentBranch or GitHistoryRangePolicy.MergedIntoParent
                    ? FindIntegrationMerges(commits)
                    : [],
            };
        }
        catch (GitRevisionReadException ex) when (ex.IsUnavailable)
        {
            return new GitBranchHistory { RangeKey = string.Empty, Coverage = GitHistoryCoverage.Unavailable, Reason = ex.Message };
        }
    }

    private async Task<GitBranchHistory> ReadNextPageAsync(string repoPath, GitHistoryContinuation next, CancellationToken cancellationToken)
    {
        RequireCommitId(next.HeadSha);
        foreach (var sha in next.ExcludedShas ?? throw new GitRevisionReadException("The excluded commits of the page are missing."))
            RequireCommitId(sha);
        if (next.SkipCommits < 0 || next.SkipFiles < 0)
            throw OutsideOfResult();

        // Checked for every page, also one from memory: the key must be the one of the commits the page names.
        var shallow = ranges.VerifyContinuation(repoPath, next, cancellationToken);
        var key = CacheKey(repoPath, next.RangeKey);
        if (!_logs.TryGet(key, out var commits))
            commits = await ReadLogAsync(repoPath, next.HeadSha, next.ExcludedShas, shallow, cancellationToken);

        RequireOffset(next.SkipCommits, commits.Count);
        RequireOffset(next.SkipFiles, commits.Count == 0 ? 0 : commits[next.SkipCommits].Files.Count);
        var (page, following) = Paginate(commits, next);
        if (following is null)
            _logs.Remove(key);
        else
            _logs.Add(key, commits, SizeOf(commits));

        return new GitBranchHistory
        {
            RangeKey = next.RangeKey,
            Coverage = next.Coverage,
            RangePolicy = next.RangePolicy,
            HeadSha = next.HeadSha,
            ExcludedShas = next.ExcludedShas,
            Commits = page,
            Next = following,
        };
    }

    public async Task<GitRevisionComparison> CompareAsync(string repoPath, string? fromSha, string toSha, int offset, CancellationToken cancellationToken)
    {
        RequireCommitId(toSha);
        if (fromSha is not null)
            RequireCommitId(fromSha);
        if (offset < 0)
            throw OutsideOfResult();

        RevisionRepository.Read(access, repoPath, cancellationToken, (repository, _) =>
        {
            RequireCommit(repository, toSha);
            return fromSha is null ? null : RequireCommit(repository, fromSha);
        });

        var key = CacheKey(repoPath, $"{fromSha}|{toSha}");
        if (!_comparisons.TryGet(key, out var files))
        {
            var (exit, stdout, stderr) = await GitAsync(repoPath, cancellationToken,
                "diff-tree", "-r", "-z", "--raw", "--no-abbrev", "-M", "-C", "--ignore-submodules=none", "--no-ext-diff",
                "--end-of-options", fromSha ?? EmptyTree(toSha), toSha, "--");
            if (exit != 0)
                throw Unreadable(stderr);
            files = GitHistoryParser.ParseRaw(stdout ?? string.Empty);
        }

        var page = new List<GitRevisionFileChange>();
        long size = 0;
        RequireOffset(offset, files.Count);
        var i = offset;
        for (; i < files.Count && (page.Count == 0 || size < PageBudgetBytes); i++)
        {
            page.Add(files[i]);
            size += JsonSizeOf(files[i]);
        }

        if (i < files.Count)
        {
            _comparisons.Add(key, files, files.Sum(JsonSizeOf));
            return new GitRevisionComparison { Files = page, NextOffset = i };
        }

        _comparisons.Remove(key);
        return new GitRevisionComparison { Files = page };
    }

    public Task<GitRevisionFileDiff> GetFileDiffAsync(string repoPath, string? fromSha, string toSha, string path, string? originalPath, CancellationToken cancellationToken)
    {
        RequireCommitId(toSha);
        if (fromSha is not null)
            RequireCommitId(fromSha);
        RequirePath(repoPath, path);
        if (originalPath is not null)
            RequirePath(repoPath, originalPath);

        return Task.FromResult(RevisionRepository.Read(access, repoPath, cancellationToken, (repository, ct) =>
        {
            var newSide = FindFile(RequireCommit(repository, toSha), path);
            var oldSide = fromSha is null ? null : FindFile(RequireCommit(repository, fromSha), originalPath ?? path);
            return oldSide is null && newSide is null
                ? throw new GitRevisionReadException("The file is in neither of the two commits.", errorCode: GitRevisionErrorCodes.FileMissing)
                : ReadDiff(repository, oldSide, newSide, path, originalPath, ct);
        }));
    }

    private static GitRevisionFileDiff ReadDiff(
        Repository repository, TreeEntry? oldSide, TreeEntry? newSide, string path, string? originalPath, CancellationToken ct)
    {
        var oldBlob = BlobOf(repository, oldSide);
        var newBlob = BlobOf(repository, newSide);
        var document = new GitDiffDocument
        {
            Path = path,
            OriginalPath = originalPath,
            Comparison = GitDiffComparison.Revision,
            State = GitDiffContentState.Normal,
            OriginalSizeBytes = oldBlob?.Size,
            ModifiedSizeBytes = newBlob?.Size,
            LanguageId = MonacoLanguageMapper.GetLanguageId(path),
        };
        var note = NoteFor(oldSide, newSide);
        if (oldBlob?.Size > SoftSizeLimitBytes || newBlob?.Size > SoftSizeLimitBytes)
            return WithoutContent(GitDiffContentState.TooLarge);

        var original = ReadSide(oldSide, oldBlob);
        ct.ThrowIfCancellationRequested();
        var modified = ReadSide(newSide, newBlob);
        if (original.State == GitDiffContentState.Binary || modified.State == GitDiffContentState.Binary)
            return WithoutContent(GitDiffContentState.Binary);
        if (original.State == GitDiffContentState.UnsupportedEncoding || modified.State == GitDiffContentState.UnsupportedEncoding)
            return WithoutContent(GitDiffContentState.UnsupportedEncoding);
        if (JsonSizeOf(original.Text) + JsonSizeOf(modified.Text) > MaxDiffJsonBytes)
            return WithoutContent(GitDiffContentState.TooLarge);

        if (original.Text.StartsWith(LfsPointerPrefix, StringComparison.Ordinal) || modified.Text.StartsWith(LfsPointerPrefix, StringComparison.Ordinal))
            note = "Stored with Git LFS. This is the pointer in the commit, not the content of the file.";
        else if (oldBlob is not null && newBlob is not null && oldBlob.Id != newBlob.Id && original.Text == modified.Text)
            note = "The text is the same. Only its encoding or byte order mark differs.";

        return new GitRevisionFileDiff
        {
            Document = document with
            {
                State = oldSide is null ? GitDiffContentState.NewFile : newSide is null ? GitDiffContentState.DeletedFile : GitDiffContentState.Normal,
                OriginalContent = original.Text,
                ModifiedContent = modified.Text,
            },
            Note = note,
        };

        GitRevisionFileDiff WithoutContent(GitDiffContentState state) => new() { Document = document with { State = state }, Note = note };
    }

    public Task<GitRevisionTreePage> GetTreeAsync(string repoPath, string sha, string? folderPath, int offset, CancellationToken cancellationToken)
    {
        RequireCommitId(sha);
        if (!string.IsNullOrEmpty(folderPath))
            RequirePath(repoPath, folderPath);

        return Task.FromResult(RevisionRepository.Read(access, repoPath, cancellationToken, (repository, _) =>
        {
            var commit = RequireCommit(repository, sha);
            var folder = string.IsNullOrEmpty(folderPath)
                ? commit.Tree
                : commit.Tree[folderPath] is { TargetType: TreeEntryTargetType.Tree } entry
                    ? (Tree)entry.Target
                    : throw new GitRevisionReadException($"The folder is not in commit {Short(sha)}: {folderPath}");

            RequireOffset(offset, folder.Count);
            var entries = folder.Skip(offset).Take(TreePageSize).Select(e => new GitTreeEntry { Name = e.Name, Kind = KindOf(e) }).ToList();
            var end = offset + entries.Count;
            return new GitRevisionTreePage { Entries = entries, NextOffset = end < folder.Count ? end : null };
        }));
    }

    public Task<byte[]> GetFileBytesAsync(string repoPath, string sha, string path, long maxBytes, CancellationToken cancellationToken)
    {
        RequireCommitId(sha);
        RequirePath(repoPath, path);
        return Task.FromResult(RevisionRepository.Read(access, repoPath, cancellationToken, (repository, _) =>
        {
            var entry = FindFile(RequireCommit(repository, sha), path)
                        ?? throw new GitRevisionReadException($"The file is not in commit {Short(sha)}: {path}", errorCode: GitRevisionErrorCodes.FileMissing);
            if (KindOf(entry) != GitTreeEntryKind.File)
                throw new GitRevisionReadException($"Not a regular file in commit {Short(sha)}: {path}");

            var blob = BlobOf(repository, entry)!;
            return blob.Size > maxBytes
                ? throw new GitRevisionReadException($"The file is too large to show ({blob.Size} bytes).")
                : ReadBytes(blob);
        }));
    }

    private async Task<List<GitHistoryCommit>> ReadLogAsync(
        string repoPath, string headSha, IReadOnlyList<string> excludedShas, IReadOnlySet<string> shallow, CancellationToken cancellationToken)
    {
        var (exit, stdout, stderr) = await GitAsync(repoPath, cancellationToken, GitHistoryParser.LogArguments(headSha, excludedShas));
        if (exit != 0)
        {
            throw stderr?.Contains("diff-merges", StringComparison.Ordinal) == true
                ? new GitRevisionReadException("Branch Activity needs Git 2.31 or newer.", isUnavailable: true)
                : Unreadable(stderr);
        }

        var commits = GitHistoryParser.ParseLog(stdout ?? string.Empty);
        if (shallow.Count == 0)
            return commits;

        // Git shows a commit at the boundary as if it had no parent, so its whole tree looks added.
        return commits.ConvertAll(c => shallow.Contains(c.Sha) ? c with { Files = [] } : c);
    }

    /// <summary>
    /// Every parent of a listed commit is reachable from HEAD, so one that is not listed is reachable from an excluded
    /// commit: that merge brought in the parent branch.
    /// </summary>
    private static List<string> FindIntegrationMerges(List<GitHistoryCommit> commits)
    {
        var listed = commits.Select(c => c.Sha).ToHashSet(StringComparer.Ordinal);
        return commits.Where(c => c.Parents.Skip(1).Any(p => !listed.Contains(p))).Select(c => c.Sha).ToList();
    }

    private (List<GitHistoryCommit> Commits, GitHistoryContinuation? Next) Paginate(List<GitHistoryCommit> all, GitHistoryContinuation start)
    {
        var page = new List<GitHistoryCommit>();
        long size = 0;
        for (var i = start.SkipCommits; i < all.Count; i++)
        {
            if (page.Count > 0 && size >= PageBudgetBytes)
                return (page, start with { SkipCommits = i, SkipFiles = 0 });

            var commit = all[i];
            var firstFile = i == start.SkipCommits ? start.SkipFiles : 0;
            size += HeaderSizeOf(commit);
            var lastFile = firstFile;
            while (lastFile < commit.Files.Count && (lastFile == firstFile || size < PageBudgetBytes))
                size += JsonSizeOf(commit.Files[lastFile++]);

            var isWhole = lastFile == commit.Files.Count;
            page.Add(firstFile == 0 && isWhole
                ? commit
                : commit with { Files = commit.Files.Skip(firstFile).Take(lastFile - firstFile).ToList(), FilesContinue = !isWhole });
            if (!isWhole)
                return (page, start with { SkipCommits = i, SkipFiles = lastFile });
        }

        return (page, null);
    }

    private static Commit RequireCommit(Repository repository, string sha)
    {
        var found = repository.Lookup(sha);
        // The id of a file or a folder is not a commit that is gone: it never was one.
        return found as Commit
               ?? throw new GitRevisionReadException($"Commit {Short(sha)} is not in this repository.", errorCode: found is null ? GitRevisionErrorCodes.CommitMissing : null);
    }

    /// <summary>What the commit has at a path, unless that is a folder.</summary>
    internal static TreeEntry? FindFile(Commit commit, string path) =>
        commit.Tree[path] is { } entry && entry.TargetType != TreeEntryTargetType.Tree ? entry : null;

    /// <summary>The content of a file or of a symbolic link; null for a submodule, which has none in this repository.</summary>
    internal static Blob? BlobOf(Repository repository, TreeEntry? entry) => entry switch
    {
        null or { TargetType: TreeEntryTargetType.GitLink } => null,
        _ => repository.Lookup<Blob>(entry.Target.Id) ?? throw new GitRevisionReadException("The content of the file is not in this repository."),
    };

    private static byte[] ReadBytes(Blob blob)
    {
        using var content = blob.GetContentStream();
        using var buffer = new MemoryStream();
        content.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal static (GitDiffContentState State, string Text) ReadSide(TreeEntry? entry, Blob? blob)
    {
        if (entry is null)
            return (GitDiffContentState.Normal, string.Empty);
        if (blob is null)
            return (GitDiffContentState.Normal, $"Subproject commit {entry.Target.Sha}\n");

        return TextOf(ReadBytes(blob));
    }

    internal static (GitDiffContentState State, string Text) TextOf(byte[] bytes)
    {
        if (TextFileGuard.LooksBinary(bytes))
            return (GitDiffContentState.Binary, string.Empty);

        Encoding encoding = bytes.AsSpan() switch
        {
            [0xFF, 0xFE, 0, 0, ..] => new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
            [0xFF, 0xFE, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
            [0xFE, 0xFF, ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
        };
        var mark = bytes.AsSpan().StartsWith(encoding.Preamble) ? encoding.Preamble.Length : 0;
        try
        {
            return (GitDiffContentState.Normal, encoding.GetString(bytes, mark, bytes.Length - mark));
        }
        catch (DecoderFallbackException)
        {
            return (GitDiffContentState.UnsupportedEncoding, string.Empty);
        }
    }

    private static string? NoteFor(TreeEntry? oldSide, TreeEntry? newSide)
    {
        var kinds = new[] { oldSide, newSide }.OfType<TreeEntry>().Select(KindOf).ToList();
        if (kinds.Contains(GitTreeEntryKind.Submodule))
            return "A submodule. Only the commit it points to is part of this repository.";
        return kinds.Contains(GitTreeEntryKind.Symlink) ? "A symbolic link. The text is the path it points to." : null;
    }

    internal static GitTreeEntryKind KindOf(TreeEntry entry) => entry.TargetType switch
    {
        TreeEntryTargetType.Tree => GitTreeEntryKind.Folder,
        TreeEntryTargetType.GitLink => GitTreeEntryKind.Submodule,
        _ => entry.Mode == Mode.SymbolicLink ? GitTreeEntryKind.Symlink : GitTreeEntryKind.File,
    };

    /// <summary>
    /// Replacement objects are left out because the in-process reads do not know them either: a commit id means the
    /// same commit everywhere. History is data, not progress: none of it goes to the terminal of a page.
    /// </summary>
    private async Task<(int ExitCode, string? Stdout, string? Stderr)> GitAsync(string repoPath, CancellationToken cancellationToken, params string[] arguments)
    {
        using var quiet = new CommandLineStreamScope(static _ => { });
        using var local = new GitProcessEnvironmentScope(NoLazyFetch);
        return await runner.RunAsync("git", ["--no-optional-locks", "--no-replace-objects", .. arguments], repoPath, null, cancellationToken, GitLockIntent.Read);
    }

    /// <summary>
    /// The path is checked, but the text that is looked up is the one from the request: a Git path may start or end with
    /// a space, which the validator's normalized form drops.
    /// </summary>
    internal static void RequirePath(string repoPath, string path)
    {
        if (path.Contains('\0'))
            throw new GitRevisionReadException("The path is not valid.");
        var validation = GitRepositoryPathValidator.Validate(repoPath, path);
        if (!validation.IsValid)
            throw new GitRevisionReadException(validation.ErrorMessage ?? "The path is not valid.");
    }

    private static void RequireCommitId(string? sha)
    {
        if (!GitRefArgument.IsFullCommitId(sha))
            throw new GitRevisionReadException("Not a full commit id.");
    }

    /// <summary>A later page starts at an entry of the result; only an empty result has a page that starts at its end.</summary>
    private static void RequireOffset(int offset, int count)
    {
        if (offset < 0 || (offset > 0 && offset >= count))
            throw OutsideOfResult();
    }

    private static GitRevisionReadException OutsideOfResult() => new("The page starts outside of the result.");

    /// <summary>Equal commits have equal ids in every clone, so a result belongs to the repository it was read from.</summary>
    private static string CacheKey(string repoPath, string key) => $"{RepositoryPathKey.Normalize(repoPath)}|{key}";

    /// <summary>The id of the empty tree, which Git knows without storing it, in the hash of the repository.</summary>
    private static string EmptyTree(string sha) => sha.Length == 64
        ? "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321"
        : "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    /// <summary>As JSON. In memory the parsed commits take about one and a half times as much.</summary>
    private static long SizeOf(List<GitHistoryCommit> commits) => commits.Sum(c => HeaderSizeOf(c) + c.Files.Sum(JsonSizeOf));

    private static long HeaderSizeOf(GitHistoryCommit commit) =>
        350 + commit.Parents.Count * 70 + JsonSizeOf(commit.Subject) + JsonSizeOf(commit.AuthorName);

    private static long JsonSizeOf(GitRevisionFileChange file) => 300 + JsonSizeOf(file.Path) + JsonSizeOf(file.OriginalPath);

    /// <summary>The most bytes a text can take as JSON: a character outside plain ASCII may be written as six.</summary>
    internal static long JsonSizeOf(string? text)
    {
        if (text is null)
            return 0;

        long size = text.Length;
        foreach (var c in text)
        {
            if (c is < ' ' or > '~' or '"' or '\\' or '<' or '>' or '&' or '\'' or '+' or '`')
                size += 5;
        }

        return size;
    }

    private static GitRevisionReadException Unreadable(string? stderr)
    {
        if (stderr?.Contains("lazy fetching disabled", StringComparison.Ordinal) == true)
            return new GitRevisionReadException("This is a partial clone, and a file Git needs to find renames is not on this computer.");

        var lines = stderr?.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var line = lines.FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal)) ?? lines.FirstOrDefault();
        return new GitRevisionReadException(line is null ? "Git could not read the history." : $"Git could not read the history: {line}");
    }

    private static string Short(string sha) => sha[..7];
}

/// <summary>Opens a repository in process for one read, under a lease that Feature removal can take back.</summary>
internal static class RevisionRepository
{
    /// <summary>
    /// Reads with the repository a linked worktree (every Feature checkout) belongs to as the second one; for a main
    /// checkout both are the same. libgit2 looks for the boundary of a shallow clone in the folder of the worktree, does
    /// not find it there, and then fails on the first commit whose parent was not fetched. Commits and branches are the
    /// same in both. The common folder has its own lease: a lease is refused or given at once, never waited for, so
    /// holding the one of the worktree meanwhile blocks nobody.
    /// </summary>
    public static T ReadShared<T>(IRepositoryAccess access, string repoPath, CancellationToken cancellationToken, Func<Repository, Repository, CancellationToken, T> read) =>
        Read(access, repoPath, cancellationToken, (checkout, ct) =>
        {
            var commonDirFile = Path.Combine(checkout.Info.Path, "commondir");
            if (!File.Exists(commonDirFile))
                return read(checkout, checkout, ct);

            var commonDir = Path.GetFullPath(Path.Combine(checkout.Info.Path, File.ReadAllText(commonDirFile).Trim()));
            return Read(access, commonDir, isCheckout: false, ct, (repository, both) => read(checkout, repository, both));
        });

    public static T Read<T>(IRepositoryAccess access, string repoPath, CancellationToken cancellationToken, Func<Repository, CancellationToken, T> read) =>
        Read(access, repoPath, isCheckout: true, cancellationToken, read);

    /// <param name="isCheckout">False for the common folder of a worktree: the checkout is there then, whatever that folder has.</param>
    private static T Read<T>(
        IRepositoryAccess access, string repoPath, bool isCheckout, CancellationToken cancellationToken, Func<Repository, CancellationToken, T> read)
    {
        using var lease = access.TryAcquireShared(repoPath, RepositoryAccessKind.ReadOnly) ?? throw new PathUnderRemovalException(repoPath);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Yield);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            using var repository = new Repository(repoPath);
            return read(repository, linked.Token);
        }
        catch (OperationCanceledException) when (lease.Yield.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PathUnderRemovalException(repoPath);
        }
        catch (RepositoryNotFoundException)
        {
            // libgit2 says the same of a folder that is missing or has no repository, and of a repository that is there and
            // damaged. Its text has nothing but the path, which stays on this computer.
            throw isCheckout && !WorkerRepositoryPaths.HasGitMetadata(repoPath)
                ? new GitRevisionReadException("The repository is not on this computer.", isUnavailable: true)
                : new GitRevisionReadException("Git cannot open this repository.");
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            throw new GitRevisionReadException($"The repository could not be read: {ex.Message}");
        }
    }
}

/// <summary>
/// The last few results that did not fit in one page, so the pages after the first do not run git again. Bounded in
/// number, in time and in the size of all together; a result that is gone or was too large to keep is read again.
/// </summary>
internal sealed class RecentResults<T>(TimeProvider time) where T : class
{
    private const int Capacity = 4;

    /// <summary>As JSON, about 100 MB in memory.</summary>
    internal const long MaxTotalBytes = 64 * 1024 * 1024;

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private readonly List<(string Key, T Value, long Size, ITimer Expiry)> _entries = [];

    internal int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? value)
    {
        lock (_gate)
            value = _entries.Find(e => e.Key == key).Value;
        return value is not null;
    }

    /// <summary>Keeps the result, or keeps it for longer. One that is larger than all may be together is not kept.</summary>
    public void Add(string key, T value, long size)
    {
        lock (_gate)
        {
            Remove(key);
            if (size > MaxTotalBytes)
                return;
            while (_entries.Count == Capacity || _entries.Sum(e => e.Size) + size > MaxTotalBytes)
                Remove(_entries[0].Key);
            _entries.Add((key, value, size, time.CreateTimer(_ => Expire(key, value), null, Lifetime, Timeout.InfiniteTimeSpan)));
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            var index = _entries.FindIndex(e => e.Key == key);
            if (index < 0)
                return;
            _entries[index].Expiry.Dispose();
            _entries.RemoveAt(index);
        }
    }

    private void Expire(string key, T value)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_entries.Find(e => e.Key == key).Value, value))
                Remove(key);
        }
    }
}
