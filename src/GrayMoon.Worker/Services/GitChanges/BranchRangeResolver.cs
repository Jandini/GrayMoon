using System.Security.Cryptography;
using System.Text;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using LibGit2Sharp;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>Which commits belong to a checkout, before any of them is read.</summary>
/// <param name="History">The first page without its commits.</param>
/// <param name="ShallowShas">Every commit at the boundary of a shallow clone; empty for a full one.</param>
public sealed record ResolvedRange(GitBranchHistory History, IReadOnlySet<string> ShallowShas);

/// <summary>
/// Decides which commits belong to a checkout: those reachable from HEAD and not from the excluded commits. It reads
/// refs and commits in process and starts no git process, so asking again whether anything changed costs almost
/// nothing. The upstream of the checked-out branch is never read: a push must not change the answer.
/// </summary>
public sealed class BranchRangeResolver(IRepositoryAccess access)
{
    private const string HeadsPrefix = "refs/heads/";
    private const string OriginPrefix = "refs/remotes/origin/";

    /// <summary>How many first-parent commits of the default branch a new window shows.</summary>
    internal int RecentWindowSize { get; init; } = 200;

    /// <summary>How far that window may grow before its anchor moves.</summary>
    internal int RecentWindowLimit { get; init; } = 400;

    public ResolvedRange Resolve(string repoPath, GitBranchHistoryRequest request, CancellationToken cancellationToken) =>
        RevisionRepository.ReadShared(access, repoPath, cancellationToken, (checkout, repository, ct) => Resolve(checkout, repository, request, ct));

    /// <summary>The boundary of a shallow clone, for a later page of a range that was resolved before.</summary>
    /// <exception cref="GitRevisionReadException">The key is not the one of the range the page names.</exception>
    internal IReadOnlySet<string> VerifyContinuation(string repoPath, GitHistoryContinuation page, CancellationToken cancellationToken)
    {
        var shallow = RevisionRepository.ReadShared(access, repoPath, cancellationToken, static (_, repository, _) => ReadShallowShas(repository));
        return page.RangeKey == KeyOf(page.RangePolicy, page.Coverage, page.HeadSha, page.ExcludedShas, shallow)
            ? shallow
            : throw new GitRevisionReadException("The history changed while it was read.");
    }

    /// <param name="checkout">Has HEAD and the state of an operation in progress.</param>
    /// <param name="repository">Has the commits and the branches; see <see cref="RevisionRepository.ReadShared"/>.</param>
    private ResolvedRange Resolve(Repository checkout, Repository repository, GitBranchHistoryRequest request, CancellationToken ct)
    {
        // From the HEAD reference itself, so an unborn branch still has its name. In a linked worktree this is that
        // worktree's own HEAD.
        var headRef = checkout.Refs.Head;
        var branch = headRef is SymbolicReference && headRef.TargetIdentifier.StartsWith(HeadsPrefix, StringComparison.Ordinal)
            ? headRef.TargetIdentifier[HeadsPrefix.Length..]
            : null;
        var headId = checkout.Info.IsHeadUnborn ? null : headRef.ResolveToDirectReference()?.TargetIdentifier;
        var head = headId is null ? null : repository.Lookup(headId) as Commit;
        var shallow = ReadShallowShas(repository);

        if (IsRewritingHead(checkout.Info.CurrentOperation))
        {
            return Answer(new GitBranchHistory
            {
                RangeKey = string.Empty,
                Coverage = GitHistoryCoverage.Deferred,
                BranchName = branch,
                HeadSha = head?.Sha,
                Reason = "A merge, rebase, cherry-pick or revert is in progress. The history is read when it has ended.",
            });
        }

        if (head is null)
        {
            if (!checkout.Info.IsHeadUnborn)
                throw new GitRevisionReadException("The checked-out commit is not in this repository.");
            return Answer(Empty(GitHistoryCoverage.Unborn, "The repository has no commits yet."));
        }

        ct.ThrowIfCancellationRequested();
        var recordedBase = ResolveRecordedBase(repository, request.RecordedBaseSha, head);
        if (branch is null)
        {
            if (recordedBase is null)
            {
                return Answer(Empty(GitHistoryCoverage.Detached, request.IsPinned
                    ? WhyPinIsUnusable(repository, request.RecordedBaseSha)
                    : "No branch is checked out, and nothing says where its commits start."));
            }

            return Range(
                request.IsPinned ? GitHistoryRangePolicy.PinnedBase : GitHistoryRangePolicy.RecordedBase,
                [recordedBase.Sha],
                request.IsPinned ? null : "No branch is checked out. The commits since the recorded start are shown.");
        }

        var recordedParent = StripOrigin(request.ParentBranch);
        var source = GitHistoryParentSource.Recorded;
        ParentBranch? parent;
        if (recordedParent is not null && recordedParent != branch)
        {
            // Only this branch counts. The default branch in its place would present the commits of a deleted parent
            // Feature as commits of this one.
            parent = FindParent(repository, recordedParent);
            if (parent is null)
            {
                return recordedBase is null
                    ? Answer(Empty(GitHistoryCoverage.ParentMissing, $"The parent branch {recordedParent} is not in this repository."))
                    : Range(GitHistoryRangePolicy.RecordedBase, [recordedBase.Sha],
                        $"The parent branch {recordedParent} is not in this repository. The commits since the branch was created are shown.");
            }
        }
        else
        {
            var defaultBranch = DetectDefaultBranch(repository);
            if (defaultBranch == branch)
                return RecentWindow();

            source = GitHistoryParentSource.DetectedDefault;
            parent = defaultBranch is null ? null : FindParent(repository, defaultBranch);
            if (parent is null)
            {
                return recordedBase is null
                    ? Answer(Empty(GitHistoryCoverage.ParentMissing, "The parent of this branch is not known, and the repository has no default branch to compare with."))
                    : Range(GitHistoryRangePolicy.RecordedBase, [recordedBase.Sha], "The parent of this branch is not known. The commits since the branch was created are shown.");
            }
        }

        ct.ThrowIfCancellationRequested();
        var having = parent.Tips.Where(tip => IsAncestorOrSame(repository, head, tip)).ToList();
        if (having.Count == 0)
            return WithParent(Range(GitHistoryRangePolicy.ParentBranch, parent.Tips.Select(t => t.Sha)));

        // The parent has every commit. On its own line they can as well be commits of others that this branch was
        // fast-forwarded to. Only a merge commit tells which ones came from here: those its first parent did not have.
        var arrivals = having.ConvertAll(tip => FindFirstWith(repository, tip, head, ct));
        if (arrivals.Any(arrival => arrival.Id == head.Id) || recordedBase?.Id == head.Id)
            return WithParent(Answer(Empty(GitHistoryCoverage.InParent, $"All commits of this branch are in {parent.Name}.")));

        var before = arrivals.Select(merge => merge.Parents.First()).Concat(parent.Tips.Except(having)).Select(c => c.Sha);
        return WithParent(Range(GitHistoryRangePolicy.MergedIntoParent, recordedBase is null ? before : before.Append(recordedBase.Sha),
            $"Merged into {parent.Name}. The commits the merge brought in are shown."));

        ResolvedRange WithParent(ResolvedRange range) => range with
        {
            History = range.History with { ParentSource = source, ParentRef = parent.Ref, ParentShas = parent.Tips.Select(t => t.Sha).ToList() },
        };

        ResolvedRange RecentWindow()
        {
            var anchor = FindWindowAnchor(head, request.StickyAnchorSha, shallow);
            var range = Range(GitHistoryRangePolicy.RecentWindow, anchor is null ? [] : [anchor]);
            return range with { History = range.History with { StickyAnchorSha = anchor } };
        }

        GitBranchHistory Empty(GitHistoryCoverage coverage, string reason) => new()
        {
            RangeKey = KeyOf(GitHistoryRangePolicy.None, coverage, head?.Sha, [], shallow),
            Coverage = coverage,
            Reason = reason,
            BranchName = branch,
            HeadSha = head?.Sha,
        };

        ResolvedRange Range(GitHistoryRangePolicy policy, IEnumerable<string> excludedShas, string? reason = null)
        {
            var excluded = excludedShas.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var (boundary, canHoldOthers) = ReadBoundary(repository, head, excluded, shallow, ct);
            var isCut = boundary.Count > 0 || canHoldOthers;
            var coverage = isCut ? GitHistoryCoverage.Shallow : GitHistoryCoverage.Complete;
            var shallowReason = !canHoldOthers
                ? "This is a shallow clone, so older commits can be missing."
                : policy is GitHistoryRangePolicy.ParentBranch or GitHistoryRangePolicy.MergedIntoParent
                    ? "This is a shallow clone that does not reach far enough back, so commits of the parent branch can be listed as commits of this branch."
                    : "This is a shallow clone that does not reach far enough back, so commits from before the shown range can be listed too.";
            return Answer(new GitBranchHistory
            {
                RangeKey = KeyOf(policy, coverage, head.Sha, excluded, shallow),
                Coverage = coverage,
                Reason = !isCut ? reason : reason is null ? shallowReason : $"{reason} {shallowReason}",
                RangePolicy = policy,
                BranchName = branch,
                HeadSha = head.Sha,
                ExcludedShas = excluded,
                ShallowBoundaryShas = boundary,
            });
        }

        ResolvedRange Answer(GitBranchHistory history) => new(history, shallow);
    }

    /// <summary>
    /// HEAD, the excluded commits and the policy name the commits. In a shallow clone its boundary does too: a deeper
    /// fetch adds commits to the same range without moving a ref.
    /// </summary>
    private static string KeyOf(
        GitHistoryRangePolicy policy, GitHistoryCoverage coverage, string? headSha, IReadOnlyList<string> excluded, IReadOnlySet<string> shallow)
    {
        var text = new StringBuilder("v1|").Append(policy == GitHistoryRangePolicy.None ? $"{policy}:{coverage}" : policy.ToString()).Append('|').Append(headSha);
        foreach (var sha in excluded)
            text.Append('|').Append(sha);
        if (shallow.Count > 0)
            text.Append("|shallow:").AppendJoin(' ', shallow.Order(StringComparer.Ordinal));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static bool IsRewritingHead(CurrentOperation operation) => operation
        is CurrentOperation.Merge
        or CurrentOperation.CherryPick or CurrentOperation.CherryPickSequence
        or CurrentOperation.Revert or CurrentOperation.RevertSequence
        or CurrentOperation.Rebase or CurrentOperation.RebaseInteractive or CurrentOperation.RebaseMerge
        or CurrentOperation.ApplyMailboxOrRebase;

    private static Commit? ResolveRecordedBase(Repository repository, string? sha, Commit head) =>
        GitRefArgument.IsFullCommitId(sha) && repository.Lookup<Commit>(sha) is { } commit && IsAncestorOrSame(repository, commit, head) ? commit : null;

    private static string WhyPinIsUnusable(Repository repository, string? sha)
    {
        if (sha is null || !GitRefArgument.IsFullCommitId(sha))
            return "The commit this checkout was pinned at is not known, so commits made since then cannot be told apart.";
        return repository.Lookup<Commit>(sha) is null
            ? $"The commit this checkout was pinned at ({sha[..7]}) is not in this repository, so commits made since then cannot be told apart."
            : $"The checked-out commit is not based on the commit this checkout was pinned at ({sha[..7]}), so commits made since then cannot be told apart.";
    }

    /// <param name="Ref">Full name of the ref to show: the one of origin when it exists.</param>
    private sealed record ParentBranch(string Name, string Ref, IReadOnlyList<Commit> Tips);

    /// <summary>The parent as both its branch on origin and its local branch, because either can be ahead of the other.</summary>
    private static ParentBranch? FindParent(Repository repository, string name)
    {
        var found = new[] { OriginPrefix + name, HeadsPrefix + name }
            .Select(refName => (Name: refName, Tip: ResolveRef(repository, refName)))
            .Where(r => r.Tip is not null)
            .ToList();
        return found.Count == 0 ? null : new ParentBranch(name, found[0].Name, found.Select(r => r.Tip!).DistinctBy(t => t.Id).ToList());
    }

    private static Commit? ResolveRef(Repository repository, string refName) =>
        Reference.IsValidName(refName) ? repository.Refs[refName]?.ResolveToDirectReference()?.Target as Commit : null;

    /// <summary>The default branch of origin; in a repository without one, the same order over the local branches.</summary>
    private static string? DetectDefaultBranch(Repository repository)
    {
        var originHead = OriginDefaultRef.HeadTargetBranch((repository.Refs[OriginPrefix + "HEAD"] as SymbolicReference)?.TargetIdentifier);
        var picked = OriginDefaultRef.Pick(originHead, name => ResolveRef(repository, OriginPrefix + name) is not null)
                     ?? OriginDefaultRef.Pick(null, name => ResolveRef(repository, HeadsPrefix + name) is not null);
        return StripOrigin(picked);
    }

    /// <summary>
    /// The commit after which the window of the default branch starts; null when the whole history fits. The anchor of the
    /// answer before stays as long as it is not too far back, so new commits extend the window and do not move it.
    /// </summary>
    private string? FindWindowAnchor(Commit head, string? stickyAnchor, IReadOnlySet<string> shallow)
    {
        string? fresh = null;
        var commit = head;
        for (var distance = 0; distance <= RecentWindowLimit; distance++)
        {
            if (commit.Sha == stickyAnchor)
                return stickyAnchor;
            if (distance == RecentWindowSize)
                fresh = commit.Sha;
            if (shallow.Contains(commit.Sha) || commit.Parents.FirstOrDefault() is not { } parent)
                break;
            commit = parent;
        }

        return fresh;
    }

    private static bool IsAncestorOrSame(Repository repository, Commit ancestor, Commit descendant) =>
        ancestor.Id == descendant.Id || repository.ObjectDatabase.FindMergeBase(ancestor, descendant)?.Id == ancestor.Id;

    /// <summary>
    /// The oldest commit on the first-parent line of <paramref name="tip"/>, which has <paramref name="commit"/>, that
    /// still has it: the commit itself when it is on that line, else the merge that brought it in. Every commit of the
    /// line above it has it too, so few of them are asked.
    /// </summary>
    private static Commit FindFirstWith(Repository repository, Commit tip, Commit commit, CancellationToken ct)
    {
        var line = new List<Commit> { tip };
        var with = 0;
        for (var batch = 1; ; batch *= 2)
        {
            // A commit at the boundary of a shallow clone has no parents here, so the line ends there as at a root.
            for (var i = 0; i < batch && line[^1].Parents.FirstOrDefault() is { } parent; i++)
            {
                ct.ThrowIfCancellationRequested();
                line.Add(parent);
            }

            var without = line.Count - 1;
            if (without == with)
                return line[with];
            if (IsAncestorOrSame(repository, commit, line[without]))
            {
                with = without;
                continue;
            }

            while (without - with > 1)
            {
                ct.ThrowIfCancellationRequested();
                var middle = (with + without) / 2;
                if (IsAncestorOrSame(repository, commit, line[middle]))
                    with = middle;
                else
                    without = middle;
            }

            return line[with];
        }
    }

    /// <summary>
    /// For a shallow clone: the commits of the range whose parents were not fetched, and whether the range can hold
    /// commits that belong to the excluded side. That is so when the excluded side is cut off at a commit some of the
    /// range does not descend from: what lies below the cut is not known, and it can be a commit of the range.
    /// </summary>
    private static (List<string> Boundary, bool CanHoldOthers) ReadBoundary(
        Repository repository, Commit head, List<string> excluded, IReadOnlySet<string> shallow, CancellationToken ct)
    {
        if (shallow.Count == 0 || excluded.Contains(head.Sha))
            return ([], false);

        var range = new HashSet<string>(StringComparer.Ordinal);
        var oldest = new List<Commit>();
        foreach (var commit in repository.Commits.QueryBy(new CommitFilter { IncludeReachableFrom = head, ExcludeReachableFrom = excluded, SortBy = CommitSortStrategies.Topological }))
        {
            ct.ThrowIfCancellationRequested();
            range.Add(commit.Sha);
            oldest.Add(commit);
        }

        // Every other commit of the range descends from one of these.
        oldest.RemoveAll(commit => commit.Parents.Any(p => range.Contains(p.Sha)));

        var boundary = shallow.Where(range.Contains).Order(StringComparer.Ordinal).ToList();
        var excludedCommits = excluded.ConvertAll(sha => repository.Lookup<Commit>(sha));
        var canHoldOthers = shallow.Where(sha => !range.Contains(sha)).Select(repository.Lookup<Commit>).OfType<Commit>().Any(cut =>
        {
            ct.ThrowIfCancellationRequested();
            return !oldest.TrueForAll(commit => IsAncestorOrSame(repository, cut, commit))
                   && excludedCommits.Exists(commit => IsAncestorOrSame(repository, cut, commit));
        });
        return (boundary, canHoldOthers);
    }

    /// <summary>The boundary of a shallow clone. libgit2 honours the file but has no call that lists it.</summary>
    private static IReadOnlySet<string> ReadShallowShas(Repository repository) => repository.Info.IsShallow
        ? File.ReadLines(Path.Combine(repository.Info.Path, "shallow")).Select(line => line.Trim()).Where(GitRefArgument.IsFullCommitId).ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>();

    private static string? StripOrigin(string? branch)
    {
        var name = branch?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;
        return name.StartsWith("origin/", StringComparison.Ordinal) ? name["origin/".Length..] : name;
    }
}
