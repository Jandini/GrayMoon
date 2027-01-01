using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Infra;

public sealed class WorkerCommandPoolRouterTests
{
    [Theory]
    [InlineData("CollectGitEvidence", WorkerCommandPool.Ai)]
    [InlineData("GenerateAiText", WorkerCommandPool.Ai)]
    [InlineData("GetAiProviders", WorkerCommandPool.Ai)]
    [InlineData("GetGitChangeStatus", WorkerCommandPool.Read)]
    [InlineData("EnsureGitChangesWatchers", WorkerCommandPool.Read)]
    [InlineData("ListGitWorktrees", WorkerCommandPool.Read)]
    [InlineData("InspectWorktree", WorkerCommandPool.Read)]
    [InlineData("CheckFileVersions", WorkerCommandPool.Diff)]
    [InlineData("HoldWorktreeHookSyncs", WorkerCommandPool.Diff)]
    [InlineData("ResolveGeneratedPackageReferences", WorkerCommandPool.Diff)]
    [InlineData("GetGitFileDiff", WorkerCommandPool.Diff)]
    [InlineData("GetGitBranchHistory", WorkerCommandPool.Read)]
    [InlineData("CompareGitRevisions", WorkerCommandPool.Diff)]
    [InlineData("GetGitRevisionFileDiff", WorkerCommandPool.Diff)]
    [InlineData("GetGitRevisionTree", WorkerCommandPool.Diff)]
    [InlineData("GetGitRevisionFile", WorkerCommandPool.Diff)]
    [InlineData("QueryCodeSymbols", WorkerCommandPool.CodeSymbol)]
    [InlineData("SyncRepository", WorkerCommandPool.Main)]
    [InlineData("StageGitChanges", WorkerCommandPool.Main)]
    [InlineData("CommitGitChanges", WorkerCommandPool.Main)]
    [InlineData("StageAndCommit", WorkerCommandPool.Main)]
    [InlineData("GetHostInfo", WorkerCommandPool.Main)]
    [InlineData("SelfUpdate", WorkerCommandPool.Main)]
    [InlineData("SomethingNew", WorkerCommandPool.Main)]
    public void Commands_are_routed_to_their_pool(string command, WorkerCommandPool expected) =>
        Assert.Equal(expected, WorkerCommandPoolRouter.Resolve(command));
}
