using System.Diagnostics;
using GrayMoon.Common;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Repos;

/// <summary>
/// graymoon.local.json is personal: before GrayMoon writes it, the Worker says whether Git tracks or ignores it and, when
/// asked, ignores it through the local exclude of the common Git folder. Nothing is ever staged, untracked or hidden.
/// </summary>
public sealed class PrepareLocalSettingsFileCommandTests : IDisposable
{
    private const string FileName = "graymoon.local.json";
    private const string WorkspaceName = "ws";
    private const string RepositoryName = "root";

    private readonly string _root = TestDirectory.Create("local-settings");
    private readonly PrepareLocalSettingsFileCommand _command = new(
        new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions())));

    public void Dispose() => TestDirectory.Delete(_root);

    private string RepoPath => Path.Combine(_root, WorkspaceName, RepositoryName);

    private PrepareLocalSettingsFileRequest Request(bool addExclude, string filePath = FileName) => new()
    {
        WorkspaceRoot = _root,
        WorkspaceName = WorkspaceName,
        RepositoryName = RepositoryName,
        FilePath = filePath,
        AddExclude = addExclude,
    };

    private string Exclude => Path.Combine(RepoPath, ".git", "info", "exclude");

    [Fact]
    public async Task A_file_Git_knows_nothing_about_is_neither_tracked_nor_ignored_and_a_check_changes_nothing()
    {
        GitScenarios.CommittedRepository(RepoPath);
        var before = File.Exists(Exclude) ? File.ReadAllText(Exclude) : null;

        var response = await _command.ExecuteAsync(Request(addExclude: false));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(response.Tracked);
        Assert.False(response.Ignored);
        Assert.False(response.ExcludeAdded);
        Assert.Equal(before, File.Exists(Exclude) ? File.ReadAllText(Exclude) : null);
    }

    [Fact]
    public async Task Adding_the_exclude_ignores_the_file_once_and_keeps_the_lines_already_there()
    {
        GitScenarios.CommittedRepository(RepoPath);
        Directory.CreateDirectory(Path.GetDirectoryName(Exclude)!);
        File.WriteAllText(Exclude, "# mine\n*.tmp");

        var first = await _command.ExecuteAsync(Request(addExclude: true));
        var second = await _command.ExecuteAsync(Request(addExclude: true));

        Assert.True(first.Success, first.ErrorMessage);
        Assert.True(first.Ignored);
        Assert.True(first.ExcludeAdded);
        Assert.True(second.Ignored);
        Assert.False(second.ExcludeAdded);
        var lines = File.ReadAllText(Exclude).Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.Equal(["# mine", "*.tmp", "# GrayMoon personal settings", "/" + FileName, ""], lines);
        // Ignored, so Git status never shows it and nothing is staged.
        Assert.Equal(string.Empty, RunGit(RepoPath, "status", "--porcelain").Stdout.Trim());
    }

    [Fact]
    public async Task A_file_the_gitignore_already_ignores_gets_no_exclude()
    {
        GitScenarios.CommittedRepository(RepoPath);
        File.WriteAllText(Path.Combine(RepoPath, ".gitignore"), "/" + FileName + "\n");

        var response = await _command.ExecuteAsync(Request(addExclude: true));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(response.Ignored);
        Assert.False(response.ExcludeAdded);
        Assert.False(File.Exists(Exclude) && File.ReadAllText(Exclude).Contains(FileName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_tracked_file_is_reported_and_left_tracked_with_no_exclude()
    {
        GitScenarios.CommittedRepository(RepoPath);
        File.WriteAllText(Path.Combine(RepoPath, FileName), "{ \"version\": 1 }\n");
        Assert.Equal(0, RunGit(RepoPath, "add", "--", FileName).ExitCode);

        var response = await _command.ExecuteAsync(Request(addExclude: true));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(response.Tracked);
        Assert.False(response.ExcludeAdded);
        Assert.Equal(FileName, RunGit(RepoPath, "ls-files", "--", FileName).Stdout.Trim());
        Assert.False(File.Exists(Exclude) && File.ReadAllText(Exclude).Contains(FileName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task In_a_linked_worktree_the_exclude_goes_to_the_common_Git_folder()
    {
        var main = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(main);
        Directory.CreateDirectory(Path.Combine(_root, WorkspaceName));
        Assert.Equal(0, RunGit(main, "worktree", "add", "-b", "feature", RepoPath).ExitCode);
        Assert.True(File.Exists(Path.Combine(RepoPath, ".git")));

        var response = await _command.ExecuteAsync(Request(addExclude: true));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(response.Ignored);
        Assert.True(response.ExcludeAdded);
        Assert.Contains("/" + FileName, File.ReadAllText(Path.Combine(main, ".git", "info", "exclude")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sub/graymoon.local.json")]
    [InlineData("../graymoon.local.json")]
    public async Task Only_a_file_in_the_repository_root_is_accepted(string filePath)
    {
        GitScenarios.CommittedRepository(RepoPath);

        var response = await _command.ExecuteAsync(Request(addExclude: true, filePath));

        Assert.False(response.Success);
        Assert.False(File.Exists(Exclude) && File.ReadAllText(Exclude).Contains("graymoon.local.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_that_is_not_a_repository_is_refused()
    {
        Directory.CreateDirectory(RepoPath);

        var response = await _command.ExecuteAsync(Request(addExclude: true));

        Assert.False(response.Success);
        Assert.Contains("not a Git repository", response.ErrorMessage, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Stdout) RunGit(string workingDirectory, params string[] args)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start git.");
        var stdout = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout);
    }
}
