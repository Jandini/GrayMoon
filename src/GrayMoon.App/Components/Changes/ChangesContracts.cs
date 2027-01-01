using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Changes;

/// <summary>Where the timeline is. Without a timeline it is at Now.</summary>
/// <param name="Moment">The commit, only at a commit and not while playing.</param>
public sealed record ChangesStop(bool IsNow, bool IsArrived, bool IsPlaying, BranchActivityReview? Moment);

/// <summary>All: stage, unstage and Undo. Only at Now, and only while the gate of a mutation would let it pass.</summary>
public enum ChangeListActions { None, All }

public enum ChangeListPhase { Reading, Ready, Failed }

/// <param name="Arrivals">Grows when rows arrive.</param>
/// <param name="Identity">What the rows are about. Rows of another identity are never kept until the new ones arrive.</param>
public sealed record ChangeListState(IReadOnlyList<GitChangesTreeRow> Rows, ChangeListPhase Phase, string? Error, int Arrivals, object Identity);

/// <summary>The one list of files, of the working changes or of a commit.</summary>
public interface IChangeListSource
{
    ChangeListState State { get; }

    /// <summary>Raised on the circuit. Who adds a handler removes it in Dispose.</summary>
    event Action? Changed;

    /// <summary>A folder opens when its first page is there. The old rows stay until then.</summary>
    Task ToggleAsync(GitChangesTreeRow folder);
    Task LoadMoreAsync(GitChangesTreeRow sentinel);

    /// <summary>A row of a folder or a repository that failed, or all.</summary>
    Task RetryAsync(GitChangesTreeRow? row);
    Task SearchAsync(string? text);

    /// <summary>Also in closed folders and in pages that are not loaded.</summary>
    Task<GitChangesTreeRow?> FindAsync(int repositoryId, string path, bool? isStaged);

    /// <summary>For the walk from file to file.</summary>
    Task<IReadOnlyList<GitChangesTreeRow>> FilesInOrderAsync(CancellationToken ct);
}

/// <param name="Sha">Null at Now.</param>
public sealed record ViewerFile(int RepositoryId, string Path, string? OriginalPath, bool IsStagedSide, string? Sha);

/// <param name="Value">Set exactly when <paramref name="Outcome"/> is Ok.</param>
/// <param name="Error">For a person, when it is not.</param>
public sealed record ViewerAnswer<T>(HistoricalOutcome Outcome, T? Value = null, string? Error = null) where T : class;

/// <summary>Where a link in a document leads: to another changed file, or to one that is not changed here.</summary>
/// <param name="Document">The text of a file that is not changed here. Null for a changed file, which the page opens.</param>
/// <param name="Heading">The heading that the link names.</param>
public sealed record ViewerLinked(ViewerFile File, GitDiffDocument? Document, string? Heading);

/// <summary>What the viewer reads of a file, of the working tree or of a commit.</summary>
public interface IViewerSource
{
    Task<ViewerAnswer<GitDiffDocument>> GetDiffAsync(ViewerFile file, CancellationToken ct);
    Task<ViewerAnswer<string>> RenderAsync(ViewerFile file, GitDiffDocument diff, MarkdownProsePreviewMode mode, CancellationToken ct);
    Task<ViewerAnswer<ViewerLinked>> FollowLinkAsync(ViewerFile from, string href, CancellationToken ct);

    /// <summary>The file as that stop has it.</summary>
    Task<ViewerAnswer<GitDiffDocument>> GetUnchangedAsync(ViewerFile file, CancellationToken ct);
    (string Before, string After) LabelsOf(ViewerFile file);
}
