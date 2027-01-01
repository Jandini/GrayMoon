using System.Diagnostics;
using System.Text.Json;
using GrayMoon.Common;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>
/// A Worker that was itself started with git variables set, for example from a git hook or a prepared terminal. They would
/// send every repository to one place, past any ceiling and also when the repository is healthy. The Worker is a child
/// process here, because the variables of this process must not change.
/// </summary>
[Trait("Category", "Slow")]
public sealed class InheritedGitEnvironmentTests
{
    private static readonly string[] Variables =
        ["GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES"];

    public static TheoryData<string, bool> Commands()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in new[]
        {
            "stage everything", "unstage everything", "discard everything", "commit all", "read the changes", "check out a branch", "create a branch",
            "delete a branch by force", "reset to the remote", "push", "read head commits",
        })
        {
            data.Add(name, true);
            data.Add(name, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public void A_command_uses_its_own_repository_or_fails(string name, bool healthy)
    {
        var command = NestedCommandCase.All.Single(c => c.Name == name);
        using var scenario = Create();
        if (!healthy)
            scenario.Break(BrokenGit.Removed);
        var before = scenario.Snapshot();

        var output = ChildWorker.Run(
            new Dictionary<string, string> { ["GIT_DIR"] = Path.Combine(scenario.Outer, ".git"), ["GIT_WORK_TREE"] = scenario.Outer },
            TestProcessEntryPoint.WorkerCommandArgument, name, scenario.Root);

        var outcome = JsonSerializer.Deserialize<NestedCommandOutcome>(output)!;
        if (healthy)
            outcome.AssertOuterUntouched(command, scenario, before);
        else
            outcome.AssertHeld(command, scenario, before);
    }

    [Theory]
    [InlineData(ChildWorker.CommandLine, true)]
    [InlineData(ChildWorker.CommandLine, false)]
    [InlineData(ChildWorker.Bounded, true)]
    [InlineData(ChildWorker.Bounded, false)]
    public void A_program_inherits_none_of_them(string runner, bool withFolder)
    {
        using var scenario = Create();
        var inherited = Variables.ToDictionary(name => name, _ => Path.Combine(scenario.Outer, ".git"));
        // Git takes the entries after an empty one literally; the entry of the Worker has to stand before it.
        var other = Path.PathSeparator + scenario.Root;
        inherited["GIT_CEILING_DIRECTORIES"] = other;

        var environment = Parse(ChildWorker.Run(
            inherited, withFolder ? [TestProcessEntryPoint.ThroughRunnerArgument, runner, scenario.Nested] : [TestProcessEntryPoint.ThroughRunnerArgument, runner]));

        Assert.Empty(environment.Keys.Intersect(Variables));
        if (withFolder)
        {
            var ceiling = environment["GIT_CEILING_DIRECTORIES"];
            Assert.StartsWith(scenario.Outer + Path.PathSeparator, ceiling);
            Assert.Contains(other, ceiling);
        }
    }

    private static Dictionary<string, string> Parse(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0])
            .ToDictionary(group => group.Key, group => group.First()[1]);
}

/// <summary>The part of <see cref="InheritedGitEnvironmentTests"/> that runs in the child process, and the start of it.</summary>
internal static class ChildWorker
{
    public const string CommandLine = "command line";
    public const string Bounded = "bounded";

    /// <summary>The program that starts this assembly, and its first argument.</summary>
    public static (string Host, string Assembly) Program =>
        (Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? path : "dotnet",
            Path.Combine(AppContext.BaseDirectory, "GrayMoon.Worker.Tests.dll"));

    public static string Run(IReadOnlyDictionary<string, string> environment, params string[] arguments)
    {
        var (host, assembly) = Program;
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(assembly);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment)
            start.Environment[name] = value;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The child process could not be started.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0
            ? output
            : throw new InvalidOperationException($"The child process failed (exit {process.ExitCode}). Output: {output} Error: {error.Result}");
    }

    public static int RunCommand(string name, string root)
    {
        using var host = new WorkerCommandHost();
        var command = NestedCommandCase.All.Single(c => c.Name == name);
        var outcome = NestedCommandOutcome.RunAsync(host, command, Open(root)).GetAwaiter().GetResult();
        Console.WriteLine(JsonSerializer.Serialize(outcome));
        return 0;
    }

    public static int PrintEnvironmentOfAChild(string runner, string? folder)
    {
        using var processes = new WorkerProcesses();
        Console.WriteLine(PrintEnvironmentAsync(processes, runner, folder).GetAwaiter().GetResult());
        return 0;
    }

    /// <summary>What the environment printer prints when <paramref name="runner"/> starts it in <paramref name="folder"/>.</summary>
    public static async Task<string> PrintEnvironmentAsync(
        WorkerProcesses processes, string runner, string? folder, IReadOnlyDictionary<string, string?>? environment = null, params string[] arguments)
    {
        var (host, assembly) = Program;
        IReadOnlyList<string> all = [assembly, TestProcessEntryPoint.PrintEnvironmentArgument, .. arguments];
        if (runner == CommandLine)
        {
            var result = await processes.CommandLine.RunAsync(host, all, folder, (byte[]?)null);
            return result.ExitCode == 0 ? result.Stdout ?? "" : throw new InvalidOperationException(result.Stderr);
        }

        var bounded = await processes.Bounded.RunAsync(
            new BoundedProcessRequest(host, all) { WorkingDirectory = folder, Environment = environment }, CancellationToken.None);
        return bounded.ExitCode == 0 ? bounded.StdoutText : throw new InvalidOperationException(bounded.StartFailure ?? bounded.Stderr);
    }
}
