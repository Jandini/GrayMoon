using System.Reflection;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Common;
using GrayMoon.Common.Manifest;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Hub;
using GrayMoon.Worker.Queue;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.Ai;
using GrayMoon.Worker.Services.Documents;
using GrayMoon.Worker.Services.GitChanges;
using GrayMoon.Worker.Services.GitEvidence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Every command of the Worker behind the real <see cref="CommandDispatcher"/>, so a test sends what the App sends and
/// no service is called past its command. The processes go through <see cref="WorkerProcesses"/>, both decorators
/// included; what talks to the App is replaced, and there is no AI program.
/// </summary>
internal sealed class WorkerCommandHost : IDisposable
{
    private readonly ServiceProvider _services;

    /// <summary>The connector token of every repository, or null when GrayMoon has none.</summary>
    public string? Token { get; set; } = "not-a-real-token";

    public WorkerCommandHost(string? codeGraphExecutable = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddWorkerOptions(configuration);

        services.AddSingleton(Processes.Access);
        services.AddSingleton(Processes.CommandLine);
        services.AddSingleton(Processes.Bounded);

        services.AddSingleton<IHostApplicationLifetime, Lifetime>();
        services.AddSingleton<IHubConnectionProvider, DisconnectedHubProvider>();
        services.AddSingleton<IWorkerTokenProvider>(new LocalToken(this));
        services.AddSingleton<IWorkspaceCapabilityProvider>(new FakeWorkspaceCapabilityProvider(RepositoryOperationCapabilities.LegacyFullEnrichment));
        services.AddSingleton<IAiCliExecutableLocator, NoAiProgram>();
        services.AddSingleton(provider => new CodeGraphCli(
            provider.GetRequiredService<ICommandLineService>(), provider.GetRequiredService<IHostApplicationLifetime>(), NullLogger<CodeGraphCli>.Instance)
        {
            ExecutableResolver = () => codeGraphExecutable,
            ProcessKiller = (_, _, _) => Task.FromResult(true),
        });

        services.AddSingleton<TrackedJobQueue>();
        services.AddSingleton<IJobQueue>(provider => provider.GetRequiredService<TrackedJobQueue>());
        services.AddSingleton<IWorkerQueueTracker>(provider => provider.GetRequiredService<TrackedJobQueue>());
        services.AddSingleton<IWorktreeCreateHookDeferral, WorktreeCreateHookDeferral>();
        services.AddSingleton<IRepositoryConfigurationInitializer, RepositoryConfigurationInitializer>();
        services.AddSingleton<GitProcessRunner>();
        services.AddSingleton<IGitRepositoryReader, GitCliRepositoryReader>();
        services.AddSingleton<ILocalGitSnapshotReader, LibGit2SharpLocalGitSnapshotReader>();
        services.AddSingleton<IGitService, GitService>();
        services.AddSingleton<IGitWorktreeService, GitWorktreeService>();
        services.AddSingleton<FeatureFolderCleaner>();
        services.AddSingleton<GitRemoteIntegrateService>();
        services.AddSingleton<IGitIgnoreService, LibGit2SharpGitIgnoreService>();
        services.AddSingleton<IWorkspaceManifestFile, WorkspaceManifestFile>();
        services.AddSingleton<ICsProjFileParser, CsProjFileParser>();
        services.AddSingleton<ICsProjFileService, CsProjFileService>();
        services.AddSingleton<GitVersionResultCache>();
        services.AddSingleton<GitVersionRepositoryVersionProvider>();
        services.AddSingleton<NoRepositoryVersionProvider>();
        services.AddSingleton<IRepositoryVersionProviderFactory, RepositoryVersionProviderFactory>();
        services.AddSingleton<IRepositoryVersionProvider>(provider => provider.GetRequiredService<GitVersionRepositoryVersionProvider>());
        services.AddSingleton<IRepositoryStateProbe, RepositoryStateProbe>();
        services.AddSingleton<IWorkspaceFileSearchService, WorkspaceFileSearchService>();
        services.AddSingleton<IRepositoryGitChangesService, GitCliRepositoryGitChangesService>();
        services.AddSingleton<BranchRangeResolver>();
        services.AddSingleton<IGitRevisionReader, GitRevisionReader>();
        services.AddSingleton<CodeGraphSymbolReader>();
        services.AddSingleton<GitChangesSnapshotCache>();
        services.AddSingleton<GitChangesRepositoryRegistry>();
        services.AddSingleton<GitStatusRefreshCoordinator>();
        services.AddSingleton<IGitChangesRefreshSuppressor>(provider => provider.GetRequiredService<GitStatusRefreshCoordinator>());
        services.AddSingleton<GitRepositoryWatcherManager>();
        services.AddSingleton<IGitChangesMonitoring>(provider => provider.GetRequiredService<GitRepositoryWatcherManager>());
        services.AddSingleton<IDocumentFileSystem, DocumentFileSystem>();
        services.AddSingleton<DocumentDiscoveryService>();
        services.AddSingleton(provider => new DocumentCatalogCoordinator(
            provider.GetRequiredService<IRepositoryAccess>(), provider.GetRequiredService<DocumentDiscoveryService>(),
            TimeProvider.System, NullLogger<DocumentCatalogCoordinator>.Instance));
        services.AddSingleton<GitEvidenceCollector>();
        services.AddSingleton<AiCliRunner>();
        services.AddSingleton<ICommandDispatcher, CommandDispatcher>();

        foreach (var type in typeof(CommandDispatcher).Assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false }))
        {
            foreach (var handler in type.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommandHandler<,>)))
                services.AddSingleton(handler, type);
        }

        _services = services.BuildServiceProvider();
    }

    public WorkerProcesses Processes { get; } = new();

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    /// <summary>Runs <paramref name="command"/> the way a job of the App does.</summary>
    public Task<object?> RunAsync(string command, object request, CancellationToken cancellationToken = default) =>
        Get<ICommandDispatcher>().ExecuteAsync(command, request, cancellationToken);

    /// <summary>The names the dispatcher answers to.</summary>
    public IReadOnlyList<string> CommandNames()
    {
        var field = typeof(CommandDispatcher).GetField("_executors", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CommandDispatcher keeps its commands somewhere else now.");
        return [.. ((IReadOnlyDictionary<string, Func<object, CancellationToken, Task<object?>>>)field.GetValue(Get<ICommandDispatcher>())!).Keys];
    }

    public void Dispose()
    {
        _services.Dispose();
        Processes.Dispose();
    }

    private sealed class NoAiProgram : IAiCliExecutableLocator
    {
        public string? Find(IReadOnlyList<string> names) => null;
    }

    /// <summary>Commands that push ask for a token first. The remotes of the tests are folders, so nobody reads it.</summary>
    private sealed class LocalToken(WorkerCommandHost host) : IWorkerTokenProvider
    {
        public Task<string?> GetTokenForRepositoryAsync(int repositoryId, CancellationToken cancellationToken) => Task.FromResult(host.Token);

        public void InvalidateByConnectorId(int connectorId)
        {
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
