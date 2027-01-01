using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Entry point of the test assembly. The test runner starts it, and the runner of xUnit then runs the tests. A test also
/// starts it as a child process (<c>dotnet GrayMoon.Worker.Tests.dll &lt;argument&gt;</c>), for checks that need a process of
/// their own, such as loading a native library that this process has already loaded.
/// </summary>
internal static class TestProcessEntryPoint
{
    public const string InstallProbeArgument = "--install-probe";
    public const string ProbeResultPrefix = "PROBE:";
    public const string Intact = "intact";

    /// <summary>Prints the environment the process was started with, one variable per line.</summary>
    public const string PrintEnvironmentArgument = "--print-environment";

    /// <summary>Runs one <see cref="NestedCommandCase"/> on an existing scenario, as a Worker with this environment.</summary>
    public const string WorkerCommandArgument = "--worker-command";

    /// <summary>Starts <see cref="PrintEnvironmentArgument"/> through one of the two process runners of the Worker.</summary>
    public const string ThroughRunnerArgument = "--through-runner";

    private static int Main(string[] args)
    {
        if (args is [InstallProbeArgument])
        {
            Console.WriteLine(ProbeResultPrefix + (new WorkerInstallProbe().Check() ?? Intact));
            return 0;
        }

        if (args is [PrintEnvironmentArgument, ..])
        {
            foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
                Console.WriteLine($"{variable.Key}={variable.Value}");
            return 0;
        }

        if (args is [WorkerCommandArgument, var name, var root])
            return ChildWorker.RunCommand(name, root);

        if (args is [ThroughRunnerArgument, var runner, ..])
            return ChildWorker.PrintEnvironmentOfAChild(runner, args.Length > 2 ? args[2] : null);

        // A wrong call by a test must not start all tests in the child.
        if (args is [InstallProbeArgument or WorkerCommandArgument or ThroughRunnerArgument, ..])
        {
            Console.Error.WriteLine($"Wrong arguments for {args[0]}.");
            return 1;
        }

        return Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args).GetAwaiter().GetResult();
    }
}
