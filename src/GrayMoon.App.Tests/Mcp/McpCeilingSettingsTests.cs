using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Services.AgentSkills;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// Settings, AI agents: one list says what each client may do and what it asks for first. Permissions of an earlier version
/// stay until a person picks a choice, and replacing the token keeps them.
/// </summary>
public sealed class McpCeilingSettingsTests
{
    private const McpCapabilities Push = McpCapabilities.Commit | McpCapabilities.RemotePush;

    /// <summary>The page's bridge to GrayMoon Desktop: every client is connected with the token of its variable.</summary>
    private sealed class DesktopBridge : IJSRuntime
    {
        private readonly Dictionary<string, DotNetObjectReference<DesktopMcpTokenClient>> _pending = [];

        public Dictionary<string, string> Tokens { get; } = [];

        /// <summary>What Desktop found installed, by install id.</summary>
        public Dictionary<string, bool> Installed { get; } = new() { ["cursor"] = true, ["cursorCli"] = true, ["claudeCli"] = true, ["claudeApp"] = true, ["codexCli"] = true };

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "graymoonDesktopBridge.registerPending" && args![1] is DotNetObjectReference<DesktopMcpTokenClient> client)
                _pending[(string)args[0]!] = client;
            if (identifier == "graymoonDesktop.getToolAvailability")
                return (TValue)(object)Installed;
            if (identifier != "graymoonDesktopBridge.postCommand" || !_pending.Remove((string)args![2]!, out var waiting))
                return default!;

            if ((string)args[0]! == DesktopMcpTokenClient.Command)
                Tokens[(string)Read(args[1]!, "variable")] = (string)Read(args[1]!, "token");
            await waiting.Value.OnMcpTokenVariableResult((string)args[2]!, success: true, null, McpClients.All.Select(c => new McpClientWireState(
                c.Id, Detected: true, Registered: true, Tokens.TryGetValue(c.TokenVariable, out var token) ? McpToken.Hash(token) : null, null)).ToList());
            return (TValue)(object)true;
        }

        private static object Read(object payload, string name) => payload.GetType().GetProperty(name)!.GetValue(payload)!;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SyncStateTestContext Context { get; init; }
        public required AsyncServiceScope Scope { get; init; }
        public required ComponentTestRenderer Page { get; init; }
        public required DesktopBridge Desktop { get; init; }

        public McpGrantStore Grants => Context.Resolve<McpGrantStore>();

        public async Task<McpGrantSummary> GrantAsync() => (await Grants.ListActiveAsync()).Single();

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await Scope.DisposeAsync();
            await Context.DisposeAsync();
        }
    }

    /// <summary>What the Settings page asks for, beside what every test has.</summary>
    internal static void AddSettingsPage(IServiceCollection services, IJSRuntime browser)
    {
        services.AddSingleton<IJSRuntime>(browser);
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton(provider => new WorkerNoticeService(provider.GetRequiredService<WorkerConnectionTracker>(), provider.GetRequiredService<IWorkerBridge>()));
        services.AddScoped<WorkspaceOpenInRecentTools>();
        services.AddScoped<AgentOpenInPreferences>();
        services.AddScoped<CommandTerminalOverlayPreferenceService>();
        services.AddScoped<LoadingOverlayUiSettingsService>();
        services.AddScoped<DesktopSignInStartupClient>();
        services.AddSingleton<OperationApprovalStore>();
        services.AddSingleton<OperationHoldStore>();
        services.AddSingleton<MergeAuthorizationStore>();
        services.AddSingleton<WorkAuthorizationStore>();
        services.AddSingleton<OperationJournal>();
        services.AddSingleton<McpAccessState>();
        services.AddSingleton<McpGrantStore>();
        services.AddSingleton<McpCiWaits>();
        services.AddScoped<AiOperationsControls>();
        services.AddScoped<DesktopAgentIntegrationClient>();
        services.AddScoped<DesktopMcpTokenClient>();
        services.AddScoped<IMcpDesktop>(static provider => provider.GetRequiredService<DesktopMcpTokenClient>());
        services.AddScoped<McpClientConnector>();
    }

    /// <summary>Settings in GrayMoon Desktop with Claude Code connected.</summary>
    private static async Task<Fixture> StartAsync(McpCapabilities capabilities, McpCapabilities? max = null)
    {
        var desktop = new DesktopBridge();
        var context = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            AddSettingsPage(services, desktop);
        });
        var (_, token) = await context.Resolve<McpGrantStore>().CreateAsync("claude", capabilities, maxCapabilities: max);
        desktop.Tokens[McpClients.Claude.TokenVariable] = token;

        var scope = context.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceOpenInRecentTools>().InDesktopWebView = true;
        var fixture = new Fixture { Context = context, Scope = scope, Page = new ComponentTestRenderer(scope.ServiceProvider), Desktop = desktop };
        await fixture.Page.RenderAsync<Settings>();
        await fixture.Page.HtmlWhenAsync(h => h.Contains(">Replace token<", StringComparison.Ordinal));
        return fixture;
    }

    /// <summary>The choices of the AI agents section, without the Open in... choices above it.</summary>
    private static IReadOnlyList<string> AgentSelections(string html) =>
        ComponentTestRenderer.SelectedOptions(html[html.IndexOf("id=\"settingsAiAgents\"", StringComparison.Ordinal)..]);

    private static bool IsPermission(IReadOnlyDictionary<string, object?> select) => Equals(select.GetValueOrDefault("aria-label"), "What Claude Code may do through GrayMoon");

    [Fact]
    public async Task Settings_choose_per_agent_between_the_command_line_and_the_windows_app()
    {
        await using var f = await StartAsync(McpCapabilities.Default);
        var preferences = f.Scope.ServiceProvider.GetRequiredService<AgentOpenInPreferences>();
        var html = await f.Page.HtmlAsync();
        Assert.Equal(["Command line", "Command line", "Command line"], ComponentTestRenderer.SelectedOptions(html).Take(3));
        Assert.Contains("Opens Grok Build CLI in a terminal in the folder.", html);
        // The Codex app is not on this computer, so it is named but cannot be chosen.
        Assert.Contains("Windows app (not installed)", html);

        await f.Page.SelectAsync(select => Equals(select.GetValueOrDefault("id"), "openIn-claude"), "app");

        Assert.Equal(["claude"], await preferences.GetAsync());
        html = await f.Page.HtmlAsync();
        Assert.Equal(["Command line", "Windows app", "Command line"], ComponentTestRenderer.SelectedOptions(html).Take(3));
        Assert.Contains("Opens the folder in the Claude app. Environment variables from the Worker page are not used.", html);
    }

    /// <summary>One choice sets both halves of the grant, so no second list can contradict the first.</summary>
    [Fact]
    public async Task One_choice_sets_what_a_client_may_do_and_what_it_asks_for()
    {
        await using var f = await StartAsync(McpCapabilities.Read);
        var html = await f.Page.HtmlAsync();
        Assert.Equal(["Look only"], AgentSelections(html));
        Assert.Contains("Work in Features (recommended)", html);
        Assert.DoesNotContain(">Custom<", html);
        Assert.Contains("not what it runs in its own terminal", html);

        await f.Page.SelectAsync(IsPermission, "Work in Features");
        var grant = await f.GrantAsync();
        Assert.Equal((McpCapabilities.Default | McpCapabilities.CommitInFeatures | McpCapabilities.Destructive, (McpCapabilities?)Push), (grant.Capabilities, grant.MaxCapabilities));
        html = await f.Page.HtmlAsync();
        Assert.Contains("Claude Code: Work in Features.", html);
        Assert.Contains("Restart Claude Code to see the new list of tools.", html);
        Assert.Contains("Never commits in the main checkouts.", html);

        await f.Page.SelectAsync(IsPermission, "Work everywhere on its own");
        grant = await f.GrantAsync();
        Assert.Equal((McpCapabilities.Default | Push | McpCapabilities.Destructive, null), (grant.Capabilities, grant.MaxCapabilities));

        await f.Page.SelectAsync(IsPermission, "Look only");
        grant = await f.GrantAsync();
        Assert.Equal((McpCapabilities.Read, null), (grant.Capabilities, grant.MaxCapabilities));
    }

    /// <summary>An update must not give a client more, or less, than the person chose.</summary>
    [Fact]
    public async Task Permissions_of_an_earlier_version_show_as_custom_and_stay_until_a_choice_is_made()
    {
        await using var f = await StartAsync(McpCapabilities.Default, Push);
        var html = await f.Page.HtmlAsync();
        Assert.Equal(["Custom"], AgentSelections(html));
        Assert.Contains("Set in an earlier version and kept until you choose another.", html);

        await f.Page.SelectAsync(IsPermission, "");

        var grant = await f.GrantAsync();
        Assert.Equal((McpCapabilities.Default, (McpCapabilities?)Push), (grant.Capabilities, grant.MaxCapabilities));
    }

    /// <summary>The person reads that what they approved ended with the change; a change that ended nothing says nothing of it.</summary>
    [Theory]
    [InlineData("Work in Features", false)]
    [InlineData("Work everywhere on its own", true)]
    [InlineData("Look only", true)]
    public async Task A_change_that_ends_approved_requests_says_so(string choice, bool ends)
    {
        const string ended = "Requests you had approved for it in a Feature were ended.";
        await using var f = await StartAsync(McpCapabilities.Default, Push);
        var store = f.Context.Resolve<WorkAuthorizationStore>();
        var asked = await store.RequestAsync((await f.GrantAsync()).GrantId, f.Context.WorkspaceId, new(11), Push, null, null);
        Assert.True(await store.ApproveAsync(asked.Authorization.AuthorizationId, TimeSpan.FromHours(1)));

        await f.Page.SelectAsync(IsPermission, choice);

        var html = await f.Page.HtmlAsync();
        Assert.Contains("Restart Claude Code to see the new list of tools.", html);
        Assert.Equal(ends, html.Contains(ended, StringComparison.Ordinal));
        Assert.Equal(ends ? WorkAuthorizationState.Revoked : WorkAuthorizationState.Approved, (await store.GetAsync(asked.Authorization.AuthorizationId))!.State);
    }

    /// <summary>Regression: the new grant was made without the old one's ceiling, so replacing a token took the choice away.</summary>
    [Theory]
    [InlineData(McpCapabilities.Default)]
    [InlineData(McpCapabilities.Default | McpCapabilities.CommitInFeatures | McpCapabilities.Destructive)]
    public async Task Replacing_the_token_keeps_the_choice(McpCapabilities capabilities)
    {
        await using var f = await StartAsync(capabilities, Push);
        var before = await f.GrantAsync();

        await f.Page.ClickAsync("Replace token");

        var after = await f.GrantAsync();
        Assert.NotEqual(before.GrantId, after.GrantId);
        Assert.Equal((before.Capabilities, (McpCapabilities?)Push), (after.Capabilities, after.MaxCapabilities));
    }
}
