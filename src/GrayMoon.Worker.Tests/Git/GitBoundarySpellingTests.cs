using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>
/// The boundary holds in every way the folder of a repository can be written, and a healthy repository is found in all of
/// them. A mapped network drive is measured by <see cref="MappedDriveBoundaryTests"/>, only when somebody asks for it.
/// </summary>
[Trait("Category", "Slow")]
public sealed class GitBoundarySpellingTests
{
    private const string TopLevel = "rev-parse --show-toplevel";

    public static TheoryData<string, bool> Spellings()
    {
        string[] names = ["as written", "trailing separator", "parent is a link", "folder is a link", "relative"];
        if (OperatingSystem.IsWindows())
            names = [.. names, "other letter case", "forward slashes", "short name", "UNC", "subst drive", "below a drive root"];
        var data = new TheoryData<string, bool>();
        foreach (var name in names)
        {
            data.Add(name, true);
            data.Add(name, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public async Task The_boundary_holds_in_every_spelling(string spelling, bool healthy)
    {
        using var scenario = Create();
        if (!healthy)
            scenario.Break(BrokenGit.Removed);
        using var drive = spelling is "subst drive" ? new SubstDrive(scenario.Root)
            : spelling is "below a drive root" ? new SubstDrive(scenario.Outer) : null;
        var folder = Spell(scenario, spelling, drive);
        using var processes = new WorkerProcesses();

        // Git does not trust the owner of a folder on a server; that is not what is tested here.
        var trust = new Dictionary<string, string> { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "safe.directory", ["GIT_CONFIG_VALUE_0"] = "*" };
        using var scope = new GitProcessEnvironmentScope(trust);

        var line = await processes.CommandLine.RunAsync("git", TopLevel, folder);
        var bounded = await processes.Bounded.RunAsync(
            new BoundedProcessRequest("git", TopLevel.Split(' ')) { WorkingDirectory = folder, Environment = trust.ToDictionary(pair => pair.Key, string? (pair) => pair.Value) },
            CancellationToken.None);

        Assert.Empty(processes.Opened(scenario.Outer));
        Assert.Equal(healthy, line.ExitCode == 0);
        Assert.Equal(healthy, bounded.ExitCode == 0);
        if (healthy)
            Assert.Equal(2, processes.Opened(scenario.Nested).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_option_of_git_moves_the_boundary(bool healthy)
    {
        // Started in the outer folder on purpose, with git sent to the inner one.
        using var scenario = Create();
        if (!healthy)
            scenario.Break(BrokenGit.Removed);
        using var processes = new WorkerProcesses();
        string[] arguments = ["--no-optional-locks", "-c", "core.quotepath=false", "-C", scenario.RepositoryName, "rev-parse", "--show-toplevel"];

        var line = await processes.CommandLine.RunAsync("git", arguments, scenario.Outer, (byte[]?)null);
        var bounded = await processes.Bounded.RunAsync(new BoundedProcessRequest("git", arguments) { WorkingDirectory = scenario.Outer }, CancellationToken.None);

        Assert.Empty(processes.Opened(scenario.Outer));
        Assert.Equal(healthy, line.ExitCode == 0);
        Assert.Equal(healthy, bounded.ExitCode == 0);
    }

    [Fact]
    public async Task A_folder_option_in_the_string_form_is_refused()
    {
        // The string form is split at spaces only, so a folder in it cannot be read reliably.
        using var scenario = Create();
        using var processes = new WorkerProcesses();

        var result = await processes.CommandLine.RunAsync("git", $"-C {scenario.RepositoryName} {TopLevel}", scenario.Outer);

        Assert.Equal(-1, result.ExitCode);
        Assert.Empty(processes.Starts);
        Assert.False(string.IsNullOrWhiteSpace(result.Stderr));
    }

    [Theory]
    [InlineData("clone")]
    [InlineData("clone into")]
    [InlineData("add the remote")]
    [InlineData("trust the folder")]
    public async Task A_folder_whose_name_looks_like_the_option_is_used_like_any_other(string action)
    {
        using var scenario = Create();
        var folder = Path.Combine(scenario.Root, "a -C b");
        Directory.CreateDirectory(folder);
        var origin = Path.Combine(folder, "origin.git");
        Directory.Move(Path.Combine(scenario.Root, "nested-remote.git"), origin);
        using var processes = new WorkerProcesses();
        // The trust is a setting of the person, so nothing is asked and nothing is written.
        processes.AnswerInstead = start => action != "trust the folder" ? null
            : start.Arguments.Contains("--is-inside-work-tree", StringComparison.Ordinal) ? new CommandLineResult(128, "", "fatal: detected dubious ownership in repository")
            : new CommandLineResult(0, "", "");
        var git = Service(processes);

        switch (action)
        {
            case "clone":
                Assert.True((await git.CloneAsync(folder, origin, null, CancellationToken.None)).Success);
                Assert.True(File.Exists(Path.Combine(folder, "origin", "README.md")));
                break;
            case "clone into":
                Assert.True((await git.CloneIntoAsync(Path.Combine(folder, "into"), origin, null, CancellationToken.None)).Success);
                Assert.True(File.Exists(Path.Combine(folder, "into", "README.md")));
                break;
            case "add the remote":
                Assert.Equal((true, null), await git.AddRemoteAsync(scenario.Nested, "second", origin, CancellationToken.None));
                Assert.Equal(origin, NestedRepositoryScenario.Git(scenario.Nested, "remote get-url second"));
                break;
            default:
                await git.AddSafeDirectoryAsync(folder, CancellationToken.None);
                Assert.Equal($"config --global --add safe.directory {folder.Replace('\\', '/')}", processes.Starts[^1].Arguments);
                break;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_submodule_is_a_repository_of_its_own(bool healthy)
    {
        using var scenario = Create();
        NestedRepositoryScenario.Git(scenario.Outer, $"-c protocol.file.allow=always submodule add -q \"{Path.Combine(scenario.Root, "nested-remote.git").Replace('\\', '/')}\" module");
        var module = Path.Combine(scenario.Outer, "module");
        Assert.True(File.Exists(Path.Combine(module, ".git")));
        File.WriteAllText(Path.Combine(module, "new.txt"), "new\n");
        if (!healthy)
            File.Delete(Path.Combine(module, ".git"));
        var before = scenario.Snapshot();
        using var processes = new WorkerProcesses();

        var line = await processes.CommandLine.RunAsync("git", "add --all :/", module);
        var bounded = await processes.Bounded.RunAsync(new BoundedProcessRequest("git", TopLevel.Split(' ')) { WorkingDirectory = module }, CancellationToken.None);

        Assert.Empty(processes.Opened(scenario.Outer));
        Assert.Equal(healthy, line.ExitCode == 0);
        Assert.Equal(healthy, bounded.ExitCode == 0);
        if (!healthy)
        {
            Assert.Equal("", Differences(before, scenario.Snapshot()));
            return;
        }

        Assert.Equal("A  new.txt", NestedRepositoryScenario.Git(module, "status --porcelain"));
        // A git that the outer one starts in the submodule finds it as well.
        var outer = await processes.CommandLine.RunAsync("git", "status --porcelain -- module", scenario.Outer);
        Assert.Equal(0, outer.ExitCode);
        Assert.Equal(NestedRepositoryScenario.Git(scenario.Outer, "status --porcelain -- module"), outer.Stdout?.Trim());
        Assert.Contains("module", outer.Stdout);
    }

    [Theory]
    [InlineData("log -M -C --name-status --format=%H")]
    [InlineData("diff-tree -M -C -r --name-status --root HEAD")]
    [InlineData("-c core.quotepath=false log -C --format=%H")]
    public async Task Copy_detection_is_not_a_folder(string arguments)
    {
        using var scenario = Create();
        using var processes = new WorkerProcesses();
        var expected = NestedRepositoryScenario.Git(scenario.Nested, arguments);

        var line = await processes.CommandLine.RunAsync("git", arguments.Split(' '), scenario.Nested, (byte[]?)null);

        Assert.Equal(0, line.ExitCode);
        Assert.Equal(expected, line.Stdout?.Trim().ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task A_list_separator_above_the_repository_is_refused_before_anything_starts()
    {
        using var scenario = Create(BrokenGit.Removed);
        var folder = MoveWorkspaceInto(scenario, "a" + Path.PathSeparator + "b");
        var before = scenario.Snapshot();
        using var processes = new WorkerProcesses();

        var line = await processes.CommandLine.RunAsync("git", "add --all :/", Path.Combine(folder, "nested"));
        var bounded = await processes.Bounded.RunAsync(
            new BoundedProcessRequest("git", TopLevel.Split(' ')) { WorkingDirectory = Path.Combine(folder, "nested") }, CancellationToken.None);

        Assert.Equal("", Differences(before, scenario.Snapshot()));
        Assert.Empty(processes.Starts);
        Assert.Equal(-1, line.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(line.Stderr));
        Assert.False(bounded.Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_list_separator_in_the_name_of_the_repository_is_allowed(bool healthy)
    {
        using var scenario = Create();
        if (!healthy)
            scenario.Break(BrokenGit.Removed);
        var folder = Path.Combine(scenario.Outer, "ne" + Path.PathSeparator + "sted");
        Directory.Move(scenario.Nested, folder);
        using var processes = new WorkerProcesses();

        var line = await processes.CommandLine.RunAsync("git", TopLevel, folder);

        Assert.Empty(processes.Opened(scenario.Outer));
        Assert.Equal(healthy, line.ExitCode == 0);
    }

    [Fact]
    public async Task A_folder_that_is_a_link_to_nothing_is_a_failure()
    {
        using var scenario = Create(BrokenGit.Removed);
        var target = Path.Combine(scenario.Root, "target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(scenario.Outer, "link");
        CreateDirectoryLink(link, target);
        Directory.Delete(target);
        using var processes = new WorkerProcesses();

        var line = await processes.CommandLine.RunAsync("git", TopLevel, link);

        Assert.NotEqual(0, line.ExitCode);
        Assert.Empty(processes.Opened(scenario.Outer));
    }

    private static GitService Service(WorkerProcesses processes)
    {
        var runner = new GitProcessRunner(processes.CommandLine, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        var reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        return new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, reader, new LibGit2SharpGitIgnoreService());
    }

    private static string Spell(NestedRepositoryScenario scenario, string spelling, SubstDrive? drive)
    {
        switch (spelling)
        {
            case "trailing separator":
                return scenario.Nested + Path.DirectorySeparatorChar;
            case "parent is a link":
                CreateDirectoryLink(Path.Combine(scenario.Root, "link"), scenario.Outer);
                return Path.Combine(scenario.Root, "link", scenario.RepositoryName);
            case "folder is a link":
                CreateDirectoryLink(Path.Combine(scenario.Root, "link"), scenario.Nested);
                return Path.Combine(scenario.Root, "link");
            case "relative":
                return Path.Combine(scenario.Outer, "..", scenario.WorkspaceName, ".", scenario.RepositoryName);
            case "other letter case":
                return scenario.Nested.ToUpperInvariant();
            case "forward slashes":
                return scenario.Nested.Replace('\\', '/');
            case "short name":
                var shortName = new StringBuilder(1024);
                Assert.NotEqual(0u, GetShortPathNameW(scenario.Nested, shortName, (uint)shortName.Capacity));
                return shortName.ToString();
            case "UNC":
                return @"\\localhost\" + scenario.Nested[0] + "$" + scenario.Nested[2..];
            case "subst drive":
                return Path.Combine(drive!.Folder, scenario.WorkspaceName, scenario.RepositoryName);
            case "below a drive root":
                return Path.Combine(drive!.Folder, scenario.RepositoryName);
            default:
                return scenario.Nested;
        }
    }

    private static string MoveWorkspaceInto(NestedRepositoryScenario scenario, string parent)
    {
        var folder = Path.Combine(scenario.Root, parent, scenario.WorkspaceName);
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        Directory.Move(scenario.Outer, folder);
        return folder;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string path, StringBuilder shortPath, uint length);

    /// <summary>A drive letter for a folder, on a letter nothing uses; taken away again at the end.</summary>
    private sealed class SubstDrive : IDisposable
    {
        private readonly string _letter;

        public SubstDrive(string folder)
        {
            // Two test processes can choose the same letter; subst refuses the second one, which then takes the next.
            foreach (var letter in "QRTUVWYPO")
            {
                if (Directory.Exists(letter + @":\") || DriveInfo.GetDrives().Any(drive => drive.Name[0] == letter))
                    continue;
                if (Subst(letter + ":", folder) != 0)
                    continue;
                _letter = letter + ":";
                return;
            }

            throw new InvalidOperationException("There is no free drive letter.");
        }

        public string Folder => _letter + @"\";

        public void Dispose() => Assert.Equal(0, Subst(_letter, "/D"));

        private static int Subst(params string[] arguments)
        {
            var start = new ProcessStartInfo("subst.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("subst could not be started.");
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
    }
}
