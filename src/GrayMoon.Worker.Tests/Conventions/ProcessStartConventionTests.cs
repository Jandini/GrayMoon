using System.Text.RegularExpressions;

namespace GrayMoon.Worker.Tests.Conventions;

/// <summary>
/// The Worker starts its processes through two runners, each behind the decorator that holds the repository boundary. This
/// is what makes "no caller can leave it out" true, so the registration and the ways around it are checked in the source.
/// </summary>
public sealed partial class ProcessStartConventionTests
{
    /// <summary>Files that start a process themselves, with the reason.</summary>
    private static readonly Dictionary<string, string> OwnStarts = new(StringComparer.Ordinal)
    {
        ["SelfUpdateCommand.cs"] = "Starts the installer detached, without a folder of a repository.",
    };

    [Fact]
    public void Both_runners_are_registered_behind_their_decorator_and_nowhere_else()
    {
        // WorkerCli.cs has the services of the install and uninstall commands. They start the service manager of the
        // system, never a program in a repository.
        var registrations = Sources()
            .Where(file => file.Name != "WorkerCli.cs")
            .SelectMany(file => RunnerRegistration().Matches(file.Text).Select(match => $"{file.Name}: {Whitespace().Replace(match.Value, "")}"))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
        [
            "RunCommandHandler.cs: AddSingleton<IBoundedProcessRunner>(sp=>newRepositoryAccessBoundedProcessRunner(sp.GetRequiredService<BoundedProcessRunner>(),",
            "RunCommandHandler.cs: AddSingleton<ICommandLineService>(sp=>newRepositoryAccessCommandLineService(sp.GetRequiredService<CommandLineService>(),",
        ], registrations);
    }

    [Fact]
    public void Nothing_takes_a_runner_without_its_decorator()
    {
        var found = Sources()
            .Where(file => file.Name != "RunCommandHandler.cs")
            .SelectMany(file => PlainRunner().Matches(file.Text).Select(match => $"{file.Name}: {match.Value}"))
            .ToList();
        Assert.Empty(found);
        // The form without the boundary: the decorator alone uses it.
        Assert.Equal(["RepositoryAccessCommandLineService.cs"], Sources().Where(file => file.Text.Contains("ICommandLineLauncher", StringComparison.Ordinal)).Select(file => file.Name));
    }

    [Fact]
    public void Nothing_starts_a_process_past_the_runners()
    {
        var files = Sources().Where(file => OwnStart().IsMatch(file.Text)).Select(file => file.Name).ToHashSet();
        Assert.Equal(OwnStarts.Keys.Order(StringComparer.Ordinal), files.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("_ = Process.Start(psi);", true)]
    [InlineData("new Process { StartInfo = info }.Start();", true)]
    [InlineData("using var process = new System.Diagnostics.Process();", true)]
    [InlineData("Process process = new() { StartInfo = info };", true)]
    [InlineData("var info = new ProcessStartInfo(\"git\");", true)]
    [InlineData("ProcessStartInfo info = new(\"git\");", true)]
    [InlineData("using var current = Process.GetCurrentProcess();", false)]
    [InlineData("new ProcessExecutionOptions();", false)]
    [InlineData("new BoundedProcessRequest(\"git\", arguments);", false)]
    public void Every_way_to_start_a_process_is_seen(string code, bool seen) => Assert.Equal(seen, OwnStart().IsMatch(code));

    [Fact]
    public void No_git_command_in_the_string_form_carries_a_folder()
    {
        var found = Sources()
            .SelectMany(file => file.Text.Split('\n').Select((line, index) => (file.Name, Line: line.Trim(), Number: index + 1)))
            .Where(line => !line.Line.StartsWith("//", StringComparison.Ordinal) && FolderInString().IsMatch(line.Line))
            .Select(line => $"{line.Name}:{line.Number}: {line.Line}")
            .ToList();
        Assert.Empty(found);
    }

    private static IEnumerable<(string Name, string Text)> Sources()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "GrayMoon.slnx")))
            folder = folder.Parent;
        Assert.NotNull(folder);
        var root = Path.Combine(folder.FullName, "src", "GrayMoon.Worker");
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar)[0].Equals("obj", StringComparison.OrdinalIgnoreCase)
                && !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar)[0].Equals("bin", StringComparison.OrdinalIgnoreCase))
            .Select(file => (Path.GetFileName(file), File.ReadAllText(file)));
    }

    [GeneratedRegex(@"Add(Singleton|Scoped|Transient)<(ICommandLineService|IBoundedProcessRunner)\b[^>]*>\([^;]*?(,|;)", RegexOptions.Singleline)]
    private static partial Regex RunnerRegistration();

    [GeneratedRegex(@"\b(new )?(?<!I)(?<!RepositoryAccess)(CommandLineService|BoundedProcessRunner)( \w+[,)]|\()")]
    private static partial Regex PlainRunner();

    [GeneratedRegex(@"\bProcess\s*\.\s*Start\s*\(|\bProcessStartInfo\b|\bnew\s+(System\.Diagnostics\.)?Process\b|\bProcess\s+\w+\s*=\s*new\b")]
    private static partial Regex OwnStart();

    [GeneratedRegex(@"\$?""([^""]* )?-C [^""]*""")]
    private static partial Regex FolderInString();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
