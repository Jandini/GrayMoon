using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Activity.Rig;

namespace GrayMoon.App.Tests.Activity;

/// <summary>A repository that is there and that Git cannot open: its history and its status scan fail for the same reason.</summary>
public sealed class BranchHistoryDamagedRepositoryTests
{
    private const string CannotOpen = "Git cannot open this repository.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_damaged_repository_keeps_its_history_and_is_read_once_more_when_a_scan_works_again(bool scanFailsFirst)
    {
        await using var rig = await CreateAsync();
        var checkout = rig.WorkspaceCheckout;
        checkout.Commits = [Commit("b", "a"), Commit("a")];
        await rig.OpenAsync(rig.Workspace);
        await rig.StoreAsync(rig.Workspace, 1, checkout.HeadSha);
        await rig.SettleAsync();

        checkout.Override = (_, _) => Task.FromResult<object>(new { success = false, errorMessage = CannotOpen });
        if (scanFailsFirst)
            await rig.FailAsync(rig.Workspace, 2, "GitError", "not a git repository");
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        if (!scanFailsFirst)
            await rig.FailAsync(rig.Workspace, 2, "GitError", "not a git repository");
        await rig.SettleAsync();

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Failed, CannotOpen, GitHistoryCoverage.Complete), (row.State, row.LastError, row.Coverage));
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));

        // Nothing new: the scans go on failing, and the other repositories of the context are edited.
        checkout.Requests.Clear();
        for (var version = 3; version < 8; version++)
        {
            await rig.FailAsync(rig.Workspace, version, "GitError", "not a git repository");
            rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(rig.Ctx.WorkspaceId, rig.Workspace.Value);
            await rig.SettleAsync();
        }

        Assert.Empty(checkout.Requests);

        // Repaired, with the same commit checked out.
        checkout.Override = null;
        await rig.StoreAsync(rig.Workspace, 8, checkout.HeadSha);
        await rig.SettleAsync();

        row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Ready, null), (row.State, row.LastError));
        Assert.Single(checkout.Requests);
    }
}
