using System.Diagnostics;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Repos;

/// <summary>
/// A repository added to a Feature is a new folder with a worktree in it. GrayMoon asks CodeGraph for nothing then: the server
/// that an AI tool runs in the Feature finds the folder by itself. Shown with the installed CLI and its real server on a
/// throwaway Workspace with the nested layout of a Feature.
/// </summary>
public sealed class CodeGraphAdditionLiveTests : IAsyncLifetime
{
    private const string Feature = "login";
    private const string Member = "shop";
    private const string Added = "extra";

    private readonly string _parent = TestDirectory.Create("codegraph-addition");
    private readonly WorkerCommandHost _host = new();
    private readonly CodeGraphCli _cli = new(
        new CommandLineService(NullLogger<CommandLineService>.Instance, Microsoft.Extensions.Options.Options.Create(new ProcessExecutionOptions())),
        new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<CodeGraphCli>.Instance);
    private readonly List<Process> _servers = [];
    private readonly string _workspace;
    private readonly string _feature;

    public CodeGraphAdditionLiveTests()
    {
        _workspace = Path.Combine(_parent, "ws");
        _feature = Path.Combine(_parent, "features", Feature);
    }

    public async ValueTask InitializeAsync()
    {
        GitScenarios.CommittedRepository(_workspace);
        Write(_workspace, ".gitignore", $"/.codegraph/\n/{Member}/\n/{Added}/\n");
        Write(_workspace, "codegraph.json", $"{{ \"include\": [\"{Member}/\", \"{Added}/\"] }}\n");
        Commit(_workspace);
        foreach (var (name, type) in new[] { (Member, "Cart"), (Added, "Voucher") })
        {
            GitScenarios.CommittedRepository(Path.Combine(_workspace, name));
            Write(_workspace, $"{name}/src/{type}.cs", $"namespace Shop;\n\npublic class {type}\n{{\n    public int Total() => 1;\n}}\n");
            Commit(Path.Combine(_workspace, name));
        }

        await AddWorktreeAsync(null);
        await AddWorktreeAsync(Member);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            if (!server.HasExited)
                server.Kill(entireProcessTree: true);
            server.Dispose();
        }

        // The server runs its index in a process of its own, which the files in the index folder name.
        foreach (var root in new[] { _feature, _workspace })
            await _cli.KillIndexProcessesAsync(root, CancellationToken.None);
        _host.Dispose();
        TestDirectory.Delete(_parent);
    }

    [CodeGraphLiveFact]
    public async Task A_running_server_finds_an_added_repository_and_no_checkout_has_a_change()
    {
        Index(_feature);
        StartServer(_feature);
        await AssertFoundAsync(_feature, "Cart");
        var database = new FileInfo(Path.Combine(_feature, CodeGraphCli.DataFolderName, CodeGraphCli.DatabaseFileName)).CreationTimeUtc;
        var before = TrackedState();

        await AddWorktreeAsync(Added);

        await AssertFoundAsync(_feature, "Voucher");
        Write(_feature, $"{Added}/src/Later.cs", "public class LaterThing { }\n");
        await AssertFoundAsync(_feature, "LaterThing");
        File.Delete(Path.Combine(_feature, Added, "src", "Later.cs"));
        Assert.Equal(before, TrackedState());
        // The same index, not one that was built again.
        Assert.Equal(database, new FileInfo(Path.Combine(_feature, CodeGraphCli.DataFolderName, CodeGraphCli.DatabaseFileName)).CreationTimeUtc);
    }

    [CodeGraphLiveFact]
    public async Task Without_a_server_the_added_repository_is_found_when_one_starts()
    {
        Index(_feature);
        await AddWorktreeAsync(Added);
        Assert.False(IsFound(_feature, "Voucher"), "Something indexed the folder although no server runs.");

        StartServer(_feature);

        await AssertFoundAsync(_feature, "Voucher");
    }

    [CodeGraphLiveFact]
    public async Task A_repository_added_during_the_first_index_build_is_found_by_the_server()
    {
        for (var i = 0; i < 4000; i++)
            Write(_feature, $"{Member}/src/gen/T{i}.cs", $"namespace Shop.Gen;\n\npublic class T{i}\n{{\n    public int A{i}() => B{i}();\n\n    public int B{i}() => {i};\n}}\n");
        Assert.True(_cli.TryStartInit(CodeGraphCli.FindOnPath()!, _feature));
        // The run has created its database (168 KB) and writes the first files.
        var database = new FileInfo(Path.Combine(_feature, CodeGraphCli.DataFolderName, CodeGraphCli.DatabaseFileName));
        while ((!database.Exists || database.Length < 300_000) && _cli.IsInitRunning(_feature))
        {
            await Task.Delay(5);
            database.Refresh();
        }

        await AddWorktreeAsync(Added);

        Assert.True(_cli.IsInitRunning(_feature), "The index build was over before the repository was added.");
        string outcome;
        var from = 0;
        do
            (outcome, from) = await _cli.WatchInitAsync(_feature, from, null, CancellationToken.None);
        while (outcome == CodeGraphCli.InitRunning);
        Assert.Equal(CodeGraphCli.InitCompleted, outcome);

        StartServer(_feature);

        await AssertFoundAsync(_feature, "Voucher");
        await AssertFoundAsync(_feature, "T3999");
    }

    [CodeGraphLiveFact]
    public async Task The_Workspace_and_the_Feature_have_an_index_each()
    {
        Index(_workspace);
        Index(_feature);
        StartServer(_workspace);
        StartServer(_feature);
        await AddWorktreeAsync(Added);
        Write(_feature, $"{Added}/src/OnlyInFeature.cs", "public class OnlyInFeature { }\n");
        Write(_workspace, $"{Added}/src/OnlyInWorkspace.cs", "public class OnlyInWorkspace { }\n");

        await AssertFoundAsync(_feature, "OnlyInFeature");
        await AssertFoundAsync(_workspace, "OnlyInWorkspace");

        Assert.False(IsFound(_workspace, "OnlyInFeature"));
        Assert.False(IsFound(_feature, "OnlyInWorkspace"));
    }

    /// <summary>What Remove Feature does first, while an AI tool still has its server in the Feature.</summary>
    [CodeGraphLiveFact]
    public async Task Removing_the_index_of_a_Feature_ends_its_server_and_leaves_the_index_of_the_Workspace()
    {
        Index(_workspace);
        Index(_feature);
        StartServer(_workspace);
        StartServer(_feature);
        await AddWorktreeAsync(Added);
        await AssertFoundAsync(_feature, "Voucher");
        await WaitUntilAsync(() => CodeGraphCli.ReadIndexProcessIds(_feature).Count > 0, "The server in the Feature names no process.");
        var processes = CodeGraphCli.ReadIndexProcessIds(_feature).Select(p => p.Pid).ToList();

        var response = await new UninitCodeGraphCommand(_cli).ExecuteAsync(new UninitCodeGraphRequest { Root = _feature });

        Assert.Equal(("Removed", null), (response.Outcome, response.Message));
        Assert.All(processes, pid => Assert.False(IsRunning(pid), $"Process {pid} still runs."));
        Assert.False(File.Exists(Path.Combine(_feature, CodeGraphCli.DataFolderName, CodeGraphCli.DatabaseFileName)));
        Write(_workspace, $"{Member}/src/AfterRemoval.cs", "public class AfterRemoval { }\n");
        await AssertFoundAsync(_workspace, "AfterRemoval");
        // Nothing holds a worktree of the Feature any more.
        foreach (var name in new[] { Added, Member })
        {
            HistoryRepository.GitIn(Path.Combine(_workspace, name), "worktree", "remove", Path.Combine(_feature, name));
            Assert.False(Directory.Exists(Path.Combine(_feature, name)));
        }
    }

    /// <summary>The command of the App for a creation and for an addition. Null is the Workspace repository.</summary>
    private async Task AddWorktreeAsync(string? repository)
    {
        var main = repository is null ? _workspace : Path.Combine(_workspace, repository);
        var created = Assert.IsType<CreateGitWorktreeResponse>(await _host.RunAsync(WorkerHubMethods.CreateGitWorktree, new CreateGitWorktreeRequest
        {
            MainRepositoryPath = main,
            WorktreePath = repository is null ? _feature : Path.Combine(_feature, repository),
            BranchName = Feature,
            BaseCommitSha = GitConfigTestSupport.Git(main, "rev-parse HEAD").Trim(),
            RequireBranchAtBase = true,
        }));
        Assert.True(created.Success, created.ErrorMessage);
    }

    private static void Index(string root) => Assert.Equal(0, CodeGraphSample.Run(root, ["init", "-y"], withGit: true).ExitCode);

    /// <summary>The server as an AI tool starts it: over standard input and output, which stay open.</summary>
    private void StartServer(string root)
    {
        var start = new ProcessStartInfo(CodeGraphCli.FindOnPath()!, ["serve", "--mcp", "--no-telemetry", "-p", root])
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in CodeGraphSymbolReader.ReadEnvironment())
            start.Environment[name] = value;
        start.Environment.Remove("GIT_DIR");
        var server = Process.Start(start)!;
        _servers.Add(server);
        server.OutputDataReceived += static (_, _) => { };
        server.ErrorDataReceived += static (_, _) => { };
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        server.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");
        server.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        server.StandardInput.Flush();
    }

    private static bool IsFound(string root, string symbol)
    {
        var (exitCode, output) = CodeGraphSample.Run(root, CodeGraphSymbolReader.SearchArguments(symbol));
        return exitCode == 0 && output.Contains($"\"{symbol}\"", StringComparison.Ordinal);
    }

    private static Task AssertFoundAsync(string root, string symbol) => WaitUntilAsync(() => IsFound(root, symbol), $"'{symbol}' was not found in {root}.");

    private static async Task WaitUntilAsync(Func<bool> isSo, string otherwise)
    {
        for (var waited = Stopwatch.StartNew(); !isSo(); await Task.Delay(500))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(90), otherwise);
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The branch, what git sees as changed and the configuration of CodeGraph, in both checkouts.</summary>
    private string TrackedState() => string.Join('\n', new[] { _workspace, Path.Combine(_workspace, Member), Path.Combine(_workspace, Added), _feature, Path.Combine(_feature, Member) }
        .Select(r => GitConfigTestSupport.Git(r, "status --porcelain --branch"))
        .Concat([File.ReadAllText(Path.Combine(_workspace, "codegraph.json")), File.ReadAllText(Path.Combine(_feature, "codegraph.json"))]));

    private static void Write(string root, string path, string content)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private static void Commit(string repository)
    {
        HistoryRepository.GitIn(repository, "add", "-A");
        HistoryRepository.GitIn(repository, "commit", "-q", "-m", "change");
    }
}
