using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Components.Changes;

/// <summary>Where the timeline is. Without a timeline it is at Now.</summary>
/// <param name="Moment">The commit, at a commit and while commits are played.</param>
/// <param name="IsStart">The map rests at the start of the branch, before the first commit.</param>
public sealed record ChangesStop(bool IsNow, bool IsArrived, bool IsPlaying, BranchActivityReview? Moment, bool IsStart = false);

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

    /// <summary>Whether its files can be staged, unstaged and undone at all, wherever the timeline is. Those of a commit never can.</summary>
    bool CanBeChanged => false;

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
