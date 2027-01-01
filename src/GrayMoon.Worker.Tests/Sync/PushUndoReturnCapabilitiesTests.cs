using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Sync;

/// <summary>
/// Return-to-default, undo-push and push refresh a repository after the git work is done. That refresh
/// honours the request's capabilities: a workspace that does not version launches no GitVersion, one that
/// does not discover .NET projects scans no project file, and a skipped step reports itself as not probed.
/// Real git against a local origin.
/// </summary>
[Trait("Category", "Slow")]
public sealed class PushUndoReturnCapabilitiesTests : IDisposable
{
    private static readonly RepositoryOperationCapabilities BasicWithoutVersioning
        = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: false);

    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-push-caps-").FullName;
    private readonly GitService _git;
    private GitCliRepositoryReader _reader = null!;

    public PushUndoReturnCapabilitiesTests()
    {
        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
        var runner = new GitProcessRunner(commandLine, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        _reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        _git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, _reader, new LibGit2SharpGitIgnoreService());
    }

    public void Dispose()
    {
        var root = OperatingSystem.IsWindows() ? @"\\?\" + _root : _root;
        try
        {
            // Git writes its object files read-only, which blocks the delete.
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
        catch { /* best-effort */ }
    }

    [Fact]
    public async Task Return_to_default_for_basic_without_versioning_launches_no_gitversion_and_scans_no_projects()
    {
        await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();

        var response = await ReturnToDefaultAsync(projectScanner, versionProviders, BasicWithoutVersioning);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("main", response.CurrentBranch);
        Assert.Equal(0, versionProviders.VersionCalls);
        Assert.Equal(0, projectScanner.FindCalls);
        Assert.NotNull(response.State);
        Assert.False(response.State!.GitVersionProbed);
        Assert.False(response.State.ProjectsProbed);
        Assert.True(response.State.IdentityProbed);
    }

    [Fact]
    public async Task Return_to_default_for_dotnet_without_versioning_still_scans_projects()
    {
        await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();

        var response = await ReturnToDefaultAsync(
            projectScanner,
            versionProviders,
            RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: true));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal(0, versionProviders.VersionCalls);
        Assert.Equal(1, projectScanner.FindCalls);
        Assert.True(response.State!.ProjectsProbed);
    }

    [FactIfGitVersion]
    public async Task Return_to_default_with_unstated_capabilities_keeps_the_full_refresh()
    {
        await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();

        var response = await ReturnToDefaultAsync(projectScanner, versionProviders, capabilities: null);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal(1, versionProviders.VersionCalls);
        Assert.Equal(1, projectScanner.FindCalls);
        Assert.True(response.State!.GitVersionProbed);
    }

    [Fact]
    public async Task Undo_push_refresh_for_basic_without_versioning_launches_no_gitversion()
    {
        var repoPath = await CloneOnFeatureBranchAsync();
        var (_, versionProviders) = NewDoubles();
        var command = new UndoPushCommand(_git, _reader, versionProviders, new DisconnectedHubProvider(), NullLogger<UndoPushCommand>.Instance);

        var notification = await command.BuildPostResetNotificationAsync(
            new UndoPushRequest { WorkspaceId = 1, RepositoryId = 2, Capabilities = BasicWithoutVersioning },
            repoPath,
            "feature/x");

        Assert.Equal(0, versionProviders.VersionCalls);
        Assert.Equal("-", notification.Version);
        Assert.Equal("feature/x", notification.Branch);
        Assert.False(notification.State!.GitVersionProbed);
        Assert.Null(notification.State.GitVersion);
    }

    /// <summary>
    /// A discarding undo puts the project files of the remote commit back and no git hook reports a reset, so the
    /// App kept the projects and package references of the undone commits until the next Sync.
    /// </summary>
    [Theory]
    [InlineData(false, true, 1)]
    // Keep changes: the files are as they were, the stored projects are still right.
    [InlineData(true, true, 0)]
    // A Workspace that does not discover projects has none to refresh.
    [InlineData(false, false, 0)]
    public async Task Undo_push_refresh_scans_projects_only_after_a_discarding_undo_in_a_workspace_that_discovers_them(
        bool keepChanges, bool discoverProjects, int expectedScans)
    {
        var repoPath = await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();
        var command = new UndoPushCommand(_git, _reader, versionProviders, new DisconnectedHubProvider(), NullLogger<UndoPushCommand>.Instance, projectScanner);

        var notification = await command.BuildPostResetNotificationAsync(
            new UndoPushRequest
            {
                WorkspaceId = 1,
                RepositoryId = 2,
                KeepChanges = keepChanges,
                Capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: discoverProjects),
            },
            repoPath,
            "feature/x");

        Assert.Equal(expectedScans, projectScanner.FindCalls);
        Assert.Equal(expectedScans == 1, notification.State!.ProjectsProbed);
        Assert.Equal(expectedScans == 1, notification.State.Projects is not null);
        Assert.Equal(expectedScans == 1, notification.Projects is not null);
        Assert.True(notification.State.IdentityProbed);
    }

    [Fact]
    public async Task Push_refresh_for_basic_without_versioning_launches_no_gitversion_and_scans_no_projects()
    {
        var repoPath = await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();

        var notification = await NewPushCommand(projectScanner, versionProviders).BuildPostOperationNotificationAsync(
            new PushRepositoryRequest { WorkspaceId = 1, RepositoryId = 2, Capabilities = BasicWithoutVersioning },
            repoPath,
            "feature/x",
            versionOnly: false);

        Assert.Equal(0, versionProviders.VersionCalls);
        Assert.Equal(0, projectScanner.FindCalls);
        Assert.Equal("-", notification.Version);
        Assert.Null(notification.Projects);
        Assert.False(notification.State!.GitVersionProbed);
        Assert.False(notification.State.ProjectsProbed);
        Assert.True(notification.State.CommitCountsProbed);
    }

    [Fact]
    public async Task Push_refresh_for_dotnet_without_versioning_still_scans_projects()
    {
        var repoPath = await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();

        var notification = await NewPushCommand(projectScanner, versionProviders).BuildPostOperationNotificationAsync(
            new PushRepositoryRequest
            {
                WorkspaceId = 1,
                RepositoryId = 2,
                Capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: true),
            },
            repoPath,
            "feature/x",
            versionOnly: true);

        Assert.Equal(0, versionProviders.VersionCalls);
        Assert.Equal(1, projectScanner.FindCalls);
        Assert.NotNull(notification.Projects);
        Assert.True(notification.State!.ProjectsProbed);
        Assert.False(notification.State.GitVersionProbed);
    }

    [Fact]
    public async Task Push_refresh_with_failed_project_discovery_reports_projects_unprobed_without_failing()
    {
        var repoPath = await CloneOnFeatureBranchAsync();
        var scanner = new CountingCsProjFileService(failWith: new ProjectDiscoveryException(repoPath, "boom"));

        var notification = await NewPushCommand(scanner, CapabilityTestDoubles.RealFactory(_git)).BuildPostOperationNotificationAsync(
            new PushRepositoryRequest
            {
                WorkspaceId = 1,
                RepositoryId = 2,
                Capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: true),
            },
            repoPath,
            "feature/x",
            versionOnly: true);

        Assert.Equal(1, scanner.FindCalls);
        Assert.Null(notification.Projects);
        Assert.False(notification.State!.ProjectsProbed);
    }

    /// <summary>
    /// The scan after a push used to be started and left behind: the command returned, its pool slot was free and
    /// its cancellation no longer reached the scan. It now runs before the command returns.
    /// </summary>
    [Fact]
    public async Task Push_holds_its_job_until_the_post_push_sync_is_done()
    {
        await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();
        var sync = new HeldSync();
        var command = new PushRepositoryCommand(
            _git, _reader, projectScanner, versionProviders, new GitRemoteIntegrateService(_git, _reader),
            new DisconnectedHubProvider(), NullLogger<PushRepositoryCommand>.Instance)
        {
            SendSyncOverride = sync.SendAsync,
        };

        var run = command.ExecuteAsync(PushRequest());
        await sync.Started.WaitAsync(TimeSpan.FromSeconds(60));
        await Task.WhenAny(run, Task.Delay(500));
        Assert.False(run.IsCompleted, "the push returned while its scan was still running");

        sync.Release();
        var response = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(response.Success, response.ErrorMessage);
    }

    [Fact]
    public async Task Cancelling_the_push_job_ends_its_post_push_sync_and_keeps_the_push_result()
    {
        await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();
        var sync = new HeldSync();
        using var job = new CancellationTokenSource();
        var command = new PushRepositoryCommand(
            _git, _reader, projectScanner, versionProviders, new GitRemoteIntegrateService(_git, _reader),
            new DisconnectedHubProvider(), NullLogger<PushRepositoryCommand>.Instance)
        {
            SendSyncOverride = sync.SendAsync,
        };

        var run = command.ExecuteAsync(PushRequest(), job.Token);
        await sync.Started.WaitAsync(TimeSpan.FromSeconds(60));
        await job.CancelAsync();
        var response = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(sync.Cancelled, "the job's cancellation did not reach the scan");
        Assert.True(response.Success, response.ErrorMessage);
    }

    [Fact]
    public async Task Undo_push_holds_its_job_until_the_post_reset_sync_is_done()
    {
        await CloneOnFeatureBranchAsync();
        var (projectScanner, versionProviders) = NewDoubles();
        var pushed = await NewPushCommand(projectScanner, versionProviders).ExecuteAsync(PushRequest());
        Assert.True(pushed.Success, pushed.ErrorMessage);
        var sync = new HeldSync();
        var command = new UndoPushCommand(_git, _reader, versionProviders, new DisconnectedHubProvider(), NullLogger<UndoPushCommand>.Instance)
        {
            SendSyncOverride = sync.SendAsync,
        };

        var run = command.ExecuteAsync(new UndoPushRequest
        {
            WorkspaceRoot = _root,
            WorkspaceName = "ws",
            RepositoryName = "repo",
            WorkspaceId = 1,
            RepositoryId = 2,
            BranchName = "feature/x",
            KeepChanges = true,
            Capabilities = BasicWithoutVersioning,
        });
        await sync.Started.WaitAsync(TimeSpan.FromSeconds(60));
        await Task.WhenAny(run, Task.Delay(500));
        Assert.False(run.IsCompleted, "the undo returned while its scan was still running");

        sync.Release();
        var response = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(response.Success, response.ErrorMessage);
    }

    private PushRepositoryRequest PushRequest() => new()
    {
        WorkspaceRoot = _root,
        WorkspaceName = "ws",
        RepositoryName = "repo",
        WorkspaceId = 1,
        RepositoryId = 2,
        BranchName = "feature/x",
        Capabilities = BasicWithoutVersioning,
    };

    /// <summary>Stands in for the hub send: reports that the sync was reached, then waits to be released or cancelled.</summary>
    private sealed class HeldSync
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public bool Cancelled { get; private set; }

        public void Release() => _release.TrySetResult();

        public async Task SendAsync(GrayMoon.Abstractions.Notifications.RepositorySyncNotification notification, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }
    }

    private (CountingCsProjFileService ProjectScanner, CountingVersionProviderFactory VersionProviders) NewDoubles()
        => (new CountingCsProjFileService(), CapabilityTestDoubles.RealFactory(_git));

    private PushRepositoryCommand NewPushCommand(CountingCsProjFileService projectScanner, CountingVersionProviderFactory versionProviders)
        => new(_git, _reader, projectScanner, versionProviders, new GitRemoteIntegrateService(_git, _reader), new DisconnectedHubProvider(), NullLogger<PushRepositoryCommand>.Instance);

    private Task<Jobs.Response.ReturnToDefaultBranchResponse> ReturnToDefaultAsync(
        CountingCsProjFileService projectScanner,
        CountingVersionProviderFactory versionProviders,
        RepositoryOperationCapabilities? capabilities)
    {
        var probe = new RepositoryStateProbe(_reader, projectScanner, versionProviders);
        var command = new ReturnToDefaultBranchCommand(_git, _reader, probe, NullLogger<ReturnToDefaultBranchCommand>.Instance);
        return command.ExecuteAsync(new ReturnToDefaultBranchRequest
        {
            WorkspaceRoot = _root,
            WorkspaceName = "ws",
            RepositoryName = "repo",
            CurrentBranchName = "feature/x",
            ForceDeleteLocalBranch = true,
            Capabilities = capabilities,
        });
    }

    /// <summary>A clone of an origin whose main has one commit, checked out on a local feature branch.</summary>
    private Task<string> CloneOnFeatureBranchAsync()
    {
        GitTemplateCache.CopyTo("feature-branch-clone", _root, template =>
        {
            var seed = Path.Combine(template, "seed");
            Directory.CreateDirectory(seed);
            GitConfigTestSupport.Git(seed, "init -b main");
            GitConfigTestSupport.Git(seed, "config user.email test@example.com");
            GitConfigTestSupport.Git(seed, "config user.name Test");
            File.WriteAllText(Path.Combine(seed, "README.md"), "hello\n");
            GitConfigTestSupport.Git(seed, "add -A");
            GitConfigTestSupport.Git(seed, "commit -m init");

            var origin = Path.Combine(template, "origin.git");
            GitConfigTestSupport.Git(template, $"clone --bare \"{seed}\" \"{origin}\"");

            var workspace = Path.Combine(template, "ws");
            Directory.CreateDirectory(workspace);
            GitConfigTestSupport.Git(workspace, $"clone \"{origin}\" repo");

            var repoPath = Path.Combine(workspace, "repo");
            GitConfigTestSupport.Git(repoPath, "config user.email test@example.com");
            GitConfigTestSupport.Git(repoPath, "config user.name Test");
            GitConfigTestSupport.Git(repoPath, "checkout -b feature/x");
        });

        return Task.FromResult(Path.Combine(_root, "ws", "repo"));
    }

    private static async Task RunGitAsync(string workingDirectory, string args)
    {
        var (exit, _, stderr) = await GitVersionParityTests.RunProcessAsync("git", args, workingDirectory);
        if (exit != 0)
            throw new InvalidOperationException($"git {args} failed: {stderr}");
    }
}
