using System.Net;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Security;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// A real Kestrel server on 127.0.0.1 with an ephemeral port, carrying the same MCP pipeline as Desktop mode
/// (<see cref="RequestSecurityMiddleware"/>, <see cref="McpAccessMiddleware"/>, the SDK endpoint) over a private
/// in-memory SQLite database. The clock is a <see cref="ManualClock"/>. Tests connect with the SDK's own client or
/// with a plain <see cref="HttpClient"/>.
/// </summary>
internal sealed class McpTestServer : IAsyncDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly WebApplication _app;

    private McpTestServer(SqliteConnection keepAlive, WebApplication app, Uri endpoint, ManualClock clock)
    {
        _keepAlive = keepAlive;
        _app = app;
        Endpoint = endpoint;
        Clock = clock;
    }

    public Uri Endpoint { get; }
    public ManualClock Clock { get; }
    public FakeWorkerBridge Worker { get; private init; } = null!;
    public FakeGitChangesScanner Scanner { get; private init; } = null!;

    /// <summary>The folder of each context, as the path resolver answers it; a context not listed cannot be resolved.</summary>
    public FakeContextFolders Folders { get; private init; } = null!;

    /// <summary>What each Workspace's graymoon.json says; a Workspace not listed has a file without the switch.</summary>
    public FakeMcpSwitchFile Switches { get; private init; } = null!;
    public IServiceProvider Services => _app.Services;
    public McpGrantStore Grants => Services.GetRequiredService<McpGrantStore>();
    public McpAccessState Access => Services.GetRequiredService<McpAccessState>();

    public static async Task<McpTestServer> StartAsync(Action<IServiceCollection>? configure = null, bool enabled = true)
    {
        var connectionString = $"Data Source=mcp-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        TestDatabaseSchema.CopyInto(keepAlive);

        var clock = new ManualClock();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite(connectionString));
        builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        builder.Services.AddScoped<AppSettingRepository>();
        builder.Services.AddScoped<IWorkspaceFeatureContextResolver, WorkspaceFeatureContextResolver>();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddOptions<SecurityOptions>();
        var worker = new FakeWorkerBridge();
        builder.Services.AddSingleton<IWorkerBridge>(worker);
        var scanner = new FakeGitChangesScanner();
        builder.Services.AddSingleton<GrayMoon.App.Services.GitChanges.IGitChangesWorkspaceScanner>(scanner);
        builder.Services.AddSingleton<IWorkspaceCapabilitiesResolver, WorkspaceCapabilitiesResolver>();
        builder.Services.AddSingleton<GrayMoon.Application.Repositories.Policy.IWorkspaceRepositoryOperationPolicy, GrayMoon.App.Services.Policy.WorkspaceRepositoryOperationPolicyService>();
        builder.Services.AddScoped<WorkspaceFileVersionConfigRepository>();
        builder.Services.AddScoped<WorkspaceRepositoryCustomDependencyRepository>();
        builder.Services.AddScoped<WorkspaceProjectRepository>();
        builder.Services.AddScoped<GrayMoon.App.Services.Queries.IWorkspaceRepositoryLinkListQueryService, GrayMoon.App.Services.Queries.WorkspaceRepositoryLinkListQueryService>();
        builder.Services.AddScoped<RepositoryBranchWriter>();
        // Without the pull request service, which needs the whole GitHub client: only a stored snapshot asks for it, and no tool here stores one.
        builder.Services.AddScoped(sp => new WorkspaceRepositoryStateWriter(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<RepositoryBranchWriter>(), sp.GetRequiredService<WorkspaceProjectRepository>(), null!,
            sp.GetRequiredService<IWorkspaceFeatureContextResolver>(), sp.GetRequiredService<IWorkspaceCapabilitiesResolver>(),
            sp.GetRequiredService<ILogger<WorkspaceRepositoryStateWriter>>()));
        builder.Services.AddSingleton<GrayMoon.App.Services.Jobs.WorkspaceOperationRunner>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Operations.OperationJournal>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Operations.OperationHoldStore>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Operations.OperationApprovalStore>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Operations.MergeAuthorizationStore>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Operations.WorkAuthorizationStore>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Operations.RemovedContextApprovals>();
        builder.Services.AddSingleton<GrayMoon.App.Services.Jobs.OperationCoordinator>();
        builder.Services.AddSingleton<GrayMoon.Application.Features.IWorkspaceOperationLock>(sp => sp.GetRequiredService<GrayMoon.App.Services.Jobs.OperationCoordinator>());
        // The MCP core announces requests to GrayMoon.Desktop through its hub.
        builder.Services.AddSignalR();
        builder.Services.AddGrayMoonMcpCore();
        builder.Services.AddGrayMoonMcpServer("0.0.0-test");
        builder.Services.AddSingleton<GrayMoon.App.Services.Ci.IWorkspaceCiProviderResolver>(new FakeCi { IsEnabled = false });
        var folders = new FakeContextFolders();
        builder.Services.AddSingleton<GrayMoon.Application.Features.IWorkspaceContextPathResolver>(folders);
        var switches = new FakeMcpSwitchFile();
        builder.Services.AddSingleton<GrayMoon.App.Services.Mcp.IMcpSwitchFile>(switches);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseMiddleware<RequestSecurityMiddleware>();
        app.UseMiddleware<McpAccessMiddleware>();
        app.MapGrayMoonMcp();
        await app.StartAsync();

        app.Services.GetRequiredService<McpAccessState>().SetForTest(enabled);
        switches.Services = app.Services;
        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new McpTestServer(keepAlive, app, new Uri(address.Replace("[::1]", "127.0.0.1") + McpHosting.Path), clock)
        {
            Worker = worker,
            Scanner = scanner,
            Folders = folders,
            Switches = switches,
        };
    }

    public async Task<AppDbContext> CreateDbAsync() =>
        await Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

    /// <summary>Adds a Workspace with its special context; <paramref name="mcpEnabled"/> is its agent switch.</summary>
    public async Task<(int WorkspaceId, int ContextId)> AddWorkspaceAsync(string name, bool mcpEnabled = true, int repositories = 0)
    {
        await using var db = await CreateDbAsync();
        var workspace = new Workspace { Name = name, RootPath = $@"C:\example\{name}", McpEnabled = mcpEnabled };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
        db.WorkspaceFeatureContexts.Add(context);
        if (repositories > 0)
        {
            var connector = await db.Connectors.FirstOrDefaultAsync() ?? db.Connectors.Add(new Connector
            {
                ConnectorName = "example",
                ConnectorType = ConnectorType.GitHub,
                ApiBaseUrl = "https://api.github.com",
                IsActive = true,
            }).Entity;
            await db.SaveChangesAsync();
            for (var i = 0; i < repositories; i++)
            {
                var repository = new Repository
                {
                    ConnectorId = connector.ConnectorId,
                    RepositoryName = $"{name}-repo{i}",
                    OrgName = "example-org",
                    Visibility = "Public",
                    CloneUrl = $"https://github.com/example-org/{name}-repo{i}.git",
                };
                db.Repositories.Add(repository);
                await db.SaveChangesAsync();
                db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = workspace.WorkspaceId, RepositoryId = repository.RepositoryId, DefaultBranchName = "main" });
            }
        }

        await db.SaveChangesAsync();
        return (workspace.WorkspaceId, context.WorkspaceFeatureContextId);
    }

    public async Task<string> GrantAsync(string clientId = "claude", McpCapabilities capabilities = McpCapabilities.Default) =>
        (await Grants.CreateAsync(clientId, capabilities)).Token;

    public async Task<McpClient> ConnectAsync(string token, string clientName = "graymoon-tests", string? protocolVersion = null)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = Endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        });
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = clientName, Version = "1.0" },
            ProtocolVersion = protocolVersion,
        });
    }

    /// <summary>Returns once a tool call is in its long wait: the manual clock then holds the timer of its next progress message.</summary>
    public async Task UntilCallWaitsAsync(Task call)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!(Clock.NextTimerDelay <= McpCallWait.ProgressInterval))
        {
            Assert.False(call.IsCompleted, "The call answered without a long wait.");
            await Task.Delay(5, deadline.Token);
        }
    }

    /// <summary>The answer of a call that waits for a decision nobody makes: time passes until the limit of the call.</summary>
    public async Task<CallToolResult> AnswerAtLimitAsync(Task<CallToolResult> call)
    {
        await UntilCallWaitsAsync(call);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!call.IsCompleted)
        {
            if (Clock.NextTimerDelay <= McpCallWait.ProgressInterval)
                Clock.Advance(McpCallWait.ProgressInterval);
            await Task.Delay(20, deadline.Token);
        }

        return await call;
    }

    public HttpClient CreateHttpClient() => new() { BaseAddress = Endpoint };

    /// <summary>A raw JSON-RPC POST to the endpoint, as an agent client sends it.</summary>
    public static HttpRequestMessage JsonRpcPost(Uri endpoint, string? token, string method = "tools/list", string? origin = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = new { } }),
                System.Text.Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (origin is not null)
            request.Headers.TryAddWithoutValidation("Origin", origin);
        return request;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }
}

/// <summary>Reads a hand-built tool result: the status line and the JSON payload after it.</summary>
internal static class McpResultReader
{
    public static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    public static (string Status, JsonElement Payload) Read(CallToolResult result)
    {
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        var newline = text.IndexOf('\n');
        Assert.True(newline > 0, "A result has a status line and a JSON payload.");
        using var document = JsonDocument.Parse(text[(newline + 1)..]);
        return (text[..newline], document.RootElement.Clone());
    }
}

/// <summary>
/// The Git Changes scanner of the test server: records each local scan the change tools ask for and runs
/// <see cref="OnScan"/>, where a test stores what the Worker would have found. It never reaches a Worker.
/// </summary>
/// <summary>Context folders for the MCP path lookup: a context not listed throws, as an unresolvable Feature folder does.</summary>
internal sealed class FakeContextFolders : GrayMoon.Application.Features.IWorkspaceContextPathResolver
{
    public Dictionary<int, string> Roots { get; } = [];

    public Task<string> GetContextRootAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
        Roots.TryGetValue(contextId.Value, out var root)
            ? Task.FromResult(root)
            : throw new InvalidOperationException($"Context {contextId.Value} has no folder in this test.");

    public Task<string> GetRepositoryPathAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<GrayMoon.Application.Features.WorkerWorkspaceArgs> GetWorkerArgsAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

/// <summary>graymoon.json "mcp" per Workspace; reading true turns the stored copy on, as the real read does.</summary>
internal sealed class FakeMcpSwitchFile : GrayMoon.App.Services.Mcp.IMcpSwitchFile
{
    public Dictionary<int, bool?> Values { get; } = [];
    public IServiceProvider? Services { get; set; }

    public async Task<bool?> ReadAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var value = Values.TryGetValue(workspaceId, out var v) ? v : false;
        if (value is { } known && Services is not null)
        {
            await using var db = await Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
            await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).ExecuteUpdateAsync(u => u.SetProperty(w => w.McpEnabled, known), cancellationToken);
        }

        return value;
    }
}

internal sealed class FakeGitChangesScanner : GrayMoon.App.Services.GitChanges.IGitChangesWorkspaceScanner
{
    public List<(int ContextId, IReadOnlyCollection<int>? RepositoryIds)> Scans { get; } = [];

    public Func<int, IReadOnlyCollection<int>?, Task>? OnScan { get; set; }

    /// <summary>The repositories whose status cannot be read, with the Worker's error code.</summary>
    public Dictionary<int, string> Unreadable { get; } = [];

    public GrayMoon.App.Services.GitChanges.GitChangesScanOutcome Outcome { get; set; } =
        GrayMoon.App.Services.GitChanges.GitChangesScanOutcome.Scanned;

    public Task<GrayMoon.App.Services.GitChanges.GitChangesScanOutcome> ScanWorkspaceAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken,
        Action<GrayMoon.App.Services.GitChanges.GitChangesWorkspaceScanProgress>? onProgress = null, bool includeLineStats = false,
        int? repositoryId = null, bool persistImmediately = false) =>
        RunAsync(contextId, repositoryId is { } id ? [id] : null, onProgress);

    public Task<GrayMoon.App.Services.GitChanges.GitChangesScanOutcome> ScanRepositoriesAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken, bool persistImmediately = false,
        Action<GrayMoon.App.Services.GitChanges.GitChangesWorkspaceScanProgress>? onProgress = null) =>
        RunAsync(contextId, repositoryIds, onProgress);

    private async Task<GrayMoon.App.Services.GitChanges.GitChangesScanOutcome> RunAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds,
        Action<GrayMoon.App.Services.GitChanges.GitChangesWorkspaceScanProgress>? onProgress)
    {
        lock (Scans)
            Scans.Add((contextId.Value, repositoryIds));
        if (OnScan is { } onScan)
            await onScan(contextId.Value, repositoryIds);
        foreach (var (id, errorCode) in Unreadable)
        {
            if (repositoryIds?.Contains(id) != false)
                onProgress?.Invoke(new($"repo {id}", Success: false, Completed: 1, Total: 1) { RepositoryId = id, ErrorCode = errorCode });
        }

        return Outcome;
    }
}
