using System.Text.Json.Serialization;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.Application;

public sealed record OperationProgress(string Message, int? Completed = null, int? Total = null);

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
    /// What went wrong in a follow-up step of a run whose main work succeeded (a package restore that failed after
    /// the push landed). <see cref="Success"/> stays true; the caller reports these as "done with a warning", never
    /// as a failure and never silently. Null when there is nothing to warn about, and always null on a failure.
    /// </summary>
    public IReadOnlyList<string>? Warnings { get; init; }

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
    Failed = 4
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

    public static DependencyUpdateRunResult Ok(IReadOnlySet<int>? syncedRepoIds = null)
        => new(true, syncedRepoIds ?? new HashSet<int>());

    public static DependencyUpdateRunResult Failed()
        => new(false, new HashSet<int>());

    public bool ShouldChainPush(bool pushRequested) => pushRequested && Success;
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

    public static IProgress<OperationProgress> ToOperationProgress(this Action<string> report)
        => new SynchronousOperationProgress(p => report(p.Message));

    /// <summary>
    /// Reports a result's errors. A successful result that carries warnings is not an error: its one-line summary
    /// goes to <paramref name="showWarning"/> (to <paramref name="showError"/> when the caller has no warning
    /// surface, so it is never dropped).
    /// </summary>
    /// <param name="showInformation">
    /// Receives the sentence that names the repositories the run left out (read-only, on a tag). Only called when
    /// there is no error and no warning to report, so it never replaces one. Without it skips are not shown.
    /// </param>
    public static void ShowRepoErrors(
        this OperationResult result,
        Action<string> showError,
        Action<string>? showWarning = null,
        Action<string>? showInformation = null)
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
                showError($"{id}: {err}");
            return;
        }

        if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
            showError(result.Error);
    }
}
