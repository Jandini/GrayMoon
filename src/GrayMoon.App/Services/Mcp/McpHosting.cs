using GrayMoon.App.Services.Mcp.Tools;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Registers and maps the GrayMoon MCP server. Mapped only in Desktop mode (App bound to loopback), behind
/// <see cref="McpAccessMiddleware"/>; the installation switch decides at request time whether it answers at all.
/// </summary>
/// <summary>Registered only with the SDK server (Desktop mode): its presence says this App serves the MCP endpoint.</summary>
public sealed class McpEndpointRegistration;

public static class McpHosting
{
    public const string Path = "/mcp";

    /// <summary>The oldest protocol revision GrayMoon serves (Codex speaks it; compatibility matrix).</summary>
    public const string ProtocolFloor = "2025-06-18";

    public static IServiceCollection AddGrayMoonMcpCore(this IServiceCollection services)
    {
        services.AddSingleton<McpAccessState>();
        services.AddSingleton<McpGrantStore>();
        services.AddSingleton(new McpApprovalWait());
        services.AddSingleton(new McpCiWait());
        services.AddSingleton<McpCiWaits>();
        // Per circuit: asks GrayMoon Desktop about the user-level GrayMoon skills (Settings).
        services.AddScoped<GrayMoon.App.Services.AgentSkills.DesktopAgentIntegrationClient>();

        // Per circuit: the Agents page's and navigation item's view of AI work and the person's controls.
        services.AddScoped<GrayMoon.App.Components.AiOperations.AiOperationsControls>();
        services.AddScoped<GrayMoon.App.Components.AiOperations.ClosedAgentDecisionCards>();
        // Desktop: one Windows notification per new request that waits for a person (the hub reports the connection).
        services.AddSingleton<GrayMoon.App.Services.Operations.AgentDecisionDesktopNotifier>();
        services.AddHostedService(static provider => provider.GetRequiredService<GrayMoon.App.Services.Operations.AgentDecisionDesktopNotifier>());
        services.AddSingleton<McpFailedAttemptLimiter>();
        services.AddScoped<McpWorkspaceAccess>();
        services.AddScoped<McpPathContexts>();
        services.AddScoped<IMcpSwitchFile, McpSwitchFile>();

        services.AddScoped<McpContextReads>();
        services.AddScoped<McpPullRequestPlans>();
        services.AddScoped<McpPullRequestOpener>();
        // The wrap of a merge run opens pull requests as gm_pull_request_create does; it is reached only from MCP.
        services.AddScoped<GrayMoon.App.Services.Merging.IMergeWrapSteps, GrayMoon.App.Services.Merging.MergeWrapSteps>();
        services.AddScoped<McpLocalScan>();
        services.AddScoped<McpWorkspaceSetup>();
        services.AddScoped<DesktopMcpTokenClient>();
        services.AddScoped<IMcpDesktop>(static provider => provider.GetRequiredService<DesktopMcpTokenClient>());
        services.AddScoped<GrayMoon.App.Components.AiOperations.McpClientConnector>();
        // What the tools are made of: the views of gm_workspace_status, the modes of gm_publish, the single merge of gm_merge.
        services.AddScoped<McpWorkspaceListView>();
        services.AddScoped<McpFilesView>();
        services.AddScoped<McpEvidenceView>();
        services.AddScoped<McpDependenciesView>();
        services.AddScoped<McpUpdateAndPush>();
        services.AddScoped<McpDependencyUpdate>();
        services.AddScoped<McpPush>();
        services.AddScoped<McpSinglePullRequestMerge>();
        // The catalog order is the registration order, and it is fixed: the order of the work.
        services.AddScoped<IMcpTool, WorkspaceStatusTool>();
        services.AddScoped<IMcpTool, WorkspaceRefreshTool>();
        services.AddScoped<IMcpTool, WorkspacePrepareTool>();
        services.AddScoped<IMcpTool, ChangesCommitTool>();
        services.AddScoped<IMcpTool, PublishTool>();
        services.AddScoped<IMcpTool, PullRequestCreateTool>();
        services.AddScoped<IMcpTool, CiTool>();
        services.AddScoped<IMcpTool, MergeTool>();
        services.AddScoped<IMcpTool, ReturnToDefaultTool>();
        services.AddScoped<IMcpTool, FeatureCreateTool>();
        services.AddScoped<IMcpTool, OperationTool>();
        services.AddScoped<IMcpTool, AuthorizationTool>();
        services.AddSingleton<McpEffectiveAccess>();
        services.AddSingleton<McpOperations>();
        return services;
    }

    /// <summary>Adds the SDK server. Called only in Desktop mode, where the endpoint is mapped.</summary>
    public static IServiceCollection AddGrayMoonMcpServer(this IServiceCollection services, string version)
    {
        services.AddSingleton<McpEndpointRegistration>();
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = McpClients.ServerName, Title = "GrayMoon", Version = version, Icons = McpServerIcons.All };
                // MCP first: the guidance travels with the server, so it reaches a client that has no GrayMoon skill.
                options.ServerInstructions = McpServerInstructions.Text;
                options.Capabilities = new ServerCapabilities { Tools = new ToolsCapability { ListChanged = false } };
                options.ScopeRequests = true;
            })
            .WithHttpTransport(options =>
            {
                // Legacy SSE (/sse, /message) is off by default in this SDK; McpEndpointTests pins that it stays off.
                options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
            })
            .WithMessageFilters(filters => filters.AddOutgoingFilter(McpWireFilters.Outgoing))
            .WithListToolsHandler(McpToolCatalog.ListToolsAsync)
            .WithCallToolHandler(McpToolCatalog.CallToolAsync);
        return services;
    }

    public static WebApplication MapGrayMoonMcp(this WebApplication app)
    {
        app.MapMcp(Path);
        return app;
    }

    /// <summary>
    /// True when the <c>MCP-Protocol-Version</c> header names a revision older than <see cref="ProtocolFloor"/>.
    /// Revisions are ISO dates, so an ordinal comparison orders them. A missing header (initialize) passes.
    /// </summary>
    public static bool IsBelowProtocolFloor(string? headerValue) =>
        !string.IsNullOrEmpty(headerValue) && string.CompareOrdinal(headerValue.Trim(), ProtocolFloor) < 0;
}
