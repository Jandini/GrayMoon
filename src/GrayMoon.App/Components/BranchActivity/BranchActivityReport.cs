using System.Text.Json.Serialization;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the map shows in place of itself, or that it is open (<c>phase</c> in <c>activity-host.js</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BranchActivityPhase>))]
public enum BranchActivityPhase
{
    Loading,

    /// <summary>The first histories are still being read. The script shows how many.</summary>
    Waiting,

    /// <summary>The first load failed. A failure behind an open map is <see cref="BranchActivityReport.LoadError"/>.</summary>
    Failed,

    /// <summary>There are no repositories.</summary>
    Empty,

    /// <summary>The Feature is not in the Workspace any more.</summary>
    Gone,
    Open,
}

[JsonConverter(typeof(JsonStringEnumConverter<BranchActivityNodeKind>))]
public enum BranchActivityNodeKind
{
    Repository,
    Folder,
    File,
}

/// <summary>
/// Everything <c>activity-host.js</c> tells .NET about the map, as one state. Names, paths, subjects and authors come from Git and are
/// untrusted: they are rendered as text, never as markup.
/// </summary>
public sealed record BranchActivityReport
{
    public BranchActivityPhase Phase { get; init; }
    public string? Error { get; init; }

    /// <summary>Newer data could not be loaded; the map shows what it had.</summary>
    public string? LoadError { get; init; }

    /// <summary>The map cannot be drawn. The outline and the details still work.</summary>
    public string? RendererError { get; init; }

    /// <summary><c>earlier</c>, <c>end</c> or <c>rewritten</c>: the commit the person was at is gone.</summary>
    public string? Notice { get; init; }

    /// <summary><c>unavailable</c> or <c>full</c>: the browser does not keep what is changed.</summary>
    public string? StorageProblem { get; init; }

    /// <summary>Positions that were given up because there were too many.</summary>
    public int ForgottenPins { get; init; }

    public int RepositoryCount { get; init; }
    public int StepCount { get; init; }
    public BranchActivityTimelineStatus Playback { get; init; } = new();

    /// <summary>The timeline is at Now, or on the way there. The outline lists the working changes then; the map shows them when it arrived.</summary>
    public bool IsNow { get; init; }

    /// <summary>The stop of the timeline, for the page.</summary>
    public BranchActivityStop Stop { get; init; } = new(false, false, false, null);

    /// <summary>Something is not committed and the map shows it, and nothing else in its colors.</summary>
    public bool HasUncommitted { get; init; }

    /// <summary>Enter leads to the working changes and not to a review, and the panel has no "Review": the map shows Now, which is no commit.</summary>
    public bool OpensChanges { get; init; }
    public bool IsFollowing { get; init; } = true;

    /// <summary>The camera follows and stays at the selected file until it is let go. Only the title of the button says so.</summary>
    public bool IsHolding { get; init; }
    public bool IsInspectorOpen { get; init; } = true;
    public bool ShowsAllDependencies { get; init; }

    /// <summary>"This commit": what the shown commit did not touch is dark. Else "Branch to here". The browser keeps it with the context.</summary>
    public bool ShowsCommit { get; init; }

    /// <summary>The person chose to hear the replay. The browser keeps it for every context.</summary>
    public bool IsSoundOn { get; init; }

    /// <summary>Why nothing is heard although it is on, or empty.</summary>
    public string SoundProblem { get; init; } = "";

    /// <summary>The choice of the button Theatre: one space with stars behind the panel and the map, and on the full page also behind the playback bar and the margins. On until the person switches it off.</summary>
    public bool IsTheatreOn { get; init; } = true;

    /// <summary>Why there are no stars although it is on, or that the browser does not keep the choice. Empty when there is nothing to say.</summary>
    public string TheatreProblem { get; init; } = "";

    /// <summary>The commit that was applied last; null before the first one. At Now it is the newest one, which is not what is shown there.</summary>
    public BranchActivityCommit? Moment { get; init; }

    public BranchActivitySelection? Selection { get; init; }
    public BranchActivityOverview? Overview { get; init; }
    public BranchActivitySearch? Search { get; init; }

    /// <summary>Another text means that the outline and the lists have to be read again.</summary>
    public string OutlineVersion { get; init; } = "";

    /// <summary>The outline has the files of the shown commit alone ("This commit", and not Live). Another text is another commit; empty for all files up to this moment.</summary>
    public string OutlineCommit { get; init; } = "";

    /// <summary>There is a file after the selected one, in this commit, a later one, or in what is not committed.</summary>
    public bool CanNextFile { get; init; }
    public bool CanPreviousFile { get; init; }

    /// <summary>Where the outline goes with the work. Null while the camera does not follow, or the outline is not shown.</summary>
    public BranchActivityFollow? OutlineFollow { get; init; }

    /// <summary>The tabs of the panel as the browser has them. They count once, when the map opens: after that the page has the newer ones.</summary>
    public BranchActivityPanelTabs? Panel { get; init; }
}

/// <summary>Where the timeline is.</summary>
/// <param name="IsNow">At Now or on the way there, also during the first story and while new commits are played.</param>
/// <param name="Arrived">At Now, and nothing is on the way.</param>
/// <param name="IsPlaying">It does not rest at this stop: a replay, new commits on their way, or a scrubber that is held. Live alone is none of them.</param>
/// <param name="Moment">The commit, when it rests at one.</param>
public sealed record BranchActivityStop(bool IsNow, bool Arrived, bool IsPlaying, BranchActivityReview? Moment);

/// <summary>Which tab the panel shows, and what its outline lists.</summary>
public sealed record BranchActivityPanelTabs(bool ShowsOutline, bool ListsCommits);

/// <param name="Number">Another one is another place to go to.</param>
/// <param name="Row">In the whole list.</param>
/// <param name="IsCommits">The list is that of the commits.</param>
/// <param name="IsSelection">The person selected it on the map or in the search; else the work went there.</param>
public sealed record BranchActivityFollow(int Number, int Row, bool IsCommits, bool IsSelection = false);

/// <summary>Whether Next and Previous lead to another file of the map.</summary>
public readonly record struct BranchActivityFileSteps(bool CanNext, bool CanPrevious);

public sealed record BranchActivityName(int RepositoryId, string Name);

/// <summary>A repository without a commit of the branch.</summary>
/// <param name="PendingCount">As <see cref="BranchActivityRepositoryInfo.PendingCount"/>: null at an earlier moment and when it is not known.</param>
public sealed record BranchActivityQuietRepository(int RepositoryId, string Name, int? PendingCount);

/// <summary>A commit on the main line. In the history of a file it also has what the commit did to it.</summary>
public sealed record BranchActivityCommit
{
    /// <summary>Its position in the playback, from 1.</summary>
    public int Position { get; init; }
    public int RepositoryId { get; init; }
    public string Repository { get; init; } = "";
    public string Sha { get; init; } = "";
    public string Subject { get; init; } = "";

    /// <summary>The author name in Git. It proves nothing about who or what wrote the commit.</summary>
    public string Author { get; init; } = "";

    /// <summary>In the time zone of the browser; empty when Git has no readable date.</summary>
    public string When { get; init; } = "";
    public bool IsMerge { get; init; }

    /// <summary>A merge that brought in the parent branch.</summary>
    public bool IsIntegration { get; init; }
    public int FileCount { get; init; }
    public int SideCount { get; init; }
    public bool IsCurrent { get; init; }

    /// <summary>Later than the shown moment.</summary>
    public bool IsAhead { get; init; }
    public bool IsNew { get; init; }

    /// <summary><c>ActivityEventKind</c>; 0 outside the history of a file.</summary>
    public int Kind { get; init; }

    /// <summary><c>ActivityNetState</c> after the commit; 0 outside the history of a file.</summary>
    public int Net { get; init; }
    public string? From { get; init; }
}

/// <summary>A file a commit changed.</summary>
/// <param name="Path">The path itself, for a question; <paramref name="Title"/> is what is shown.</param>
public sealed record BranchActivityFile(string Path, string Title, int Kind, int Net, string? From);

/// <summary>A commit that a merge brought in.</summary>
/// <param name="IsCut">At the boundary of a shallow clone: its files are not known.</param>
public sealed record BranchActivitySideCommit(string Sha, string Subject, string Author, string When, int FileCount, bool IsMerge, bool IsCut);

public sealed record BranchActivitySideCommits(string? Problem, bool HasMore, IReadOnlyList<BranchActivitySideCommit>? Rows);

/// <summary>What is selected on the map.</summary>
public sealed record BranchActivitySelection
{
    public BranchActivityNodeKind Kind { get; init; }
    public int RepositoryId { get; init; }
    public string Repository { get; init; } = "";

    /// <summary>Empty for the repository itself.</summary>
    public string Path { get; init; } = "";
    public string Title { get; init; } = "";

    /// <summary>False for a file or folder that was never committed, at an earlier moment.</summary>
    public bool IsThere { get; init; } = true;

    /// <summary>It is not there, and the newest commit is shown: it is not committed, and Now shows it.</summary>
    public bool IsShownAtNow { get; init; }

    public int Net { get; init; }

    /// <summary>How a file came to be what it is: 0 nothing, 1 renamed, 2 copied, 3 another type.</summary>
    public int Sign { get; init; }

    /// <summary>Changes by commits up to the moment.</summary>
    public int ChangeCount { get; init; }

    /// <summary>Files in it by <c>ActivityNetState</c>.</summary>
    public IReadOnlyList<int> Totals { get; init; } = [];
    public bool IsPinned { get; init; }

    /// <summary>The person chose a file that has no place on the map, and this is its folder or its repository.</summary>
    public BranchActivityMissingFile? Missing { get; init; }

    public BranchActivityRepositoryInfo? About { get; init; }

    /// <summary>What is not committed in a repository or a folder; null without any, and at an earlier moment.</summary>
    public BranchActivityUncommitted? Uncommitted { get; init; }

    /// <summary>The same of a file.</summary>
    public BranchActivityUncommittedFile? UncommittedFile { get; init; }
}

/// <summary>A file without a place on the map.</summary>
/// <param name="Path">The path itself, for a question; <paramref name="Title"/> is what is shown.</param>
/// <param name="Reason"><c>TooMany</c> (the App does not list so many files), <c>NoHistory</c> (the history says where the folders are, and it is not there) or <c>NotHere</c>.</param>
public sealed record BranchActivityMissingFile(string Path, string Title, string Reason);

/// <summary>What is not committed at one place of the tree.</summary>
/// <param name="State"><c>Known</c>, <c>TooMany</c> (there is only the number) or <c>Unknown</c> (this is what was known last).</param>
public sealed record BranchActivityUncommitted(int Count, string State);

/// <summary>A file with changes that are not committed.</summary>
/// <param name="Path">The path itself, for a question; <paramref name="Title"/> is what is shown.</param>
/// <param name="IsStaged">With <paramref name="IsChanged"/> too, only a part of it is staged.</param>
/// <param name="IsOnMap">There are more new files in its folder than the map draws when it is not.</param>
public sealed record BranchActivityUncommittedFile(int RepositoryId, string Repository, string Path, string Title, string Kind, string? From, bool IsStaged, bool IsChanged, bool IsConflicted, bool IsOnMap);

/// <summary>"Changes": the file that is selected on the map and not committed. Both are null without one.</summary>
public sealed record BranchActivityWorkingFile(int? RepositoryId, string? Path);

/// <summary>What is not committed in all repositories.</summary>
/// <param name="TooMany">The repositories with more files than the App lists.</param>
/// <param name="Unknown">The repositories whose status is not known now.</param>
public sealed record BranchActivityUncommittedOverview(int Count, IReadOnlyList<BranchActivityQuietRepository> TooMany, IReadOnlyList<BranchActivityQuietRepository> Unknown);

/// <summary>What the manifest says about a repository, and where it is at the moment.</summary>
public sealed record BranchActivityRepositoryInfo
{
    public int RepositoryId { get; init; }
    public string Name { get; init; } = "";
    public string State { get; init; } = "";
    public string? Coverage { get; init; }
    public string? Policy { get; init; }
    public string? Reason { get; init; }
    public string? Error { get; init; }
    public string? Branch { get; init; }
    public string? ParentRef { get; init; }
    public bool IsParentDetected { get; init; }
    public bool IsReference { get; init; }
    public int? Level { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    public int CommitsShown { get; init; }
    public int CommitCount { get; init; }
    public int SideCount { get; init; }

    /// <summary>The map shows now, and not an earlier moment. Only then <see cref="PendingCount"/> means something.</summary>
    public bool IsLive { get; init; }

    /// <summary>Paths with changes that are not committed; null when it is not known.</summary>
    public int? PendingCount { get; init; }
}

public sealed record BranchActivityOverview
{
    /// <summary>All files by <c>ActivityNetState</c>.</summary>
    public IReadOnlyList<int> Totals { get; init; } = [];

    /// <summary>Null at an earlier moment.</summary>
    public BranchActivityUncommittedOverview? Uncommitted { get; init; }

    /// <summary>The repositories a person has to know something about: the history is not complete, not current or not there.</summary>
    public IReadOnlyList<BranchActivityRepositoryInfo> Notes { get; init; } = [];

    /// <summary>The history was read and has no commit of this branch. Nothing is wrong with them.</summary>
    public IReadOnlyList<BranchActivityQuietRepository> WithoutCommits { get; init; } = [];
    public int FailedCount { get; init; }

    /// <summary>Pairs of repositories that cover each other, because the person put them there.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Overlaps { get; init; } = [];

    /// <summary>On the screen without a name, because there is no room for it.</summary>
    public IReadOnlyList<BranchActivityName> Unnamed { get; init; } = [];
}

/// <param name="Total">All results; <paramref name="Items"/> has the first ones.</param>
/// <param name="Index">The shown result in <paramref name="Items"/>, or -1.</param>
/// <param name="Files">The files that the outline holds while this is searched.</param>
/// <param name="Commits">The commits in its other list.</param>
public sealed record BranchActivitySearch(string Text, int Total, int Index, IReadOnlyList<BranchActivitySearchItem> Items, int Files = 0, int Commits = 0);

/// <param name="Kind"><c>repository</c>, <c>folder</c>, <c>file</c>, <c>commit</c> or <c>author</c>.</param>
/// <param name="Sha">The commit that is shown for it: itself, or the last one of an author.</param>
public sealed record BranchActivitySearchItem(string Kind, string Label, string Repository, string? Sha);

/// <summary>A row of the outline.</summary>
public sealed record BranchActivityOutlineRow
{
    public int RepositoryId { get; init; }
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public BranchActivityNodeKind Kind { get; init; }
    public int Depth { get; init; }

    /// <summary>Which one it is among the <see cref="Siblings"/> rows of the same folder, from 1 on.</summary>
    public int Place { get; init; }
    public int Siblings { get; init; }
    public int Net { get; init; }
    public int Sign { get; init; }

    /// <summary>What the shown commit did to the file (<c>ActivityEventKind</c>), when the outline is of that commit alone. <see cref="TouchedCount"/> is then of the commit too.</summary>
    public int? Change { get; init; }
    public int TouchedCount { get; init; }
    public bool CanExpand { get; init; }
    public bool IsExpanded { get; init; }
    public bool IsSelected { get; init; }

    /// <summary>The shown commit changed this file, or something in this folder, which is closed.</summary>
    public bool IsCurrent { get; init; }

    /// <summary>The state of a repository.</summary>
    public string? State { get; init; }

    /// <summary>Nobody knows now whether something in the repository is not committed. When something is, the working changes are listed in place of the outline.</summary>
    public bool IsUnknown { get; init; }
}

/// <summary>A part of a list that stays in the browser.</summary>
public sealed record BranchActivityPart<TRow>(int Total, IReadOnlyList<TRow> Rows)
{
    public static BranchActivityPart<TRow> Empty { get; } = new(0, []);
}

/// <summary>
/// "Review": what the page needs to open the read-only Changes. A commit of the main line is the step <see cref="StepIndex"/> of
/// <see cref="Generation"/> (<c>IHistoricalChangesReadService.OpenStepAsync</c>); one that a merge brought in has neither
/// (<c>OpenSideCommitAsync</c>), and so do uncommitted files (<c>IUncommittedChangesReadService.OpenAsync</c>). All of it comes from the browser and is checked by these methods.
/// </summary>
public sealed record BranchActivityReview
{
    public string? Generation { get; init; }
    public int? StepIndex { get; init; }
    public int RepositoryId { get; init; }
    public string Sha { get; init; } = "";

    /// <summary>The files of the repository as they are in the folder, and not a commit; <see cref="Sha"/> is empty then.</summary>
    public bool IsUncommitted { get; init; }

    /// <summary>The selected file, when it is in the repository of the commit.</summary>
    public string? Path { get; init; }

    /// <summary><c>commit</c> or <c>branch</c>: what the person chose last.</summary>
    public string Comparison { get; init; } = "commit";

    /// <summary>What is closed in the outline, for the tree of the review. Null while the outline is not shown: then the review has its own.</summary>
    public IReadOnlyList<BranchActivityFolder>? Closed { get; init; }
}
