using GrayMoon.Common;
using GrayMoon.Worker.Jobs.Requests;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Programs other than git that run in the folder of a repository and start git themselves: dotnet through a target of a
/// project, CodeGraph through its own calls. The git they start is held by the same boundary. No AI program is involved.
/// </summary>
public sealed class GitBoundaryForOtherProgramsTests
{
    [Theory]
    [InlineData(ChildWorker.CommandLine)]
    [InlineData(ChildWorker.Bounded)]
    public async Task A_program_gets_the_boundary(string runner)
    {
        using var scenario = Create();
        using var processes = new WorkerProcesses();

        var environment = await ChildWorker.PrintEnvironmentAsync(processes, runner, scenario.Nested);

        var ceiling = Assert.Single(environment.Split('\n', StringSplitOptions.TrimEntries), line => line.StartsWith("GIT_CEILING_DIRECTORIES=", StringComparison.Ordinal));
        Assert.StartsWith("GIT_CEILING_DIRECTORIES=" + scenario.Outer, ceiling);
    }

    [Theory]
    [InlineData(ChildWorker.CommandLine)]
    [InlineData(ChildWorker.Bounded)]
    public async Task A_folder_option_of_another_program_is_its_own(string runner)
    {
        // Codex takes its folder with -C too. It arrives as it is and does not move the boundary.
        using var scenario = Create();
        using var processes = new WorkerProcesses();

        var environment = await ChildWorker.PrintEnvironmentAsync(processes, runner, scenario.Nested, arguments: ["-C", scenario.Root]);

        Assert.Contains($"-C {scenario.Root}", Assert.Single(processes.Starts).Arguments);
        var ceiling = Assert.Single(environment.Split('\n', StringSplitOptions.TrimEntries), line => line.StartsWith("GIT_CEILING_DIRECTORIES=", StringComparison.Ordinal));
        Assert.StartsWith("GIT_CEILING_DIRECTORIES=" + scenario.Outer, ceiling);
    }

    [Theory]
    [InlineData(ChildWorker.CommandLine)]
    [InlineData(ChildWorker.Bounded)]
    public async Task A_program_does_not_get_the_token_of_a_remote_call(string runner)
    {
        using var scenario = Create();
        using var processes = new WorkerProcesses();
        using var token = new GitProcessEnvironmentScope(new Dictionary<string, string>
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "http.extraheader",
            ["GIT_CONFIG_VALUE_0"] = "not-a-real-token",
        });

        var environment = await ChildWorker.PrintEnvironmentAsync(processes, runner, scenario.Nested);

        Assert.DoesNotContain("not-a-real-token", environment);
        Assert.DoesNotContain("GIT_CONFIG_", environment);
    }

    [Fact]
    public async Task A_variable_that_is_set_on_purpose_arrives()
    {
        using var scenario = Create();
        using var processes = new WorkerProcesses();
        var index = Path.Combine(scenario.Root, "another-index");
        var directory = Path.Combine(scenario.Nested, ".git");

        string? indexPath;
        using (new GitProcessEnvironmentScope(new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index }))
            indexPath = (await processes.CommandLine.RunAsync("git", "rev-parse --git-path index", scenario.Nested)).Stdout;
        var environment = await ChildWorker.PrintEnvironmentAsync(
            processes, ChildWorker.Bounded, scenario.Nested, new Dictionary<string, string?> { ["GIT_DIR"] = directory });

        Assert.Equal(index.Replace('\\', '/'), indexPath?.Trim().Replace('\\', '/'));
        Assert.Contains("GIT_DIR=" + directory, environment.Split('\n', StringSplitOptions.TrimEntries));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restore_whose_project_runs_git_does_not_reach_the_repository_above(bool healthy)
    {
        using var scenario = Create();
        if (!healthy)
            scenario.Break(BrokenGit.Removed);
        File.WriteAllText(Path.Combine(scenario.Nested, "Tool.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RunGit" BeforeTargets="Restore">
                <Exec Command="git update-ref refs/heads/from-restore HEAD" WorkingDirectory="$(MSBuildProjectDirectory)" />
              </Target>
            </Project>
            """);
        var before = Snapshot(Path.Combine(scenario.Outer, ".git"));
        using var host = new WorkerCommandHost();

        await host.RunAsync("DotnetRestore", new DotnetRestoreRequest
        {
            WorkspaceRoot = scenario.WorkspaceRoot,
            WorkspaceName = scenario.WorkspaceName,
            RepositoryName = scenario.RepositoryName,
            ProjectPaths = ["Tool.csproj"],
        });

        Assert.Equal("", Differences(before, Snapshot(Path.Combine(scenario.Outer, ".git"))));
        // Shows that the target ran at all.
        if (healthy)
            Assert.True(File.Exists(Path.Combine(scenario.Nested, ".git", "refs", "heads", "from-restore")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_index_build_that_runs_git_does_not_reach_the_repository_above(bool healthy)
    {
        using var scenario = Create();
        if (!healthy)
            scenario.Break(BrokenGit.Removed);
        var before = Snapshot(Path.Combine(scenario.Outer, ".git"));
        var done = Path.Combine(scenario.Root, "codegraph-ran");
        using var host = new WorkerCommandHost(WriteCodeGraph(scenario.Root, done));

        await host.RunAsync("InitCodeGraph", new InitCodeGraphRequest { TargetRoot = scenario.Nested });
        for (var waited = 0; !File.Exists(done) && waited < 600; waited++)
            await Task.Delay(50);

        Assert.True(File.Exists(done), "The stand-in for codegraph did not run.");
        Assert.Equal("", Differences(before, Snapshot(Path.Combine(scenario.Outer, ".git"))));
        if (healthy)
            Assert.True(File.Exists(Path.Combine(scenario.Nested, ".git", "refs", "heads", "from-codegraph")));
    }

    /// <summary>A script in the place of codegraph that runs git in its folder, like the real program does.</summary>
    private static string WriteCodeGraph(string folder, string done)
    {
        if (OperatingSystem.IsWindows())
        {
            var file = Path.Combine(folder, "codegraph.cmd");
            File.WriteAllText(file, $"@echo off\r\ngit update-ref refs/heads/from-codegraph HEAD\r\necho done> \"{done}\"\r\nexit /b 0\r\n");
            return file;
        }

        var script = Path.Combine(folder, "codegraph");
        File.WriteAllText(script, $"#!/bin/sh\ngit update-ref refs/heads/from-codegraph HEAD\necho done > '{done}'\nexit 0\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }
}
