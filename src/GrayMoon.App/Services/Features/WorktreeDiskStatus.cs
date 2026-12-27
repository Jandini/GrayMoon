namespace GrayMoon.App.Services.Features;

/// <summary>
/// Disk facts about one worktree, obtained from the Worker's InspectWorktree command rather than
/// App-side disk reads (the App never reads repository paths from local disk directly).
/// StatusUnknown is true when the Worker could not be reached or InspectWorktree failed; Exists,
/// IsDirty, HasUpstream, AheadOfUpstream and AheadOfDefault carry no meaning in that case and must
/// not be treated as Missing, clean, or zero commits.
/// </summary>
/// <param name="Branch">Live current branch short name from InspectWorktree; null when detached or unknown (09 SB-2, plan unit I1).</param>
/// <param name="FeatureBranchExists">True when the Feature branch requested from InspectWorktree exists; null when none was requested or the Worker could not confirm.</param>
/// <param name="FeatureBranchAheadOfDefault">Commits on the Feature branch not on the default branch, live from InspectWorktree; null when unknown.</param>
/// <param name="FeatureBranchHasUpstream">True when the Feature branch has a configured upstream; null when unknown.</param>
/// <param name="FeatureBranchAheadOfUpstream">Commits on the Feature branch not on its upstream; null when unknown.</param>
/// <param name="FeatureBranchSha">SHA of the Feature branch tip; null when missing or unknown (D4 lease delete).</param>
/// <param name="WorkingTreeFingerprint">The uncommitted changes in one opaque value; null when they were not asked for or could not be read.</param>
/// <param name="FingerprintError">Why the Worker could not read them, when it said so.</param>
/// <param name="IsUnregisteredFolder">True when the folder exists and Git does not list it as a worktree of the repository.</param>
/// <param name="IsRemovalLeftover">For such a folder: true when it holds only the rest of GrayMoon's own removal, or no files.</param>
/// <param name="IsFinished">False when its create was cut off or its index is lost: git then reports every file as a change. Null when not known.</param>
internal readonly record struct WorktreeDiskStatus(
    bool StatusUnknown,
    bool Exists,
    bool? IsDirty,
    bool? HasUpstream,
    int? AheadOfUpstream,
    int? AheadOfDefault,
    string? UnknownReason,
    bool IsLocked = false,
    string? LockReason = null,
    string? Branch = null,
    bool? FeatureBranchExists = null,
    int? FeatureBranchAheadOfDefault = null,
    bool? FeatureBranchHasUpstream = null,
    int? FeatureBranchAheadOfUpstream = null,
    string? FeatureBranchSha = null,
    string? HeadSha = null,
    int? StagedCount = null,
    int? UnstagedCount = null,
    int? UntrackedCount = null,
    int? ConflictCount = null,
    bool? HasOperationInProgress = null,
    string? WorkingTreeFingerprint = null,
    string? FingerprintError = null,
    bool IsUnregisteredFolder = false,
    bool IsRemovalLeftover = false,
    GrayMoon.Application.Features.UncommittedChanges? Changes = null,
    bool? IsFinished = null)
{
    /// <summary>Why the uncommitted changes cannot be discarded. Null when they can, and when there are none.</summary>
    public string? DiscardUnavailableReason =>
        !Exists || !(IsDirty == true || HasOperationInProgress == true) ? null
        : !string.IsNullOrWhiteSpace(WorkingTreeFingerprint)
            ? string.IsNullOrWhiteSpace(HeadSha) ? "Its checked-out commit could not be read." : null
        : string.IsNullOrWhiteSpace(FingerprintError) ? "Its uncommitted changes could not be read. Update the Worker to discard them."
        : $"Its uncommitted changes could not be read. {FingerprintError.Trim()}";

    public static WorktreeDiskStatus Unknown(string reason) => new(true, false, null, null, null, null, reason);

    /// <summary>The folder is there and Git does not know it as a worktree: nothing else is known about it.</summary>
    public static WorktreeDiskStatus UnregisteredFolder(bool isRemovalLeftover) =>
        new(false, true, null, null, null, null, null, IsUnregisteredFolder: true, IsRemovalLeftover: isRemovalLeftover);

    public static WorktreeDiskStatus Known(
        bool exists, bool? isDirty, bool? hasUpstream, int? aheadOfUpstream, int? aheadOfDefault,
        bool isLocked = false, string? lockReason = null, string? branch = null,
        bool? featureBranchExists = null, int? featureBranchAheadOfDefault = null,
        bool? featureBranchHasUpstream = null, int? featureBranchAheadOfUpstream = null,
        string? featureBranchSha = null,
        string? headSha = null, int? stagedCount = null, int? unstagedCount = null, int? untrackedCount = null,
        int? conflictCount = null, bool? hasOperationInProgress = null,
        string? workingTreeFingerprint = null, string? fingerprintError = null,
        GrayMoon.Application.Features.UncommittedChanges? changes = null, bool? isFinished = null) =>
        new(false, exists, isDirty, hasUpstream, aheadOfUpstream, aheadOfDefault, null, isLocked, lockReason,
            branch, featureBranchExists, featureBranchAheadOfDefault, featureBranchHasUpstream, featureBranchAheadOfUpstream,
            featureBranchSha, headSha, stagedCount, unstagedCount, untrackedCount, conflictCount, hasOperationInProgress,
            workingTreeFingerprint, fingerprintError, Changes: changes, IsFinished: isFinished);
}
