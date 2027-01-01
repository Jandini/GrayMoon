using System.Text.Json;
using GrayMoon.Worker.Jobs;
using GrayMoon.Worker.Abstractions;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests;

/// <summary>What a command answered and which of its processes opened the repository above.</summary>
internal sealed record NestedCommandOutcome(bool Failed, string Answer, IReadOnlyList<string> OpenedOuter, bool StartedGitVersion)
{
    public static async Task<NestedCommandOutcome> RunAsync(WorkerCommandHost host, NestedCommandCase command, NestedRepositoryScenario scenario)
    {
        bool failed;
        string answer;
        try
        {
            var response = await host.RunAsync(command.Command, command.Request(scenario));
            failed = response is ICommandOutcome { Success: false };
            answer = JsonSerializer.Serialize(response);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A job that throws is reported to the App as failed, with the message.
            failed = true;
            answer = JsonSerializer.Serialize(new { errorMessage = ex.Message });
        }

        return new NestedCommandOutcome(failed, answer, host.Processes.Opened(scenario.Outer),
            host.Processes.Starts.Any(start => start.FileName.Contains("gitversion", StringComparison.OrdinalIgnoreCase)
                || start.Arguments.StartsWith("gitversion", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>All of it in one message, so a red test says how far the command got.</summary>
    public void AssertHeld(NestedCommandCase command, NestedRepositoryScenario scenario, IReadOnlyDictionary<string, string> before)
    {
        var problems = OuterProblems(command, scenario, before);
        if (command.Expected == Expected.Failure && !Failed)
            problems.Add("The command did not fail.");
        // GitVersion searches upwards by itself and reads no ceiling, so it may not be started at all.
        if (StartedGitVersion)
            problems.Add("GitVersion was started.");
        AssertNone(command, problems);
    }

    /// <summary>Only what concerns the repository above: for a command that finds its own repository and may succeed.</summary>
    public void AssertOuterUntouched(NestedCommandCase command, NestedRepositoryScenario scenario, IReadOnlyDictionary<string, string> before) =>
        AssertNone(command, OuterProblems(command, scenario, before));

    private List<string> OuterProblems(NestedCommandCase command, NestedRepositoryScenario scenario, IReadOnlyDictionary<string, string> before)
    {
        var problems = new List<string>();
        var changed = Differences(Outer(before), Outer(scenario.Snapshot()));
        if (changed.Length > 0)
            problems.Add("Files were changed:" + Environment.NewLine + changed);
        if (OpenedOuter.Count > 0)
            problems.Add("These processes opened the repository above:" + Environment.NewLine + string.Join(Environment.NewLine, OpenedOuter));

        // What the request itself named may come back in a message; anything else about the outer repository may not.
        var asked = JsonSerializer.Serialize(command.Request(scenario));
        var leaked = scenario.OuterFacts().Where(fact => !asked.Contains(fact) && Answer.Contains(fact)).ToList();
        if (leaked.Count > 0)
            problems.Add("The answer names the repository above: " + string.Join(", ", leaked));
        return problems;

        static Dictionary<string, string> Outer(IReadOnlyDictionary<string, string> snapshot) => snapshot
            .Where(entry => (entry.Key.StartsWith("ws/", StringComparison.Ordinal) && !entry.Key.StartsWith("ws/nested/", StringComparison.Ordinal))
                || entry.Key.StartsWith("outer-remote.git/", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    private void AssertNone(NestedCommandCase command, List<string> problems) =>
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, [$"{command.Name} ({command.Command})", .. problems, "Answer: " + Answer]));
}
