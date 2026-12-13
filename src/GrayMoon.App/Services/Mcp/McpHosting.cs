using GrayMoon.App.Services.Mcp.Tools;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Registers and maps the GrayMoon MCP server. Mapped only in Desktop mode (App bound to loopback), behind
/// <see cref="McpAccessMiddleware"/>; the installation switch decides at request time whether it answers at all.
/// </summary>
public static class McpHosting
{
    public const string Path = "/mcp";

    /// <summary>The oldest protocol revision GrayMoon serves (Codex speaks it; compatibility matrix).</summary>
    public const string ProtocolFloor = "2025-06-18";

    public static IServiceCollection AddGrayMoonMcpCore(this IServiceCollection services)
    {
        services.AddSingleton<McpAccessState>();
        services.AddSingleton<McpGrantStore>();
        // GrayMoon's own agent skills in the Workspace repository (plan 6.2).
        services.AddScoped<GrayMoon.App.Services.AgentSkills.WorkspaceAgentSkillsService>();

        // Per circuit: the AI Operations page's and navigation item's view of AI work and the person's controls.
        services.AddScoped<GrayMoon.App.Components.AiOperations.AiOperationsControls>();
        services.AddSingleton<McpFailedAttemptLimiter>();
        services.AddScoped<McpWorkspaceAccess>();

        // The catalog order is the registration order, and it is fixed.
        services.AddScoped<McpContextReads>();
        services.AddScoped<McpLocalScan>();
        services.AddScoped<McpWorkspaceSetup>();
        services.AddScoped<DesktopMcpTokenClient>();
        services.AddScoped<IMcpTool, WorkspaceListTool>();
        services.AddScoped<IMcpTool, WorkspaceGetTool>();
        services.AddScoped<IMcpTool, FeatureListTool>();
        services.AddScoped<IMcpTool, WorkspaceStatusTool>();
        services.AddScoped<IMcpTool, RepositoryDetailsTool>();
        services.AddScoped<IMcpTool, RepositorySearchTool>();
        services.AddScoped<IMcpTool, WorkspaceDependenciesTool>();
        services.AddScoped<IMcpTool, ChangesSummaryTool>();
        services.AddScoped<IMcpTool, ChangesDetailsTool>();
        services.AddScoped<IMcpTool, DocumentsSearchTool>();
        services.AddScoped<IMcpTool, DocumentsReadTool>();
        services.AddScoped<IMcpTool, PullRequestListTool>();
        services.AddScoped<IMcpTool, OperationStatusTool>();
        services.AddScoped<IMcpTool, OperationListTool>();
        services.AddScoped<IMcpTool, OperationDetailsTool>();
        services.AddScoped<IMcpTool, OperationCancelTool>();
        services.AddScoped<IMcpTool, ChangesStageTool>();
        services.AddScoped<IMcpTool, ChangesUnstageTool>();
        services.AddScoped<IMcpTool, ChangesCommitTool>();
        services.AddScoped<IMcpTool, WorkspaceRefreshTool>();
        services.AddScoped<IMcpTool, WorkspacePullTool>();
        services.AddScoped<IMcpTool, WorkspaceRestoreTool>();
        services.AddScoped<IMcpTool, PushPlanTool>();
        services.AddScoped<IMcpTool, PushExecuteTool>();
        services.AddScoped<IMcpTool, PullRequestCreateTool>();
        services.AddScoped<IMcpTool, RepositoryAddTool>();
        services.AddScoped<IMcpTool, WorkspaceUpdateTool>();
        services.AddScoped<IMcpTool, WorkspaceUpdateAndPushTool>();
        services.AddScoped<IMcpTool, GitEvidenceTool>();
        services.AddScoped<IMcpTool, WorkspacePrepareTool>();
        services.AddScoped<IMcpTool, FeatureRemovePlanTool>();
        services.AddScoped<IMcpTool, FeatureRemoveTool>();
        services.AddScoped<IMcpTool, ReturnToDefaultPlanTool>();
        services.AddScoped<IMcpTool, ReturnToDefaultTool>();
        services.AddScoped<IMcpTool, PullRequestMergeTool>();
        services.AddScoped<IMcpTool, IntegrationPlanTool>();
        services.AddScoped<IMcpTool, IntegrationExecuteTool>();
        services.AddScoped<IMcpTool, FeatureCreateTool>();
        services.AddScoped<IMcpTool, FeatureRepairTool>();
        services.AddSingleton<McpOperations>();
        return services;
    }

    /// <summary>Adds the SDK server. Called only in Desktop mode, where the endpoint is mapped.</summary>
    public static IServiceCollection AddGrayMoonMcpServer(this IServiceCollection services, string version)
    {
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

    /// <summary>
    /// The release update of GrayMoon's skills (<see cref="GrayMoon.App.Services.AgentSkills.AgentSkillsUpdater"/>).
    /// Desktop mode only, like the endpoint: a Docker App never writes skill files.
    /// </summary>
    public static IServiceCollection AddGrayMoonAgentSkillsUpdater(this IServiceCollection services)
    {
        services.AddSingleton<GrayMoon.App.Services.AgentSkills.AgentSkillsUpdater>();
        services.AddHostedService(sp => sp.GetRequiredService<GrayMoon.App.Services.AgentSkills.AgentSkillsUpdater>());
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
