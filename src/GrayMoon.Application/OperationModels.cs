using System.Globalization;
using System.Text.Json.Serialization;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.Application;

/// <summary>
/// One progress report of a running operation. <see cref="Message"/> is the short single line every reader can show.
/// The structured parts are optional and are what a reader shows apart from the message: <see cref="Stage"/> (the
/// dependency level or merge wave), <see cref="Wait"/> (what the operation waits for, since when and until when) and
/// <see cref="Repositories"/> (one row per repository the current step is about). Times are timestamps, never a
/// countdown: a reader draws the clock, so a producer reports again only when the state really changes.
/// Each report replaces the previous one as a whole.
/// </summary>
public sealed record OperationProgress(string Message, int? Completed = null, int? Total = null)
{
    public OperationStage? Stage { get; init; }

    public OperationWait? Wait { get; init; }

    public IReadOnlyList<OperationRepositoryProgress>? Repositories { get; init; }

    /// <summary>True when the report carries any structured part beside the message.</summary>
    [JsonIgnore]
    public bool HasDetail => Stage is not null || Wait is not null || Repositories is { Count: > 0 };

    /// <summary>
    /// Value equality that also compares <see cref="Repositories"/> row by row (a record compares the list by
    /// reference). A producer or an operation uses it to tell a real change from a repeated report.
    /// </summary>
    public bool SameAs(OperationProgress? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        return Message == other.Message
            && Completed == other.Completed
            && Total == other.Total
            && Stage == other.Stage
            && Wait == other.Wait
            && (Repositories ?? []).SequenceEqual(other.Repositories ?? []);
    }

    /// <summary>
    /// The report for a wait on CI checks: message "Waiting for CI", a <see cref="OperationWaitReason.Checks"/> wait whose
    /// found and needed are the repositories done and all <paramref name="repositories"/> that have CI, and the rows
    /// themselves. A repository without CI keeps its row but is not counted: there is nothing of it to wait for.
    /// </summary>
    public static OperationProgress WaitingForChecks(
        OperationStage? stage,
        DateTimeOffset since,
        DateTimeOffset? deadline,
        IReadOnlyList<OperationRepositoryProgress> repositories)
        => new("Waiting for CI")
        {
            Stage = stage,
            Wait = new OperationWait(OperationWaitReason.Checks, since, deadline, repositories.Count(r => r.ChecksDone), repositories.Count(r => r.Phase != OperationRepositoryPhase.NoChecks)),
            Repositories = repositories,
        };
}

/// <summary>What <see cref="OperationStage.Number"/> counts.</summary>
public enum OperationStageKind
{
    /// <summary>A dependency level (update, push, merge).</summary>
    Level,

    /// <summary>A merge wave.</summary>
    Wave,
}

/// <summary>Where a multi-step operation is: dependency level 5 of 7, or wave 2. <see cref="Of"/> is the highest one of the run, when known.</summary>
public sealed record OperationStage(OperationStageKind Kind, int Number, int? Of = null)
{
    public static OperationStage Level(int level, int? of = null) => new(OperationStageKind.Level, level, of is { } o && o >= level ? o : null);

    public static OperationStage Wave(int wave, int? of = null) => new(OperationStageKind.Wave, wave, of is { } o && o >= wave ? o : null);
}

/// <summary>What an operation waits for.</summary>
public enum OperationWaitReason
{
    /// <summary>Packages to appear in their registry (synchronized push).</summary>
    Packages,

    /// <summary>CI checks on pushed commits or pull requests.</summary>
    Checks,
}

/// <summary>
/// A wait: why, since when, until when it gives up (<see cref="Deadline"/>, null when it has no timeout), and how many of
/// the awaited things are there (<see cref="Found"/> of <see cref="Needed"/>).
/// </summary>
public sealed record OperationWait(
    OperationWaitReason Reason,
    DateTimeOffset Since,
    DateTimeOffset? Deadline = null,
    int? Found = null,
    int? Needed = null);

/// <summary>Where one repository is in the current step.</summary>
public enum OperationRepositoryPhase
{
    Pending,
    Pushing,
    Pushed,
    WaitingForChecks,
    ChecksPassed,
    ChecksFailed,

    /// <summary>The repository has no CI for this commit, so nothing is waited for.</summary>
    NoChecks,
    Merging,
    Merged,
    Failed,
}

/// <summary>
/// One repository of the current step: its phase, the pull request and full commit SHA it is about, and its CI check
/// counts. A reader shows these only in details (a tooltip, an expandable list, the MCP receipt), never as rows that
/// grow a fixed-size tile.
/// </summary>
public sealed record OperationRepositoryProgress(
    string Name,
    OperationRepositoryPhase Phase,
    int? PullRequestNumber = null,
    string? Sha = null,
    int Passed = 0,
    int Failed = 0,
    int Running = 0)
{
    /// <summary>True once this repository's checks have finished, passed or failed.</summary>
    [JsonIgnore]
    public bool ChecksDone => Phase is OperationRepositoryPhase.ChecksPassed or OperationRepositoryPhase.ChecksFailed
        or OperationRepositoryPhase.Merging or OperationRepositoryPhase.Merged;

    /// <summary>True when a check of this repository failed.</summary>
    [JsonIgnore]
    public bool ChecksFailed => Failed > 0 || Phase == OperationRepositoryPhase.ChecksFailed;

    /// <summary>
    /// A row for a repository whose CI checks are counted: still waiting while any check runs or none was seen yet,
    /// failed when one failed, passed otherwise.
    /// </summary>
    public static OperationRepositoryProgress Checks(string name, int? pullRequestNumber, string? sha, int passed, int failed, int running)
    {
        var phase = running > 0 || passed + failed == 0
            ? OperationRepositoryPhase.WaitingForChecks
            : failed > 0 ? OperationRepositoryPhase.ChecksFailed : OperationRepositoryPhase.ChecksPassed;
        return new OperationRepositoryProgress(name, phase, pullRequestNumber, sha, passed, failed, running);
    }
}

/// <summary>
/// Tracks one CI wait over several repositories and reports it through <paramref name="progress"/> as
/// <see cref="OperationProgress.WaitingForChecks"/>. <see cref="Seed"/> creates one row per repository; each
/// <see cref="Update"/> changes that row in place, so the rows of the other repositories stay. A report goes out only
/// when a row really changed, so a polling caller can call <see cref="Update"/> on every poll. Thread-safe.
/// </summary>
public sealed class ChecksWaitProgress(
    IProgress<OperationProgress>? progress,
    OperationStage? stage,
    DateTimeOffset since,
    DateTimeOffset? deadline = null)
{
    private readonly object _gate = new();
    private readonly List<OperationRepositoryProgress> _rows = [];
    private OperationProgress? _last;

    /// <summary>Adds a waiting row for each repository not yet tracked, then reports.</summary>
    public void Seed(IEnumerable<(string Name, int? PullRequestNumber, string? Sha)> repositories)
    {
        lock (_gate)
        {
            foreach (var (name, pr, sha) in repositories)
            {
                if (_rows.All(r => !string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                    _rows.Add(new OperationRepositoryProgress(name, OperationRepositoryPhase.WaitingForChecks, pr, sha));
            }

            PublishLocked();
        }
    }

    /// <summary>Sets one repository's check counts (adding its row when it was not seeded) and reports when anything changed.</summary>
    public void Update(string name, int? pullRequestNumber, string? sha, int passed, int failed, int running)
        => Set(OperationRepositoryProgress.Checks(name, pullRequestNumber, sha, passed, failed, running));

    /// <summary>Marks a repository that has no CI: its row stays, and it leaves the found and needed counts.</summary>
    public void SetNoChecks(string name, int? pullRequestNumber, string? sha)
        => Set(new OperationRepositoryProgress(name, OperationRepositoryPhase.NoChecks, pullRequestNumber, sha));

    /// <summary>Replaces one repository's row (for example with <see cref="OperationRepositoryPhase.Merged"/>) and reports when it changed.</summary>
    public void Set(OperationRepositoryProgress row)
    {
        lock (_gate)
        {
            var index = _rows.FindIndex(r => string.Equals(r.Name, row.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                _rows.Add(row);
            else
                _rows[index] = row;
            PublishLocked();
        }
    }

    /// <summary>The current report; null before the first <see cref="Seed"/> or <see cref="Update"/>.</summary>
    public OperationProgress? Current
    {
        get
        {
            lock (_gate)
                return _last;
        }
    }

    private void PublishLocked()
    {
        var next = OperationProgress.WaitingForChecks(stage, since, deadline, _rows.ToArray());
        if (next.SameAs(_last))
            return;
        _last = next;
        progress?.Report(next);
    }
}

public sealed record OperationResult(
    bool Success,
    string? Error = null,
    IReadOnlyDictionary<int, string>? RepoErrors = null,
    IReadOnlyDictionary<int, string>? LevelErrors = null)
{
    /// <summary>
    /// Repositories the policy left out of the run, with the reason. Part of the REST response and shown
    /// to the user as information.
    /// </summary>
    public IReadOnlyList<RepositorySkip> Skipped { get; init; } = [];

    /// <summary>
    /// The repositories whose push the Worker confirmed. Null from an operation that does not report it, which says nothing
    /// about the push. Not part of the JSON.
    /// </summary>
    [JsonIgnore]
    public IReadOnlySet<int>? PushedRepositoryIds { get; init; }

    /// <summary>
    /// Per-repository outcome of a successful Remove Feature (D2): worktree removed, local branch
    /// outcome and leftover-files report. Null for every other operation that returns this type, and
    /// for a Remove Feature that did not succeed (the error path already reports via <see cref="Error"/>).
    /// </summary>
    public IReadOnlyList<RemoveFeatureRepositoryReport>? RemoveFeatureReport { get; init; }

    /// <summary>
    /// For a successful Remove Feature that left files in use behind: the Feature folder, now marked pending deletion
    /// (<c>GRAYMOON-PENDING-DELETE.md</c>) and removed later by a background cleanup. Null when nothing was left.
    /// </summary>
    public string? RemoveFeaturePendingDeletionFolder { get; init; }

    /// <summary>
    /// For a successful Remove Feature: the Feature folder when it was kept. <see cref="Warnings"/> says the same in words,
    /// so this is not part of the JSON.
    /// </summary>
    [JsonIgnore]
    public KeptFeatureFolder? RemoveFeatureKeptFolder { get; init; }

    /// <summary>
    /// For a Remove Feature that pulled the main checkouts first (<see cref="Features.RemoveFeatureOptions.PullWorkspace"/>):
    /// what became of each one, also when the removal itself failed. Null when no pull was asked for. Not part of the JSON.
    /// </summary>
    [JsonIgnore]
    public PullBehindResult? WorkspacePull { get; init; }

    /// <summary>
    /// What went wrong in a follow-up step of a run whose main work succeeded (a package restore that failed after
    /// the push landed). <see cref="Success"/> stays true; the caller reports these as "done with a warning", never
    /// as a failure and never silently. Null when there is nothing to warn about. A return to default that failed for some
    /// repositories has them too, for those that did return; the caller says both.
    /// </summary>
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>
    /// The <see cref="Warnings"/> of a return to default by repository id, for a caller that reports each repository. Null from
    /// other operations and without warnings. Not part of the JSON, which has the texts.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<int, string>? RepoWarnings { get; init; }

    /// <summary>One line that sums up <see cref="Warnings"/> for a toast or a response message. Null without warnings.</summary>
    public string? WarningSummary { get; init; }

    /// <summary>True for a successful run that has something to warn about.</summary>
    public bool HasWarnings => Success && Warnings is { Count: > 0 };

    /// <summary>
    /// The typed outcome of the run: every target with the outcome of each of its steps, stable reason codes and
    /// whether derived state is ready. Filled by operations that report per-target, per-step outcomes (Remove Feature
    /// first), also when <see cref="Success"/> is false, so a caller reads what was done without parsing
    /// <see cref="Error"/>. Null for operations that do not produce one yet; a null value is left out of the JSON, so
    /// the response of those operations is unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OperationOutcome? Outcome { get; init; }

    public static OperationResult Ok(
        IReadOnlyDictionary<int, string>? repoErrors = null,
        IReadOnlyDictionary<int, string>? levelErrors = null)
        => new(true, null, repoErrors, levelErrors);

    public static OperationResult Fail(
        string error,
        IReadOnlyDictionary<int, string>? repoErrors = null,
        IReadOnlyDictionary<int, string>? levelErrors = null)
        => new(false, error, repoErrors, levelErrors);
}

/// <summary>
/// The folder of a Feature that is gone, left on the disk for the person to look at. <paramref name="Message"/> names the
/// folder, says why it is there and what to do.
/// </summary>
public sealed record KeptFeatureFolder(string Path, string Message);

/// <summary>Outcome of the local Feature branch delete for one repository, in a Remove Feature report (D2).</summary>
public enum RemoveFeatureBranchOutcome
{
    /// <summary>Tag-pinned repository; this Feature never had a branch to delete.</summary>
    NotApplicable = 0,
    Deleted = 1,
    /// <summary>Delete was refused because the branch has commits not on the default branch and force was not authorized.</summary>
    KeptUnmerged = 2,
    Failed = 3,
    /// <summary>User left "Delete local Feature branches" unticked (D4).</summary>
    Kept = 4
}

/// <summary>Outcome of the remote Feature branch delete for one repository, in a Remove Feature report (D4).</summary>
public enum RemoveFeatureRemoteBranchOutcome
{
    /// <summary>No remote Feature branch, or remote delete was not requested for this repository.</summary>
    NotApplicable = 0,
    Deleted = 1,
    /// <summary>User left "Delete remote Feature branches" unticked.</summary>
    Kept = 2,
    /// <summary>Remote tip no longer matched the Feature's local tip (lease refused).</summary>
    RefusedLease = 3,
    Failed = 4,
    /// <summary>Kept: the branch was pushed only after the details the person agreed to were read.</summary>
    PushedAfterReview = 5
}

/// <summary>
/// One repository's outcome from a successful Remove Feature, for the report shown to the user (D2).
/// </summary>
public sealed record RemoveFeatureRepositoryReport(
    int WorkspaceRepositoryId,
    string RepositoryName,
    bool WorktreeRemoved,
    RemoveFeatureBranchOutcome BranchOutcome,
    string? BranchMessage,
    bool ResidueRemaining,
    int ResidueFileCount,
    IReadOnlyList<string>? ResidueSampleFiles,
    string? ResidueMessage,
    /// <summary>
    /// When the worktree was not on its Feature branch at remove time (09 SB-2), the branch (or
    /// "(detached commit)") that was actually kept; the Feature branch named by
    /// <see cref="BranchOutcome"/> is what was deleted. Null when there was no drift.
    /// </summary>
    string? KeptBranchName = null,
    RemoveFeatureRemoteBranchOutcome RemoteBranchOutcome = RemoveFeatureRemoteBranchOutcome.NotApplicable,
    string? RemoteBranchMessage = null);

/// <summary>
/// Result of a dependency-update run. <see cref="Success"/> is false when any repo or workspace-level
/// error was reported; chained push (Prepare Workspace / Update and Push) must not run in that case.
/// An empty <see cref="SyncedRepoIds"/> with <see cref="Success"/> true means nothing needed updating.
/// </summary>
public sealed record DependencyUpdateRunResult(bool Success, IReadOnlySet<int> SyncedRepoIds)
{
    /// <summary>
    /// Repositories the policy left out of the run, with the reason. Part of the REST response and shown
    /// to the user as information.
    /// </summary>
    public IReadOnlyList<RepositorySkip> Skipped { get; init; } = [];

    /// <summary>
    /// The repositories the Feature does not have and a repository of the run depends on. The run changed neither them nor
    /// what refers to them. Null when there is none; the REST response then does not have it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AbsentDependency>? AbsentDependencies { get; init; }

    public static DependencyUpdateRunResult Ok(IReadOnlySet<int>? syncedRepoIds = null)
        => new(true, syncedRepoIds ?? new HashSet<int>());

    public static DependencyUpdateRunResult Failed()
        => new(false, new HashSet<int>());

    public bool ShouldChainPush(bool pushRequested) => pushRequested && Success;
}

/// <summary>A repository that the Feature does not have, and that repositories of an Update depend on.</summary>
/// <param name="Kinds">What the dependencies are: package reference, generated package, version file or custom dependency.</param>
/// <param name="Dependents">The names of the repositories that depend on it.</param>
public sealed record AbsentDependency(int RepositoryId, string RepositoryName, IReadOnlyList<string> Kinds, IReadOnlyList<string> Dependents)
{
    public string Message { get; } =
        $"Not in this Feature. {string.Join(", ", Dependents)} {(Dependents.Count == 1 ? "depends" : "depend")} on it ({string.Join(", ", Kinds)}), "
        + "and Update left that as it is. gm_feature_add_repositories adds it when it has to change too.";
}

/// <summary>
/// Outcome of a pipelined Update and Push. When <see cref="Pipelined"/> is false nothing ran (the push lane was not
/// possible) and the caller runs the sequential update-then-push. Otherwise <see cref="Update"/> and <see cref="Push"/>
/// are the outcomes of the two lanes, whose errors were also reported live through the callbacks.
/// </summary>
public sealed record UpdateAndPushResult(bool Pipelined, DependencyUpdateRunResult Update, OperationResult? Push, int PushedRepoCount = 0)
{
    public static UpdateAndPushResult NotPipelined { get; } = new(false, DependencyUpdateRunResult.Ok(), null);

    public bool Success => Update.Success && (Push?.Success ?? true);

    /// <summary>Repositories the policy left out of either lane.</summary>
    public IReadOnlyList<RepositorySkip> Skipped => [.. Update.Skipped, .. Push?.Skipped ?? []];
}

/// <summary>
/// Outcome of Prepare Workspace. When <see cref="BranchesCreated"/> is false the branch stage did not succeed in every
/// targeted repository (<see cref="BranchErrors"/> names them) and nothing after it ran: no dependency update, commit,
/// push plan or push. Branches already created stay on disk. Otherwise <see cref="Update"/> is the sequential dependency
/// update and <see cref="Combined"/> the combined Update and Push (the shared entry point, including a normal push that
/// waits for the user's approval), whichever ran. <see cref="PushPending"/> asks the caller to run the established Push Only.
/// </summary>
public sealed record PrepareWorkspaceResult(
    bool BranchesCreated,
    IReadOnlyDictionary<int, string> BranchErrors,
    DependencyUpdateRunResult? Update = null,
    UpdateAndPushExecutionResult? Combined = null,
    bool PushPending = false)
{
    /// <summary>Repositories the policy left out of the branch stage (reference repositories).</summary>
    public IReadOnlyList<RepositorySkip> BranchSkipped { get; init; } = [];

    /// <summary>
    /// Names of the repositories where the branch was already there when the branch stage ran. It was checked out as
    /// it is, so it may not be based on the chosen base, and the later stages ran on it. Reported to the user as a
    /// warning (<see cref="BranchAlreadyExistedWarning"/>) and part of the REST response.
    /// </summary>
    public IReadOnlyList<string> BranchAlreadyExisted { get; init; } = [];

    /// <summary>Repositories the policy left out of any stage, each named once.</summary>
    public IReadOnlyList<RepositorySkip> Skipped =>
        [.. BranchSkipped.Concat(Update?.Skipped ?? []).Concat(Combined?.Skipped ?? []).DistinctBy(skip => skip.RepositoryId)];

    public const string BranchesStoppedMessage =
        "Prepare Workspace stopped: branches could not be created in all selected repositories. No dependency updates or pushes were started.";

    public static PrepareWorkspaceResult BranchesFailed(IReadOnlyDictionary<int, string> branchErrors) => new(false, branchErrors);

    public bool Success => BranchesCreated && (Update?.Success ?? true) && (Combined?.Success ?? true);

    public IReadOnlySet<int> SyncedRepoIds => Combined?.Update?.SyncedRepoIds ?? Update?.SyncedRepoIds ?? new HashSet<int>();
}

/// <summary>
/// <see cref="IProgress{T}"/> that runs the callback on the reporting thread, before <c>Report</c> returns.
/// <see cref="Progress{T}"/> posts each report to the synchronization context it was created on, or to the thread
/// pool when there is none (a job body, a REST request): a report can then arrive after a later one, or after the
/// operation has already returned its result. Services build their progress adapters on this class. The callback
/// runs on the operation's thread, so it must not touch page state; a page that needs its callback on the
/// dispatcher creates a <see cref="Progress{T}"/> there, or dispatches itself.
/// </summary>
public sealed class SynchronousOperationProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
{
    public void Report(OperationProgress value) => report(value);
}

public static class OperationProgressExtensions
{
    public static void Report(
        this IProgress<OperationProgress>? progress,
        string message,
        int? completed = null,
        int? total = null)
        => progress?.Report(new OperationProgress(message, completed, total));

    public static Action<string> ToMessageAction(this IProgress<OperationProgress>? progress)
        => message => progress.Report(message);

    /// <summary>
    /// Message-only adapter for a caller that has nothing but a string sink. Drops the structured parts; a caller that
    /// can keep them reports the <see cref="OperationProgress"/> itself.
    /// </summary>
    public static IProgress<OperationProgress> ToOperationProgress(this Action<string> report)
        => new SynchronousOperationProgress(p => report(p.Message));

    /// <summary>
    /// Stamps <paramref name="stage"/> on every report that has no stage of its own, so the steps of one dependency
    /// level (or wave) report plain messages and the reader still sees the level apart from the message.
    /// </summary>
    public static IProgress<OperationProgress>? WithStage(this IProgress<OperationProgress>? progress, OperationStage stage)
        => progress is null ? null : new SynchronousOperationProgress(p => progress.Report(p.Stage is null ? p with { Stage = stage } : p));

    /// <summary>
    /// Reports a result's errors. A successful result that carries warnings is not an error: its one-line summary
    /// goes to <paramref name="showWarning"/> (to <paramref name="showError"/> when the caller has no warning
    /// surface, so it is never dropped).
    /// </summary>
    /// <param name="showInformation">
    /// Receives the sentence that names the repositories the run left out (read-only, on a tag). Only called when
    /// there is no error and no warning to report, so it never replaces one. Without it skips are not shown.
    /// </param>
    /// <param name="nameOf">The name of a repository; without it, or when it has none, the error has the id.</param>
    public static void ShowRepoErrors(
        this OperationResult result,
        Action<string> showError,
        Action<string>? showWarning = null,
        Action<string>? showInformation = null,
        Func<int, string?>? nameOf = null)
    {
        if (showInformation != null
            && result.Success
            && !result.HasWarnings
            && result.RepoErrors is not { Count: > 0 }
            && RepositorySkipSummary.Describe(result.Skipped) is { } skipped)
        {
            showInformation(skipped);
            return;
        }

        if (result.HasWarnings)
        {
            (showWarning ?? showError)(result.WarningSummary ?? string.Join(Environment.NewLine, result.Warnings!));
            return;
        }

        if (result.RepoErrors is { Count: > 0 })
        {
            foreach (var (id, err) in result.RepoErrors)
                showError($"{nameOf?.Invoke(id) ?? id.ToString(CultureInfo.InvariantCulture)}: {err}");
            return;
        }

        if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
            showError(result.Error);
    }
}
