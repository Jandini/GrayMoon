using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Infra;

public sealed class WorkerRepositoryPathsTests
{
    private const string WorkspacePath = @"C:\workspaces\ws";

    [Fact]
    public void Resolve_returns_subfolder_when_no_workspace_repository()
    {
        Assert.Equal(Path.Combine(WorkspacePath, "Api"), WorkerRepositoryPaths.Resolve(WorkspacePath, "Api", null));
        Assert.Equal(Path.Combine(WorkspacePath, "Api"), WorkerRepositoryPaths.Resolve(WorkspacePath, "Api", "  "));
    }

    [Fact]
    public void Resolve_returns_workspace_path_for_workspace_repository_case_insensitive()
    {
        Assert.Equal(WorkspacePath, WorkerRepositoryPaths.Resolve(WorkspacePath, "Workspace-Repo", "workspace-repo"));
        Assert.True(WorkerRepositoryPaths.IsWorkspaceRepository("WORKSPACE-REPO", "workspace-repo"));
    }

    [Fact]
    public void Resolve_returns_subfolder_for_other_repository_when_workspace_repository_set()
    {
        Assert.Equal(Path.Combine(WorkspacePath, "Api"), WorkerRepositoryPaths.Resolve(WorkspacePath, "Api", "Workspace-Repo"));
        Assert.False(WorkerRepositoryPaths.IsWorkspaceRepository("Api", "Workspace-Repo"));
    }

    /// <summary>A root that is a whole drive keeps its separator: "C:ws" is relative to the current folder of the process.</summary>
    [Fact]
    public void A_workspace_right_below_the_root_of_a_drive_has_a_full_path()
    {
        var drive = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;

        Assert.Equal(drive + "ws", WorkerRepositoryPaths.GetWorkspacePath(drive, "ws"));
        Assert.True(Path.IsPathFullyQualified(WorkerRepositoryPaths.GetWorkspacePath(drive, "ws")));
        var folder = Path.Combine(drive, "roots");
        Assert.Equal(Path.Combine(folder, "ws"), WorkerRepositoryPaths.GetWorkspacePath(folder + Path.DirectorySeparatorChar, "ws"));
    }

    [Fact]
    public void HasGitMetadata_true_for_dir_and_file()
    {
        var root = Directory.CreateTempSubdirectory("graymoon-paths-").FullName;
        try
        {
            var withDir = Path.Combine(root, "dir");
            Directory.CreateDirectory(Path.Combine(withDir, ".git"));
            var withFile = Path.Combine(root, "file");
            Directory.CreateDirectory(withFile);
            File.WriteAllText(Path.Combine(withFile, ".git"), "gitdir: ../elsewhere");
            var none = Path.Combine(root, "none");
            Directory.CreateDirectory(none);

            Assert.True(WorkerRepositoryPaths.HasGitMetadata(withDir));
            Assert.True(WorkerRepositoryPaths.HasGitMetadata(withFile));
            Assert.False(WorkerRepositoryPaths.HasGitMetadata(none));
        }
        finally
        {
            TestDirectory.Delete(root);
        }
    }
}
