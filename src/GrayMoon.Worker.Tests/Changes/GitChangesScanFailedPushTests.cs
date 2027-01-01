using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Hub;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// What the App hears about a repository that cannot be read: a real repository, the command of the App, the scan and the publisher over a real
/// hub connection with the JSON of the Worker.
/// </summary>
public sealed class GitChangesScanFailedPushTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_read_that_fails_is_pushed_with_its_ids_and_the_next_good_one_is_newer()
    {
        await using var rig = await Rig.StartAsync();
        GitScenarios.CommittedRepository(rig.PathOf("repo"));
        var head = Path.Combine(rig.PathOf("repo"), ".git", "HEAD");
        var branch = File.ReadAllText(head);
        Assert.True((await rig.ReadAsync("repo")).Success);
        var good = await rig.Heard.NextAsync(WorkerHubMethods.GitChangesSnapshotUpdated);

        File.WriteAllText(head, "broken");
        var answer = await rig.ReadAsync("repo");
        Assert.False(answer.Success);

        var failed = await rig.Heard.NextAsync(WorkerHubMethods.GitChangesScanFailed);
        Assert.Equal((1, 2, rig.PathOf("repo")), (failed.GetProperty("workspaceId").GetInt32(), failed.GetProperty("repositoryId").GetInt32(), failed.GetProperty("repositoryPath").GetString()));
        Assert.Equal((answer.ErrorCode, answer.ErrorMessage), (failed.GetProperty("errorCode").GetString(), failed.GetProperty("errorMessage").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(answer.ErrorCode));
        var version = failed.GetProperty("version").GetInt64();
        Assert.True(version > good.GetProperty("snapshot").GetProperty("version").GetInt64());

        File.WriteAllText(head, branch);
        Assert.True((await rig.ReadAsync("repo")).Success);
        var next = await rig.Heard.NextAsync(WorkerHubMethods.GitChangesSnapshotUpdated);
        Assert.True(next.GetProperty("snapshot").GetProperty("version").GetInt64() > version);
    }

    [Fact]
    public async Task A_folder_that_is_not_there_is_pushed_as_a_failed_read_and_is_not_watched()
    {
        await using var rig = await Rig.StartAsync();

        var answer = await rig.ReadAsync("gone");

        Assert.Equal((false, GitChangesScanErrorCodes.RepositoryNotFound), (answer.Success, answer.ErrorCode));
        var failed = await rig.Heard.NextAsync(WorkerHubMethods.GitChangesScanFailed);
        Assert.Equal((GitChangesScanErrorCodes.RepositoryNotFound, rig.PathOf("gone")), (failed.GetProperty("errorCode").GetString(), failed.GetProperty("repositoryPath").GetString()));
        Assert.True(failed.GetProperty("version").GetInt64() > 0);
        Assert.Equal(0, rig.Watchers.ActiveWatcherCount);
    }

    /// <summary>The folder is deleted before its removal is over. A read in between is refused, as one before the delete is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_under_removal_is_no_failed_read(bool isDeleted)
    {
        await using var rig = await Rig.StartAsync();
        if (!isDeleted)
            GitScenarios.CommittedRepository(rig.PathOf("repo"));
        var failures = 0;
        rig.Coordinator.ScanFailed += _ => failures++;
        using var claim = await rig.Access.AcquireExclusiveAsync([rig.PathOf("repo")], CancellationToken.None);

        var answer = await rig.ReadAsync("repo");

        Assert.Equal((false, "PathUnderRemoval", 0), (answer.Success, answer.ErrorCode, failures));
    }

    /// <summary>What the Worker sent, by method, in the order it came.</summary>
    public sealed class Messages
    {
        private readonly Dictionary<string, System.Threading.Channels.Channel<JsonElement>> _byMethod = new()
        {
            [WorkerHubMethods.GitChangesSnapshotUpdated] = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>(),
            [WorkerHubMethods.GitChangesScanFailed] = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>(),
        };

        public void Add(string method, JsonElement message) => _byMethod[method].Writer.TryWrite(message.Clone());

        public async Task<JsonElement> NextAsync(string method) => await _byMethod[method].Reader.ReadAsync().AsTask().WaitAsync(Soon);
    }

    public sealed class AppHub(Messages heard) : Microsoft.AspNetCore.SignalR.Hub
    {
        public void GitChangesSnapshotUpdated(JsonElement notification) => heard.Add(WorkerHubMethods.GitChangesSnapshotUpdated, notification);

        public void GitChangesScanFailed(JsonElement notification) => heard.Add(WorkerHubMethods.GitChangesScanFailed, notification);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _root = TestDirectory.Create("scan-failed");
        private WebApplication _app = null!;
        private HubConnection _connection = null!;
        private GitChangesSnapshotPublisher _publisher = null!;
        private GetGitChangeStatusCommand _command = null!;

        public Messages Heard { get; } = new();
        public RepositoryAccess Access { get; private set; } = null!;
        public GitStatusRefreshCoordinator Coordinator { get; private set; } = null!;
        public GitRepositoryWatcherManager Watchers { get; private set; } = null!;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddSignalR();
            builder.Services.AddSingleton(rig.Heard);
            rig._app = builder.Build();
            rig._app.MapHub<AppHub>("/hub/worker");
            await rig._app.StartAsync();
            rig._connection = new HubConnectionBuilder().WithUrl($"{rig._app.Urls.First()}/hub/worker")
                .AddJsonProtocol(options => WorkerJsonOptions.ConfigureHubPayload(options.PayloadSerializerOptions)).Build();
            await rig._connection.StartAsync();

            var services = new WorktreeTestServices();
            rig.Access = services.Access;
            var git = new GitCliRepositoryGitChangesService(
                services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: services.Access);
            // No event starts a scan: each one is asked for.
            var options = Options.Create(new GitChangesOptions { WatcherDebounceMilliseconds = 600_000 });
            var cache = new GitChangesSnapshotCache();
            var registry = new GitChangesRepositoryRegistry();
            rig.Coordinator = new GitStatusRefreshCoordinator(git, cache, options, NullLogger<GitStatusRefreshCoordinator>.Instance);
            rig.Watchers = new GitRepositoryWatcherManager(
                rig.Coordinator, cache, registry, options, NullLoggerFactory.Instance, NullLogger<GitRepositoryWatcherManager>.Instance, services.Access);
            rig._publisher = new GitChangesSnapshotPublisher(
                rig.Coordinator, registry, new HubConnectionProvider { Connection = rig._connection }, NullLogger<GitChangesSnapshotPublisher>.Instance);
            rig._command = new GetGitChangeStatusCommand(rig.Coordinator, registry, rig.Watchers, NullLogger<GetGitChangeStatusCommand>.Instance);
            return rig;
        }

        public string PathOf(string repository) => Path.Combine(_root, "ws", repository);

        public Task<GetGitChangeStatusResponse> ReadAsync(string repository) => _command.ExecuteAsync(new GetGitChangeStatusRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "ws", RepositoryName = repository, WorkspaceId = 1, RepositoryId = 2,
        });

        public async ValueTask DisposeAsync()
        {
            _publisher.Dispose();
            Watchers.Dispose();
            Coordinator.Dispose();
            await _connection.DisposeAsync();
            await _app.DisposeAsync();
            TestDirectory.Delete(_root);
        }
    }
}
