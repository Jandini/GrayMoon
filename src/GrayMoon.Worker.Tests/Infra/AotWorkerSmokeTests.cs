using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Hosted;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Infra;

/// <summary>
/// Runs only when <c>GRAYMOON_AOT_WORKER_EXE</c> names a published Native AOT Worker exe;
/// <c>dev/Test-WorkerAot.ps1</c> publishes one and sets it. Otherwise the test is reported as skipped.
/// </summary>
public sealed class AotWorkerFactAttribute : FactAttribute
{
    public const string ExeVariable = "GRAYMOON_AOT_WORKER_EXE";

    public AotWorkerFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExeVariable)))
            Skip = $"Needs a published Native AOT Worker: run dev/Test-WorkerAot.ps1 (it sets {ExeVariable}).";
    }
}

/// <summary>
/// The unit tests run on the normal runtime and so cannot show that the Native AOT exe works: there, a type missing
/// from the JSON context or a property read by name fails only when that code runs. This test starts the published
/// exe against a real hub hosted here and sends it commands the way the App does.
/// </summary>
public sealed class AotWorkerSmokeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [AotWorkerFact]
    public async Task The_published_exe_connects_and_answers_commands()
    {
        var exe = Environment.GetEnvironmentVariable(AotWorkerFactAttribute.ExeVariable)!;
        Assert.True(File.Exists(exe), $"{AotWorkerFactAttribute.ExeVariable} points to a file that does not exist: {exe}");

        var root = TestDirectory.Create("aot-smoke");
        var state = new HubState();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(state);
        builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 8 * 1024 * 1024);
        await using var app = builder.Build();
        app.MapHub<TestWorkerHub>("/hub/worker");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var hub = app.Services.GetRequiredService<IHubContext<TestWorkerHub>>();

        var output = new StringBuilder();
        using var hooks = ReservedPort.Take();
        using var worker = StartWorker(exe, address + "/hub/worker", hooks.Port, output);
        try
        {
            // Version reporting: the App compares this value to decide whether the Worker must be updated.
            var semVer = await state.SemVer.Task.WaitAsync(Timeout);
            Assert.False(string.IsNullOrWhiteSpace(semVer));
            Assert.NotEqual("0.0.0", semVer);
            Assert.False(state.InstallDamage.Task.IsCompleted, "The exe reported a damaged install: " + (state.InstallDamage.Task.IsCompleted ? state.InstallDamage.Task.Result : ""));

            GitScenarios.CommittedRepository(Path.Combine(root, "ws", "repo"));

            async Task<JsonElement> Send(string command, object? args)
            {
                var requestId = Guid.NewGuid().ToString("N");
                var pending = state.Expect(requestId);
                JsonElement? json = args is null ? null : JsonSerializer.SerializeToElement(args);
                await hub.Clients.All.SendAsync(WorkerHubMethods.RequestCommand, requestId, command, json, (string?)null);
                return await pending.WaitAsync(Timeout);
            }

            // No arguments, a response with many members, and processes started by the exe.
            var hostInfo = await Send(WorkerHubMethods.GetHostInfo, null);
            Assert.True(hostInfo.GetProperty("success").GetBoolean(), hostInfo.GetRawText());
            Assert.True(hostInfo.GetProperty("data").EnumerateObject().Count() > 3, hostInfo.GetRawText());
            // The hub writes nulls: the App reads "error" on every response.
            Assert.Equal(JsonValueKind.Null, hostInfo.GetProperty("error").ValueKind);

            var exists = await Send("GetWorkspaceExists", new { workspaceRoot = root, workspaceName = "ws" });
            Assert.True(exists.GetProperty("data").GetProperty("exists").GetBoolean(), exists.GetRawText());

            // Reads the repository in process (LibGit2Sharp) and with the git CLI.
            var branches = await Send("GetBranches", new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", repositoryId = 1 });
            Assert.True(branches.GetProperty("success").GetBoolean(), branches.GetRawText());
            var current = branches.GetProperty("data").GetProperty("currentBranch").GetString();
            Assert.False(string.IsNullOrWhiteSpace(current), branches.GetRawText());
            Assert.Contains(current, branches.GetProperty("data").GetProperty("localBranches").EnumerateArray().Select(b => b.GetString()));

            // Branch Activity: refs, trees and contents in process, the log with the git CLI, nested records both ways.
            var range = new { stickyAnchorSha = (string?)null };
            var history = await Send(WorkerHubMethods.GetGitBranchHistory, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", range });
            Assert.True(history.GetProperty("success").GetBoolean(), history.GetRawText());
            var read = history.GetProperty("data").GetProperty("history");
            var commit = Assert.Single(read.GetProperty("commits").EnumerateArray().ToList());
            var sha = commit.GetProperty("sha").GetString();
            Assert.Equal("README.md", commit.GetProperty("files")[0].GetProperty("path").GetString());
            var known = await Send(WorkerHubMethods.GetGitBranchHistory, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", range = new { knownRangeKey = read.GetProperty("rangeKey").GetString() } });
            Assert.True(known.GetProperty("data").GetProperty("history").GetProperty("notModified").GetBoolean(), known.GetRawText());
            var comparison = await Send(WorkerHubMethods.CompareGitRevisions, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", toSha = sha });
            Assert.Equal("README.md", comparison.GetProperty("data").GetProperty("comparison").GetProperty("files")[0].GetProperty("path").GetString());
            var diff = await Send(WorkerHubMethods.GetGitRevisionFileDiff, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", toSha = sha, path = "README.md" });
            Assert.Equal("x\n", diff.GetProperty("data").GetProperty("diff").GetProperty("document").GetProperty("modifiedContent").GetString());
            var tree = await Send(WorkerHubMethods.GetGitRevisionTree, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", sha });
            Assert.Equal("README.md", tree.GetProperty("data").GetProperty("page").GetProperty("entries")[0].GetProperty("name").GetString());
            var file = await Send(WorkerHubMethods.GetGitRevisionFile, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", sha, path = "README.md" });
            Assert.Equal("eAo=", file.GetProperty("data").GetProperty("contentBase64").GetString());

            // A commit that is not there: the App tells it apart by its code.
            var gone = await Send(WorkerHubMethods.CompareGitRevisions, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", toSha = new string('a', 40) });
            Assert.False(gone.GetProperty("success").GetBoolean(), gone.GetRawText());
            Assert.Equal(GitRevisionErrorCodes.CommitMissing, gone.GetProperty("data").GetProperty("errorCode").GetString());
            // And a file that the commit does not have.
            var noFile = await Send(WorkerHubMethods.GetGitRevisionFileDiff, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", fromSha = sha, toSha = sha, path = "absent.md" });
            Assert.Equal(GitRevisionErrorCodes.FileMissing, noFile.GetProperty("data").GetProperty("errorCode").GetString());

            await CheckUncommittedFilesAsync(Send, root);
            await CheckLineCountsAsync(Send, root);

            // The App stores the list from what is pushed, not from the answer.
            var pushed = await state.Snapshot.Task.WaitAsync(Timeout);
            Assert.Equal(40, ChangeOf(pushed.GetProperty("snapshot"), "README.md").GetProperty("indexId").GetString()!.Length);
            Assert.Equal(20_005, pushed.GetProperty("snapshot").GetProperty("insertions").GetInt32());

            // A repository that is there and damaged is a failure, one that is not there an answer.
            GitScenarios.CommittedRepository(Path.Combine(root, "ws", "damaged"));
            File.Delete(Path.Combine(root, "ws", "damaged", ".git", "HEAD"));
            var damaged = await Send(WorkerHubMethods.GetGitBranchHistory, new { workspaceRoot = root, workspaceName = "ws", repositoryName = "damaged", range });
            Assert.False(damaged.GetProperty("success").GetBoolean(), damaged.GetRawText());
            Assert.Equal("Git cannot open this repository.", damaged.GetProperty("error").GetString());
            var notThere = await Send("SyncRepository", new { workspaceRoot = root, workspaceName = "ws", repositoryName = "not-there", workspaceId = 1, repositoryId = 4, cloneUrl = Path.Combine(root, "none.git") });
            Assert.False(notThere.GetProperty("success").GetBoolean(), notThere.GetRawText());
            Assert.True(notThere.GetProperty("data").GetProperty("notCloned").GetBoolean(), notThere.GetRawText());

            // A failed read is answered and also pushed, for the state that the App keeps.
            var absent = await Send("GetGitChangeStatus", new { workspaceRoot = root, workspaceName = "ws", repositoryName = "absent", workspaceId = 1, repositoryId = 7 });
            Assert.False(absent.GetProperty("success").GetBoolean(), absent.GetRawText());
            var failedScan = await state.ScanFailed.Task.WaitAsync(Timeout);
            Assert.Equal(7, failedScan.GetProperty("repositoryId").GetInt32());
            Assert.Equal(GitChangesScanErrorCodes.RepositoryNotFound, failedScan.GetProperty("errorCode").GetString());
            Assert.True(failedScan.GetProperty("version").GetInt64() > 0, failedScan.GetRawText());

            // No index in this Workspace: the answer says so whether CodeGraph is installed here or not.
            var symbols = await Send(WorkerHubMethods.QueryCodeSymbols, new { workspaceRoot = root, workspaceName = "ws", text = "Main" });
            Assert.True(symbols.GetProperty("success").GetBoolean(), symbols.GetRawText());
            Assert.Contains((CodeSymbolOutcome)symbols.GetProperty("data").GetProperty("outcome").GetInt32(), new[] { CodeSymbolOutcome.NotInstalled, CodeSymbolOutcome.NotIndexed });

            // What Remove Feature names before a discard: nested objects in a list, and a second process for the folder.
            var repo = Path.Combine(root, "ws", "repo");
            var notes = Path.Combine(repo, "notes");
            Directory.CreateDirectory(notes);
            File.WriteAllText(Path.Combine(notes, "a.txt"), "a");
            File.WriteAllText(Path.Combine(notes, "b.txt"), "b");
            var inspected = await Send("InspectWorktree", new { mainRepositoryPath = repo, worktreePath = repo, includeWorkingTreeFingerprint = true });
            Assert.True(inspected.GetProperty("success").GetBoolean(), inspected.GetRawText());
            Assert.False(string.IsNullOrEmpty(inspected.GetProperty("data").GetProperty("workingTreeFingerprint").GetString()), inspected.GetRawText());
            var uncommitted = inspected.GetProperty("data").GetProperty("uncommitted");
            Assert.Equal(2, uncommitted.GetProperty("pathCount").GetInt32());
            var lost = Assert.Single(uncommitted.GetProperty("entries").EnumerateArray().ToList());
            Assert.Equal("notes/", lost.GetProperty("path").GetString());
            Assert.Equal("untrackedFolder", lost.GetProperty("kind").GetString());
            Assert.Equal(2, lost.GetProperty("fileCount").GetInt32());
            Directory.Delete(notes, recursive: true);

            // A version update replaces an existing file (File.Replace on Windows). A plain move would lose the hidden attribute.
            var versionFile = Path.Combine(root, "ws", "repo", "version.txt");
            File.WriteAllText(versionFile, "name=x\r\nversion=1.0.0\r\n");
            File.SetAttributes(versionFile, File.GetAttributes(versionFile) | FileAttributes.Hidden);
            var versions = await Send("UpdateFileVersions", new
            {
                workspaceRoot = root,
                workspaceName = "ws",
                repositoryName = "repo",
                filePath = "version.txt",
                versionPattern = "version={@Pkg}",
                tokenValues = new Dictionary<string, string> { ["@Pkg"] = "2.0.0" },
            });
            Assert.True(versions.GetProperty("success").GetBoolean(), versions.GetRawText());
            Assert.Equal(1, versions.GetProperty("data").GetProperty("updatedCount").GetInt32());
            Assert.Equal("name=x\r\nversion=2.0.0\r\n", File.ReadAllText(versionFile));
            if (OperatingSystem.IsWindows())
                Assert.True(File.GetAttributes(versionFile).HasFlag(FileAttributes.Hidden));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(versionFile)!, "*.graymoon-tmp"));

            // A response that reports failure must reach the hub as failed, with its message (ICommandOutcome).
            var checkout = await Send("CheckoutBranch", new { workspaceRoot = root, workspaceName = "ws", repositoryName = "repo", branchName = "no-such-branch" });
            Assert.False(checkout.GetProperty("success").GetBoolean(), checkout.GetRawText());
            Assert.False(string.IsNullOrWhiteSpace(checkout.GetProperty("error").GetString()), checkout.GetRawText());
            Assert.False(checkout.GetProperty("data").GetProperty("success").GetBoolean(), checkout.GetRawText());

            // A command that throws: required arguments are missing.
            var missingArgs = await Send("SyncRepository", null);
            Assert.False(missingArgs.GetProperty("success").GetBoolean(), missingArgs.GetRawText());
            Assert.Contains("Args required", missingArgs.GetProperty("error").GetString());

            // Queue status crosses the hub as an int and a Dictionary<int, int>.
            await state.QueueStatus.Task.WaitAsync(Timeout);
        }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException($"{ex.Message}{Environment.NewLine}--- Worker output ---{Environment.NewLine}{output}", ex);
        }
        finally
        {
            try { worker.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            worker.WaitForExit(10_000);
            TestDirectory.Delete(root);
        }
    }

    /// <summary>
    /// The checks of <see cref="CheckUncommittedFilesAsync"/> on the normal runtime, so that they are known to be right before the exe
    /// is asked: the request is read, answered and written as in the Worker, without a hub and without a process of its own.
    /// </summary>
    [Fact]
    public async Task The_commands_for_uncommitted_files_answer_on_the_normal_runtime()
    {
        var root = TestDirectory.Create("uncommitted-commands");
        var services = new WorktreeTestServices();
        var git = new GitCliRepositoryGitChangesService(
            services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: services.Access);
        var cache = new GitChangesSnapshotCache();
        var registry = new GitChangesRepositoryRegistry();
        var options = Options.Create(new GitChangesOptions());
        var coordinator = new GitStatusRefreshCoordinator(git, cache, options, NullLogger<GitStatusRefreshCoordinator>.Instance);
        var watchers = new GitRepositoryWatcherManager(
            coordinator, cache, registry, options, NullLoggerFactory.Instance, NullLogger<GitRepositoryWatcherManager>.Instance, services.Access);
        try
        {
            await CheckUncommittedFilesAsync(Send, root);
            await CheckLineCountsAsync(Send, root);
        }
        finally
        {
            watchers.Dispose();
            coordinator.Dispose();
            TestDirectory.Delete(root);
        }

        async Task<JsonElement> Send(string command, object? args)
        {
            var request = new CommandJobFactory().CreateCommandJob("r", command, JsonSerializer.SerializeToElement(args)).CommandJob!.Request;
            object answer = request switch
            {
                GetGitChangeStatusRequest r => await new GetGitChangeStatusCommand(coordinator, registry, watchers, NullLogger<GetGitChangeStatusCommand>.Instance).ExecuteAsync(r),
                GetGitFileDiffRequest r => await new GetGitFileDiffCommand(git).ExecuteAsync(r),
                GetFileContentsRequest r => await new GetFileContentsCommand(services.Access).ExecuteAsync(r),
                _ => throw new ArgumentException($"No command for {command} here.")
            };
            var (success, error) = JobBackgroundService.GetCommandSuccessAndError(answer);
            using var json = JsonDocument.Parse(WorkerJsonOptions.SerializeResponse(new WorkerCommandResponse(success, answer, error)));
            return json.RootElement.Clone();
        }
    }

    /// <summary>
    /// What the map and the review ask about files that are not committed: the list with the stamp of each file, the last commit against
    /// the folder for a renamed file, and the content of a file, which a link must not lead out of the repository.
    /// </summary>
    private static async Task CheckUncommittedFilesAsync(Func<string, object?, Task<JsonElement>> send, string root)
    {
        const string name = "uncommitted";
        var repo = Path.Combine(root, "ws", name);
        GitScenarios.CommittedRepository(repo);
        GitConfigTestSupport.Git(repo, "mv README.md GUIDE.md");
        var guide = Path.Combine(repo, "GUIDE.md");
        File.WriteAllText(guide, "x\nmore\n");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "new\n");

        var status = await send("GetGitChangeStatus", new { workspaceRoot = root, workspaceName = "ws", repositoryName = name, workspaceId = 1, repositoryId = 2 });
        Assert.True(status.GetProperty("success").GetBoolean(), status.GetRawText());
        var changes = status.GetProperty("data").GetProperty("snapshot").GetProperty("changes").EnumerateArray().ToDictionary(c => c.GetProperty("path").GetString()!);
        Assert.Equal(["GUIDE.md", "new.txt"], changes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("README.md", changes["GUIDE.md"].GetProperty("originalPath").GetString());
        var stamp = changes["GUIDE.md"].GetProperty("stamp");
        Assert.Equal(7, stamp.GetProperty("length").GetInt64());
        Assert.Equal(File.GetLastWriteTimeUtc(guide).Ticks, stamp.GetProperty("writeTicks").GetInt64());
        Assert.Equal(4, changes["new.txt"].GetProperty("stamp").GetProperty("length").GetInt64());

        var renamed = await send("GetGitFileDiff", new
        {
            workspaceRoot = root, workspaceName = "ws", repositoryName = name,
            path = "GUIDE.md", originalPath = "README.md", comparison = (int)GitDiffComparison.WorkingTree,
        });
        Assert.True(renamed.GetProperty("success").GetBoolean(), renamed.GetRawText());
        var document = renamed.GetProperty("data").GetProperty("diff");
        Assert.Equal((int)GitDiffContentState.Normal, document.GetProperty("state").GetInt32());
        Assert.Equal((int)GitDiffComparison.WorkingTree, document.GetProperty("comparison").GetInt32());
        Assert.Equal("README.md", document.GetProperty("originalPath").GetString());
        Assert.Equal("x\n", document.GetProperty("originalContent").GetString());
        Assert.Equal("x\nmore\n", document.GetProperty("modifiedContent").GetString());

        var absent = await send("GetGitFileDiff", new { workspaceRoot = root, workspaceName = "ws", repositoryName = name, path = "absent.md", comparison = (int)GitDiffComparison.WorkingTree });
        Assert.Equal(GitRevisionErrorCodes.FileMissing, absent.GetProperty("data").GetProperty("diff").GetProperty("errorCode").GetString());

        var text = await Contents("new.txt", asBase64: false);
        Assert.Equal("new\n", text.GetProperty("content").GetString());
        var bytes = await Contents("new.txt", asBase64: true);
        Assert.Equal("bmV3Cg==", bytes.GetProperty("contentBase64").GetString());

        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        var link = Path.Combine(repo, "out");
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await WorktreeTestServices.NewCommandLine().RunAsync("cmd", ["/c", "mklink", "/J", link, outside])).ExitCode);
        else
            Directory.CreateSymbolicLink(link, outside);
        var refused = await Contents("out/secret.txt", asBase64: false);
        Directory.Delete(link);
        Assert.Contains("leaves the repository through a link", refused.GetProperty("errorMessage").GetString());
        Assert.Equal(JsonValueKind.Null, refused.GetProperty("content").ValueKind);

        async Task<JsonElement> Contents(string filePath, bool asBase64)
        {
            var file = await send("GetFileContents", new { workspaceRoot = root, workspaceName = "ws", repositoryName = name, filePath, asBase64 });
            Assert.True(file.GetProperty("success").GetBoolean(), file.GetRawText());
            return file.GetProperty("data");
        }
    }

    /// <summary>
    /// The id of the staged part of a file that was changed again, the lines of new files, which are read side by side and in blocks of 128 KB, and the reason for a count that
    /// is missing.
    /// </summary>
    private static async Task CheckLineCountsAsync(Func<string, object?, Task<JsonElement>> send, string root)
    {
        const string name = "counted";
        var repo = Path.Combine(root, "ws", name);
        GitScenarios.CommittedRepository(repo);
        File.WriteAllText(Path.Combine(repo, "README.md"), "x\nstaged\n");
        GitConfigTestSupport.Git(repo, "add README.md");
        File.WriteAllText(Path.Combine(repo, "README.md"), "x\nstaged\nmore\n");
        foreach (var file in new[] { "a.txt", "b.txt", "c.txt" })
            File.WriteAllText(Path.Combine(repo, file), "one\n");
        File.WriteAllText(Path.Combine(repo, "large.txt"), string.Concat(Enumerable.Repeat("0123456789\n", 20_000)) + "end");

        var counted = await SnapshotAsync();
        Assert.Equal(GitConfigTestSupport.Git(repo, "rev-parse :README.md").Trim(), ChangeOf(counted, "README.md").GetProperty("indexId").GetString());
        Assert.Equal((20_005, 1), (counted.GetProperty("insertions").GetInt32(), counted.GetProperty("stagedInsertions").GetInt32()));
        Assert.Equal(JsonValueKind.Null, counted.GetProperty("lineStatsReason").ValueKind);

        // Without the content of the staged file Git cannot count it.
        var id = ChangeOf(counted, "README.md").GetProperty("indexId").GetString()!;
        var content = Path.Combine(repo, ".git", "objects", id[..2], id[2..]);
        File.SetAttributes(content, FileAttributes.Normal);
        File.Delete(content);
        var uncounted = await SnapshotAsync();
        Assert.Equal(GitLineStatsReasons.NumstatFailed, uncounted.GetProperty("stagedLineStatsReason").GetString());
        Assert.Equal(JsonValueKind.Null, uncounted.GetProperty("stagedInsertions").ValueKind);

        async Task<JsonElement> SnapshotAsync()
        {
            var status = await send("GetGitChangeStatus", new { workspaceRoot = root, workspaceName = "ws", repositoryName = name, workspaceId = 1, repositoryId = CountedId, includeLineStats = true });
            Assert.True(status.GetProperty("success").GetBoolean(), status.GetRawText());
            return status.GetProperty("data").GetProperty("snapshot");
        }
    }

    private const int CountedId = 3;

    private static JsonElement ChangeOf(JsonElement snapshot, string path) =>
        snapshot.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("path").GetString() == path);

    private static Process StartWorker(string exe, string hubUrl, int listenPort, StringBuilder output)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            // Not the exe's own folder: an installed Worker is not started from there either.
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var argument in new[] { "run", "--hub-url", hubUrl, "--listen-port", listenPort.ToString() })
            start.ArgumentList.Add(argument);

        var process = Process.Start(start)!;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    public sealed class HubState
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();

        public TaskCompletionSource<string> SemVer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> InstallDamage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<JsonElement> ScanFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The first pushed list of <see cref="CountedId"/> that has its line counts.</summary>
        public TaskCompletionSource<JsonElement> Snapshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> QueueStatus { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<JsonElement> Expect(string requestId) =>
            _pending.GetOrAdd(requestId, _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Complete(string requestId, JsonElement response) =>
            _pending.GetOrAdd(requestId, _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(response.Clone());
    }

    /// <summary>The Worker-facing methods of the App's hub, recording what the Worker sends.</summary>
    public sealed class TestWorkerHub(HubState state) : Microsoft.AspNetCore.SignalR.Hub
    {
        public void ReportSemVer(string semVer) => state.SemVer.TrySetResult(semVer);

        public void ReportInstallDamage(string damage) => state.InstallDamage.TrySetResult(damage);

        public void ResponseCommand(string requestId, JsonElement response) => state.Complete(requestId, response);

        public void CommandOutput(string requestId, string? label, int kind, string text) { }

        public void SyncCommand(JsonElement notification) { }

        public void ReportQueueStatus(int total, Dictionary<int, int> byWorkspace) => state.QueueStatus.TrySetResult(true);

        public void GitChangesSnapshotUpdated(JsonElement notification)
        {
            if (notification.GetProperty("repositoryId").GetInt32() == CountedId
                && notification.GetProperty("snapshot").GetProperty("insertions").ValueKind == JsonValueKind.Number)
            {
                state.Snapshot.TrySetResult(notification.Clone());
            }
        }

        public void GitChangesScanFailed(JsonElement notification) => state.ScanFailed.TrySetResult(notification.Clone());
    }
}
