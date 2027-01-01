using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Repos;

/// <summary>
/// The commands for the root of a Workspace, on a folder whose <c>.git</c> is there but empty, inside another repository
/// with the clone URL of the request. The repository above fits the request, but it must never pass for the folder's own.
/// </summary>
public sealed class WorkspaceRootWithoutItsOwnGitTests
{
    [Fact]
    public async Task Discarding_the_folder_keeps_it()
    {
        // The repository above has nothing uncommitted, which is what the command asks before it deletes.
        using var scenario = Create(BrokenGit.EmptyFolder);
        NestedRepositoryScenario.Git(scenario.Outer, "reset -q --hard");
        File.Delete(Path.Combine(scenario.Outer, "untracked.txt"));
        var before = scenario.Snapshot();
        using var host = new WorkerCommandHost();

        var response = Assert.IsType<DiscardWorkspaceRootResponse>(await host.RunAsync("DiscardWorkspaceRoot", new DiscardWorkspaceRootRequest
        {
            WorkspaceRoot = scenario.Outer,
            WorkspaceName = scenario.RepositoryName,
            CloneUrl = scenario.OuterRemote,
        }));

        Assert.Equal("", Differences(before, scenario.Snapshot()));
        Assert.False(response.Removed);
    }

    [Fact]
    public async Task Attaching_the_folder_does_not_adopt_the_repository_above_or_write_hooks_into_it()
    {
        using var scenario = Create(BrokenGit.EmptyFolder);
        var before = scenario.Snapshot();
        using var host = new WorkerCommandHost();

        var response = Assert.IsType<AttachWorkspaceRepositoryResponse>(await host.RunAsync("AttachWorkspaceRepository", new AttachWorkspaceRepositoryRequest
        {
            WorkspaceRoot = scenario.Outer,
            WorkspaceName = scenario.RepositoryName,
            CloneUrl = scenario.OuterRemote,
            WorkspaceId = 1,
            RepositoryId = 5,
        }));

        Assert.Equal("", Differences(before, scenario.Snapshot()));
        Assert.False(response.Success);
        Assert.False(response.AdoptedExisting);
    }

    [Fact]
    public async Task Attaching_a_folder_without_git_creates_a_repository_of_its_own()
    {
        using var scenario = Create(BrokenGit.Removed);
        var outerGit = Path.Combine(scenario.Outer, ".git");
        var before = Snapshot(outerGit);
        using var host = new WorkerCommandHost();

        var response = Assert.IsType<AttachWorkspaceRepositoryResponse>(await host.RunAsync("AttachWorkspaceRepository", new AttachWorkspaceRepositoryRequest
        {
            WorkspaceRoot = scenario.Outer,
            WorkspaceName = scenario.RepositoryName,
            CloneUrl = Path.Combine(scenario.Root, "nested-remote.git"),
            WorkspaceId = 1,
            RepositoryId = 5,
        }));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("", Differences(before, Snapshot(outerGit)));
        Assert.Empty(host.Processes.Opened(scenario.Outer));
        Assert.Equal("main", NestedRepositoryScenario.Git(scenario.Nested, "branch --show-current"));
    }
}
