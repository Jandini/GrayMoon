using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Jobs.Requests;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests;

/// <summary>What a command has to answer when the folder it was sent to is not a repository of its own.</summary>
public enum Expected
{
    /// <summary>The command needs a repository: it fails.</summary>
    Failure,

    /// <summary>The answer has no success flag: it carries nothing that belongs to the repository above.</summary>
    NothingOfTheOuterRepository,
}

/// <summary>One command as the App sends it to the inner repository of <see cref="NestedRepositoryScenario"/>.</summary>
internal sealed record NestedCommandCase(string Name, string Command, Expected Expected, Func<NestedRepositoryScenario, object> Request)
{
    private static T For<T>(NestedRepositoryScenario s, T request) where T : WorkspaceCommandRequest
    {
        request.WorkspaceRoot = s.WorkspaceRoot;
        return request;
    }

    public static readonly IReadOnlyList<NestedCommandCase> All =
    [
        // Changes
        new("stage a file", "StageGitChanges", Expected.Failure, s => For(s, new StageGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Scope = (int)GitChangeOperationScope.ExplicitPaths, Paths = ["README.md"] })),
        new("stage everything", "StageGitChanges", Expected.Failure, s => For(s, new StageGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Scope = (int)GitChangeOperationScope.Repository })),
        new("unstage a file", "UnstageGitChanges", Expected.Failure, s => For(s, new UnstageGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Scope = (int)GitChangeOperationScope.ExplicitPaths, Paths = ["README.md"] })),
        new("unstage everything", "UnstageGitChanges", Expected.Failure, s => For(s, new UnstageGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Scope = (int)GitChangeOperationScope.Repository })),
        new("discard a file", "DiscardGitChanges", Expected.Failure, s => For(s, new DiscardGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Scope = (int)GitChangeOperationScope.ExplicitPaths, Paths = ["README.md"] })),
        new("discard everything", "DiscardGitChanges", Expected.Failure, s => For(s, new DiscardGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Scope = (int)GitChangeOperationScope.Repository })),
        new("commit staged", "CommitGitChanges", Expected.Failure, s => For(s, new CommitGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, CommitMessage = "from the inner folder" })),
        new("commit all", "CommitGitChanges", Expected.Failure, s => For(s, new CommitGitChangesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, CommitMessage = "from the inner folder", StageAllFirst = true })),
        new("stage and commit", "StageAndCommit", Expected.Failure, s => For(s, new StageAndCommitRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, CommitMessage = "from the inner folder", PathsToStage = ["README.md"] })),
        new("read the changes", "GetGitChangeStatus", Expected.Failure, s => For(s, new GetGitChangeStatusRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, RepositoryId = 5, IncludeLineStats = true })),
        new("read a diff", "GetGitFileDiff", Expected.Failure, s => For(s, new GetGitFileDiffRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Path = "README.md" })),
        new("prepare a personal file", "PrepareLocalSettingsFile", Expected.Failure, s => For(s, new PrepareLocalSettingsFileRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, FilePath = "personal.json", AddExclude = true })),

        // Branches and commits
        new("check out a branch", "CheckoutBranch", Expected.Failure, s => For(s, new CheckoutBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, BranchName = OuterSecondBranch })),
        new("check out a remote branch", "CheckoutBranch", Expected.Failure, s => For(s, new CheckoutBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, BranchName = "origin/" + OuterRemoteBranch })),
        new("check out a tag", "CheckoutTag", Expected.Failure, s => For(s, new CheckoutTagRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, TagName = OuterTag })),
        new("create a branch", "CreateBranch", Expected.Failure, s => For(s, new CreateBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, NewBranchName = "brand-new", BaseBranchName = "main", RepositoryId = 5, WorkspaceId = 1 })),
        new("delete a branch by force", "DeleteBranch", Expected.Failure, s => For(s, new DeleteBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, BranchName = OuterSecondBranch, Force = true })),
        new("delete a remote branch", "DeleteBranch", Expected.Failure, s => For(s, new DeleteBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, BranchName = OuterRemoteBranch, IsRemote = true })),
        new("push", "PushRepository", Expected.Failure, s => For(s, new PushRepositoryRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, RepositoryId = 5 })),
        new("reset to the remote", "UndoPush", Expected.Failure, s => For(s, new UndoPushRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, RepositoryId = 5 })),
        new("set the upstream", "SetUpstreamBranch", Expected.Failure, s => For(s, new SetUpstreamBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, BranchName = OuterSecondBranch, RepositoryId = 5 })),
        // It does nothing here, but it answers success: it takes a branch it cannot read for one that is not there.
        new("publish a branch name", "PublishBranchName", Expected.NothingOfTheOuterRepository, s => For(s, new PublishBranchNameRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, RepositoryId = 5, BranchName = "main", ExpectedSha = s.OuterMain, Publish = true })),
        new("find the base of a Feature", "ResolveFeatureBase", Expected.Failure, s => For(s, new ResolveFeatureBaseRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, RepositoryId = 5, CandidateParentBranch = "main", FeatureBranch = "brand-new", PublishParentBranch = true })),
        new("return to the default branch", "ReturnToDefaultBranch", Expected.Failure, s => For(s, new ReturnToDefaultBranchRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, CurrentBranchName = OuterBranch, ForceDeleteLocalBranch = true, DeleteRemoteBranch = true })),
        new("update from the default branch", "UpdateBranchFromDefault", Expected.Failure, s => For(s, new UpdateBranchFromDefaultRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, CurrentBranchName = OuterBranch, DefaultBranchName = "main" })),

        // Sync
        new("sync", "SyncRepository", Expected.Failure, s => For(s, new SyncRepositoryRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, RepositoryId = 5, CloneUrl = Path.Combine(s.Root, "nested-remote.git") })),
        new("sync commits", "CommitSyncRepository", Expected.Failure, s => For(s, new CommitSyncRepositoryRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, RepositoryId = 5 })),
        new("fetch", "FetchCommits", Expected.Failure, s => For(s, new FetchCommitsRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, WorkspaceId = 1, RepositoryId = 5 })),
        new("refresh branches", "RefreshBranches", Expected.Failure, s => For(s, new RefreshBranchesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, RepositoryId = 5 })),
        new("remove the sync hooks", "DetachRepositories", Expected.NothingOfTheOuterRepository, s => For(s, new DetachRepositoriesRequest { WorkspaceName = s.WorkspaceName, WorkspaceId = 1, Repositories = [new() { RepositoryId = 5, RepositoryName = s.RepositoryName }] })),

        // Reads
        new("list branches", "GetBranches", Expected.NothingOfTheOuterRepository, s => For(s, new GetBranchesRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, RepositoryId = 5 })),
        new("count commits", "GetCommitCounts", Expected.NothingOfTheOuterRepository, s => For(s, new GetCommitCountsRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName })),
        new("read head commits", "GetHeadCommits", Expected.NothingOfTheOuterRepository, s => For(s, new GetHeadCommitsRequest { WorkspaceName = s.WorkspaceName, RepositoryNames = [s.RepositoryName], CollisionBranchName = OuterSecondBranch })),
        new("read the version", "GetRepositoryVersion", Expected.NothingOfTheOuterRepository, s => For(s, new GetRepositoryVersionRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName })),
        new("refresh the version", "RefreshRepositoryVersion", Expected.NothingOfTheOuterRepository, s => For(s, new RefreshRepositoryVersionRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, RepositoryId = 5 })),
        new("version at the default tip", "GetGitVersionAtDefaultTip", Expected.Failure, s => For(s, new GetGitVersionAtDefaultTipRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Branch = "main" })),
        new("version at the branch point", "GetGitVersionAtBranchPoint", Expected.Failure, s => For(s, new GetGitVersionAtBranchPointRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, ParentBranch = "main", CommitSha = s.OuterMain })),
        new("collect commit evidence", "CollectGitEvidence", Expected.NothingOfTheOuterRepository, s => For(s, new CollectGitEvidenceRequest { WorkspaceName = s.WorkspaceName, Kind = GitEvidenceKind.Commit, CommitMode = GitCommitEvidenceMode.All, Repositories = [new() { RepositoryId = 5, RepositoryName = s.RepositoryName }] })),
        new("collect pull request evidence", "CollectGitEvidence", Expected.NothingOfTheOuterRepository, s => For(s, new CollectGitEvidenceRequest { WorkspaceName = s.WorkspaceName, Kind = GitEvidenceKind.PullRequest, Repositories = [new() { RepositoryId = 5, RepositoryName = s.RepositoryName, HeadBranch = OuterBranch, BaseBranch = "main" }] })),

        // History; the commits are ones the repository above has, so only the boundary keeps them out of the answer
        new("read the history", "GetGitBranchHistory", Expected.NothingOfTheOuterRepository, s => For(s, new GetGitBranchHistoryRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Range = new() })),
        new("compare two commits", "CompareGitRevisions", Expected.Failure, s => For(s, new CompareGitRevisionsRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, FromSha = s.OuterMain, ToSha = s.OuterHead })),
        new("read a diff of a commit", "GetGitRevisionFileDiff", Expected.Failure, s => For(s, new GetGitRevisionFileDiffRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, FromSha = s.OuterMain, ToSha = s.OuterHead, Path = "work.txt" })),
        new("list the files of a commit", "GetGitRevisionTree", Expected.Failure, s => For(s, new GetGitRevisionTreeRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Sha = s.OuterHead })),
        new("read a file of a commit", "GetGitRevisionFile", Expected.Failure, s => For(s, new GetGitRevisionFileRequest { WorkspaceName = s.WorkspaceName, RepositoryName = s.RepositoryName, Sha = s.OuterHead, Path = "work.txt" })),

        // Worktrees; the inner folder is the main repository of the Feature
        new("list worktrees", "ListGitWorktrees", Expected.Failure, s => new ListGitWorktreesRequest { MainRepositoryPath = s.Nested }),
        new("create a worktree", "CreateGitWorktree", Expected.Failure, s => new CreateGitWorktreeRequest { MainRepositoryPath = s.Nested, WorktreePath = Path.Combine(s.Root, "feature", "nested"), BranchName = "brand-new", BaseCommitSha = s.OuterMain, WorkspaceId = 1, RepositoryId = 5, DivergenceBaseBranch = "main" }),
        new("remove a worktree", "RemoveGitWorktree", Expected.Failure, s => new RemoveGitWorktreeRequest { MainRepositoryPath = s.Nested, WorktreePath = Path.Combine(s.Root, "feature", "nested"), Force = true }),
        new("inspect a worktree", "InspectWorktree", Expected.NothingOfTheOuterRepository, s => new InspectWorktreeRequest { MainRepositoryPath = s.Nested, WorktreePath = s.Nested, DefaultBranch = "main", ExpectedBranch = OuterBranch, FeatureBranch = OuterBranch }),
    ];
}
