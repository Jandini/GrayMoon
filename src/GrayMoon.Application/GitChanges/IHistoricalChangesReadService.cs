using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.Application.GitChanges;

/// <summary>What the review reads of the moment it shows. No member changes a repository.</summary>
public interface IReviewSource
{
    /// <summary>
    /// What the comparison changed, one answer for each repository that takes part, as they come in; the one of the
    /// selected commit is asked first. A repository that cannot be read is an answer too and does not stop the others.
    /// </summary>
    /// <param name="repositories">Only these of <see cref="HistoricalMoment.RangesOf"/>, asked in this order; all of them when it is null.</param>
    IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
        HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyList<int>? repositories = null, CancellationToken cancellationToken = default);

    Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default);

    /// <summary>One file as one side of the moment has it. A file that is not there is an error that says so.</summary>
    Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default);
}

/// <summary>
/// Everything the historical Changes view can ask for about commits. It reads commits and nothing else: no member changes a
/// repository, and none reads a file on disk or the index. Keep it so: this is what makes the view read only, not the buttons it
/// leaves out. The files in the folder are read by <see cref="IUncommittedChangesReadService"/> alone.
/// </summary>
public interface IHistoricalChangesReadService : IReviewSource
{
    /// <summary>Freezes the moment a playback step leads to. From then on the history can change without changing it.</summary>
    /// <param name="generation">The generation of the manifest <paramref name="stepIndex"/> counts in.</param>
    /// <param name="stepIndex">From 0, over all chunks.</param>
    Task<HistoricalAnswer<HistoricalMoment>> OpenStepAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int stepIndex, CancellationToken cancellationToken = default);

    /// <summary>Freezes a commit that is a step of the timeline as it is stored now.</summary>
    Task<HistoricalAnswer<HistoricalMoment>> OpenCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default);

    /// <summary>Freezes a commit a merge brought in. It can be reviewed, but it was never the state of the Workspace.</summary>
    Task<HistoricalAnswer<HistoricalMoment>> OpenSideCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default);

    /// <summary>
    /// Freezes one repository before the first commit of its branch, as the history is stored now. The commit of the moment is the one that had its files then, and
    /// it belongs to no step. FileMissing when the branch started without files, and NotFound also when it is not known where it starts.
    /// </summary>
    Task<HistoricalAnswer<HistoricalMoment>> OpenStartAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default);

    /// <summary>Whether the stored history of the branch still has the commit of the moment. False after a rewrite.</summary>
    Task<bool> IsOnBranchAsync(HistoricalMoment moment, CancellationToken cancellationToken = default);
}

public enum HistoricalOutcome
{
    Ok,

    /// <summary>The context, the repository, the step or the commit is not known.</summary>
    NotFound,

    /// <summary>The histories changed and the step can no longer be given. Read the manifest again.</summary>
    GenerationGone,

    /// <summary>Git no longer has the commit: the branch was rewritten and the commit was cleaned up.</summary>
    CommitGone,

    /// <summary>The commit, or the folder, was read and has no such file. Trying again does not help.</summary>
    FileMissing,
    WorkerUnavailable,
    Failed,
}

/// <param name="Value">Set exactly when <paramref name="Outcome"/> is Ok.</param>
/// <param name="Error">For a person, when it is not.</param>
public sealed record HistoricalAnswer<T>(HistoricalOutcome Outcome, T? Value = null, string? Error = null) where T : class;

public enum HistoricalComparison
{
    /// <summary>The selected commit against its first parent.</summary>
    ThisCommit,

    /// <summary>Every repository from the start of its branch to where it was at the moment.</summary>
    BranchToHere,
}

/// <summary>
/// One commit and where every repository was when it was made. It holds commit ids only, so it keeps its meaning whatever
/// happens to the branches. Two moments with the same content are equal.
/// </summary>
public sealed record HistoricalMoment
{
    public required int WorkspaceId { get; init; }
    public required WorkspaceFeatureContextId ContextId { get; init; }
    public required HistoricalCommit Commit { get; init; }

    /// <summary>Every repository of the context, in the order of the manifest. Empty for a side commit.</summary>
    public required IReadOnlyList<HistoricalRepository> Repositories { get; init; }

    /// <summary>False for a side commit: the Workspace never was in that state, and only the commit itself can be shown. False too for uncommitted files.</summary>
    public bool IsWorkspaceMoment => !Commit.IsSideCommit && !IsUncommitted;

    /// <summary>
    /// The uncommitted files of one repository, compared with its last commit. <see cref="Commit"/> then only names the repository, and
    /// <see cref="IUncommittedChangesReadService"/> reads the moment.
    /// </summary>
    public bool IsUncommitted => Commit.Sha == HistoricalRange.Folder;

    /// <summary>
    /// What a comparison reads, the selected commit first: its files are what the person looks for. Empty when there is
    /// nothing that can be compared, which does not mean that nothing changed.
    /// </summary>
    public IReadOnlyList<HistoricalRange> RangesOf(HistoricalComparison comparison)
    {
        if (comparison == HistoricalComparison.ThisCommit || !IsWorkspaceMoment)
            return Commit.IsParentMissing ? [] : [new HistoricalRange(Commit.RepositoryId, Commit.RepositoryName, Commit.ParentSha, Commit.Sha)];

        return Repositories
            .Where(r => r.Sha is not null)
            .OrderByDescending(r => r.RepositoryId == Commit.RepositoryId)
            .Select(r => new HistoricalRange(r.RepositoryId, r.Name, r.AnchorSha, r.Sha!))
            .ToList();
    }

    public bool Equals(HistoricalMoment? other) =>
        other is not null && WorkspaceId == other.WorkspaceId && ContextId == other.ContextId && Commit == other.Commit && Repositories.SequenceEqual(other.Repositories);

    public override int GetHashCode() => HashCode.Combine(WorkspaceId, ContextId, Commit, Repositories.Count);
}

public sealed record HistoricalCommit
{
    public required int RepositoryId { get; init; }
    public required string RepositoryName { get; init; }
    public required string Sha { get; init; }

    /// <summary>The first parent; null when there is none and the commit is compared with nothing.</summary>
    public string? ParentSha { get; init; }

    /// <summary>At the boundary of a shallow clone: the commit has a parent that is not on this computer, so what it changed is not known.</summary>
    public bool IsParentMissing { get; init; }

    /// <summary>Untrusted text.</summary>
    public required string Subject { get; init; }

    /// <summary>Untrusted text.</summary>
    public required string Author { get; init; }
    public DateTimeOffset? CommittedAt { get; init; }

    public bool IsSideCommit { get; init; }

    /// <summary>Side commits: the merge on the main line that brought it in, when it is known.</summary>
    public string? MergedBySha { get; init; }
}

/// <summary>One entry of the vector of a moment.</summary>
public sealed record HistoricalRepository
{
    public required int RepositoryId { get; init; }
    public required string Name { get; init; }

    /// <summary>Where its branch starts; null is the empty tree.</summary>
    public string? AnchorSha { get; init; }

    /// <summary>
    /// Null when the repository had no commit yet at the moment. Then nothing of it had changed, unless <see cref="Notice"/>
    /// says that its history is not complete.
    /// </summary>
    public string? Sha { get; init; }

    /// <summary>
    /// Where its playback starts, also while it had no commit yet: the commit that had its files then. Null is the empty tree, or that its
    /// history is not known, and then <see cref="Notice"/> says so.
    /// </summary>
    public string? StartSha { get; init; }

    /// <summary>Merges up to the moment that brought in the parent branch. What they brought is part of the comparison.</summary>
    public int IntegrationMergeCount { get; init; }

    /// <summary>Why its history is not complete, for a person; null when it is.</summary>
    public string? Notice { get; init; }
}

/// <summary>Two commits of one repository.</summary>
/// <param name="FromSha">Null is the empty tree.</param>
/// <param name="ToSha"><see cref="Folder"/> for the files as they are in the folder.</param>
public sealed record HistoricalRange(int RepositoryId, string RepositoryName, string? FromSha, string ToSha)
{
    /// <summary>In the place of a commit id: not a commit.</summary>
    public const string Folder = "";
}

/// <param name="Files">Empty unless <paramref name="Outcome"/> is Ok.</param>
/// <param name="Error">For a person, when it is not.</param>
public sealed record HistoricalRepositoryChanges(
    HistoricalRange Range, HistoricalOutcome Outcome, IReadOnlyList<GitRevisionFileChange> Files, string? Error = null)
{
    /// <summary>For uncommitted files, by path: another text means that the file was saved again or became another kind of change. Empty for commits.</summary>
    public IReadOnlyDictionary<string, UncommittedFile> Uncommitted { get; init; } = new Dictionary<string, UncommittedFile>();
}

/// <param name="Mark">What tells one state of the file from another. Staging does not change it, because it does not change the text.</param>
/// <param name="Note">For a person: what to know about the comparison; null when there is nothing.</param>
public sealed record UncommittedFile(string Mark, string? Note);

public enum HistoricalSideKind
{
    Before,
    After,
}

/// <summary>
/// One file in one commit, and on which side of the comparison it is. Everything that is read for a preview names one:
/// a path without its commit means nothing here.
/// </summary>
public sealed record HistoricalSide(int RepositoryId, string Sha, string Path, HistoricalSideKind Kind);

/// <summary>A changed file with the two commits it changed between.</summary>
public sealed record HistoricalFile(HistoricalRange Range, GitRevisionFileChange Change)
{
    /// <summary>The old path in the old commit; null for a file that is new.</summary>
    public HistoricalSide? Before => Range.FromSha is null || Change.Kind == GitChangeKind.Added
        ? null
        : new HistoricalSide(Range.RepositoryId, Range.FromSha, Change.OriginalPath ?? Change.Path, HistoricalSideKind.Before);

    /// <summary>The new path in the new commit; null for a file that was deleted.</summary>
    public HistoricalSide? After => Change.Kind == GitChangeKind.Deleted
        ? null
        : new HistoricalSide(Range.RepositoryId, Range.ToSha, Change.Path, HistoricalSideKind.After);
}

/// <param name="ContentType">What the name of the file says.</param>
public sealed record HistoricalFileContent(byte[] Bytes, string? ContentType);
