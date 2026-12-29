namespace GrayMoon.Application.Features;

public enum FeatureAdditionStatus
{
    /// <summary>A member now.</summary>
    Succeeded = 0,

    /// <summary>It was a member before.</summary>
    NoOp = 1,

    /// <summary>Tried, and it is not a member. When it has a row, the same call tries it again.</summary>
    Failed = 2,

    /// <summary>Refused: nothing was stored for it.</summary>
    Blocked = 3,
}

/// <summary>Why one repository was not added. <see cref="FeatureAdditionAnswers.OfRepository"/> has what follows from each.</summary>
public static class FeatureAdditionReasons
{
    public const string Collision = "Collision";
    public const string FetchFailed = "FetchFailed";

    /// <summary>GrayMoon has no connector token for the repository.</summary>
    public const string NoConnectorToken = "NoConnectorToken";
    public const string UnpushedCommits = "UnpushedCommits";

    /// <summary>The parent branch is only on this computer, and the caller did not allow it to be published.</summary>
    public const string PublicationRequired = "PublicationRequired";

    /// <summary>The parent branch or its commit could not be found, for another cause than the ones above.</summary>
    public const string ParentNotRead = "ParentNotRead";

    public const string WorktreeFailed = "WorktreeFailed";

    /// <summary>The worktree is there, and its state or its projects could not be read or stored.</summary>
    public const string ProjectionFailed = "ProjectionFailed";

    /// <summary>
    /// The projects of a repository that is in the Feature already could not be read. The message names it. The new repository
    /// is not the cause.
    /// </summary>
    public const string MemberNotReadable = "MemberNotReadable";
    public const string NeedsRepair = "NeedsRepair";
    public const string FeatureRemoving = "FeatureRemoving";

    /// <summary>Only Repair asks: the Worker did not say whether the worktree is complete.</summary>
    public const string WorktreeNotChecked = "WorktreeNotChecked";
}

/// <summary>Why a whole call was refused before anything was changed. <see cref="FeatureAdditionAnswers.OfCall"/> has what follows from each.</summary>
public static class FeatureAdditionRefusals
{
    public const string NotAFeature = "NotAFeature";

    /// <summary>The call names no repository.</summary>
    public const string EmptyScope = "EmptyScope";
    public const string UnknownRepositories = "UnknownRepositories";
    public const string WorkerUnavailable = "WorkerUnavailable";
    public const string FeatureNeedsRepair = "FeatureNeedsRepair";

    /// <summary>The Feature is still being created.</summary>
    public const string FeatureNotReady = "FeatureNotReady";

    /// <summary>The versions of a Feature that was just created are still being read.</summary>
    public const string VersionsNotReady = "VersionsNotReady";

    /// <summary>What a creation that failed left. It never becomes a Feature.</summary>
    public const string FeatureNotCreated = "FeatureNotCreated";
    public const string FeatureBeingRemoved = "FeatureBeingRemoved";

    /// <summary>A removal stopped before its end, and a person continues it.</summary>
    public const string RemovalNotFinished = "RemovalNotFinished";

    /// <summary>The removal of the Feature was confirmed and waits for the work that runs.</summary>
    public const string ContextRemoving = "ContextRemoving";
    public const string OperationBusy = "OperationBusy";
}

/// <summary>What follows from each reason. A reason that is not listed throws, so a new one cannot be answered with nothing to do.</summary>
public static class FeatureAdditionAnswers
{
    /// <summary>
    /// The answer for one repository. <see cref="FeatureAdditionReasons.Collision"/> is a refusal before anything was stored;
    /// for a repository that has a row already the caller answers <see cref="FeatureAdditionStatus.Failed"/>.
    /// </summary>
    public static (FeatureAdditionStatus Status, string NextAction) OfRepository(string reason) => reason switch
    {
        FeatureAdditionReasons.Collision => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.AskUser),
        FeatureAdditionReasons.FetchFailed => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.RetrySameCall),
        FeatureAdditionReasons.NoConnectorToken => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.AskUser),
        FeatureAdditionReasons.UnpushedCommits => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.PushParentBranch),
        FeatureAdditionReasons.PublicationRequired => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.PushParentBranch),
        FeatureAdditionReasons.ParentNotRead => (FeatureAdditionStatus.Failed, FeatureAdditionNextActions.RetrySameCall),
        FeatureAdditionReasons.WorktreeFailed => (FeatureAdditionStatus.Failed, FeatureAdditionNextActions.RetrySameCall),
        FeatureAdditionReasons.ProjectionFailed => (FeatureAdditionStatus.Failed, FeatureAdditionNextActions.RetrySameCall),
        FeatureAdditionReasons.MemberNotReadable => (FeatureAdditionStatus.Failed, FeatureAdditionNextActions.AskUser),
        FeatureAdditionReasons.NeedsRepair => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.Repair),
        FeatureAdditionReasons.FeatureRemoving => (FeatureAdditionStatus.Blocked, FeatureAdditionNextActions.AskUser),
        FeatureAdditionReasons.WorktreeNotChecked => (FeatureAdditionStatus.Failed, FeatureAdditionNextActions.RetrySameCall),
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason has no answer."),
    };

    /// <summary>The next action of a call that was refused as a whole.</summary>
    public static string OfCall(string refusal) => refusal switch
    {
        FeatureAdditionRefusals.NotAFeature => FeatureAdditionNextActions.FixArguments,
        FeatureAdditionRefusals.EmptyScope => FeatureAdditionNextActions.FixArguments,
        FeatureAdditionRefusals.UnknownRepositories => FeatureAdditionNextActions.FixArguments,
        FeatureAdditionRefusals.WorkerUnavailable => FeatureAdditionNextActions.StartWorker,
        FeatureAdditionRefusals.FeatureNeedsRepair => FeatureAdditionNextActions.Repair,
        FeatureAdditionRefusals.FeatureNotReady => FeatureAdditionNextActions.Wait,
        FeatureAdditionRefusals.VersionsNotReady => FeatureAdditionNextActions.Wait,
        FeatureAdditionRefusals.FeatureNotCreated => FeatureAdditionNextActions.CreateWithDifferentName,
        FeatureAdditionRefusals.FeatureBeingRemoved => FeatureAdditionNextActions.Wait,
        FeatureAdditionRefusals.RemovalNotFinished => FeatureAdditionNextActions.AskUser,
        FeatureAdditionRefusals.ContextRemoving => FeatureAdditionNextActions.ListContexts,
        FeatureAdditionRefusals.OperationBusy => FeatureAdditionNextActions.RetrySameCall,
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "The refusal has no answer."),
    };
}

/// <summary>What the caller does next, for one repository or for the whole call.</summary>
public static class FeatureAdditionNextActions
{
    public const string RetrySameCall = "RetrySameCall";
    public const string PushParentBranch = "PushParentBranch";
    public const string Repair = "Repair";
    public const string AskUser = "AskUser";
    public const string Wait = "Wait";
    public const string FixArguments = "FixArguments";
    public const string StartWorker = "StartWorker";

    /// <summary>The Feature is going away: look which ones there are.</summary>
    public const string ListContexts = "ListContexts";
    public const string CreateWithDifferentName = "CreateWithDifferentName";

    /// <summary>The Feature was created without this repository: it is added now, because the name cannot be created again.</summary>
    public const string AddRepositories = "AddRepositories";
}

/// <summary>Why the parent of a new repository is not the parent branch of the members.</summary>
public static class FeatureDefaultBranchReasons
{
    /// <summary>The repository does not have the parent branch of the members.</summary>
    public const string NoSuchBranch = "NoSuchBranch";

    /// <summary>The members come from different parent branches.</summary>
    public const string MembersDiffer = "MembersDiffer";

    /// <summary>No member has a parent branch.</summary>
    public const string NoParentRecorded = "NoParentRecorded";

    /// <summary>
    /// Not the default branch: the repository has no origin and no branch with a usual default name, so the parent is the
    /// branch that the main checkout is on.
    /// </summary>
    public const string CheckedOutBranch = "CheckedOutBranch";
}

/// <summary>What became of one repository that a Feature was asked to take.</summary>
public sealed record FeatureAdditionRepository(int RepositoryId, string RepositoryName, FeatureAdditionStatus Status)
{
    /// <summary>One sentence for a person. Null when there is nothing to say.</summary>
    public string? Message { get; init; }

    /// <summary>One of <see cref="FeatureAdditionReasons"/>, or null.</summary>
    public string? Reason { get; init; }

    /// <summary>One of <see cref="FeatureAdditionNextActions"/>, or null.</summary>
    public string? NextAction { get; init; }

    /// <summary>The worktree folder. Null when there is no worktree.</summary>
    public string? Folder { get; init; }

    /// <summary>The Feature branch, or the tag of a repository on a tag. Null for a read only snapshot.</summary>
    public string? Branch { get; init; }

    public string? ParentBranch { get; init; }

    public string? BaseCommit { get; init; }

    /// <summary>One of <see cref="FeatureDefaultBranchReasons"/> when another branch than the parent of the members was used, or null.</summary>
    public string? UsedDefaultBranch { get; init; }

    /// <summary>How many commits the local parent branch has that origin does not; they are not in the Feature. Null for none.</summary>
    public int? LocalOnlyCommits { get; init; }

    /// <summary>The parent branch when this call published its name on origin, or null.</summary>
    public string? PublishedParent { get; init; }

    /// <summary>The parent branch when it is only on this computer and stays so, because the repository is archived, or null.</summary>
    public string? UnpublishedParent { get; init; }

    /// <summary>The request did not name it: the Workspace repository is in every Feature.</summary>
    public bool IsAddedAutomatically { get; init; }
}

/// <summary>The answer to adding repositories to a Feature.</summary>
public sealed record FeatureAdditionResult(IReadOnlyList<FeatureAdditionRepository> Repositories)
{
    /// <summary>Why the whole call was refused; nothing was changed. Null when each repository has its own answer.</summary>
    public string? Error { get; init; }

    /// <summary>One of <see cref="FeatureAdditionRefusals"/> for a refused call, or null.</summary>
    public string? Reason { get; init; }

    /// <summary>One of <see cref="FeatureAdditionNextActions"/> for a refused call, or null.</summary>
    public string? NextAction { get; init; }

    /// <summary>Every repository of the call is a member now.</summary>
    public bool Success => Error is null && Repositories.All(r => r.Status is FeatureAdditionStatus.Succeeded or FeatureAdditionStatus.NoOp);

    /// <summary>
    /// The repositories are members, and the dependency levels and counts of the Feature are behind. The next sync of the
    /// Feature writes them.
    /// </summary>
    public bool IsRecomputeOwed { get; init; }

    /// <summary>The folder of the Feature. Null for a refused call.</summary>
    public string? RootFolder { get; init; }

    /// <param name="reason">One of <see cref="FeatureAdditionRefusals"/>.</param>
    public static FeatureAdditionResult Refused(string reason, string error) =>
        new([]) { Reason = reason, Error = error, NextAction = FeatureAdditionAnswers.OfCall(reason) };
}
