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
/// Settings, AI agents: what a person may let each client ask for in one Feature at a time. Offered only when it adds
/// something, stored on the client's grant, and kept when the token is replaced.
/// </summary>
public sealed class McpCeilingSettingsTests
{
    private const McpCapabilities Push = McpCapabilities.Commit | McpCapabilities.RemotePush;
    private const string Label = "With your approval, in one Feature at a time";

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

    private static bool IsCeiling(IReadOnlyDictionary<string, object?> select) => Equals(select.GetValueOrDefault("id"), "mcpCeiling-claude");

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

    [Fact]
    public async Task The_choice_is_stored_as_the_clients_ceiling_and_leaves_its_permissions_alone()
    {
        await using var f = await StartAsync(McpCapabilities.Default);
        var html = await f.Page.HtmlAsync();
        Assert.Contains(Label, html);
        Assert.Equal(["Change local files", "Nothing more"], AgentSelections(html));
        Assert.Contains("It cannot ask for more than its permissions.", html);

        await f.Page.SelectAsync(IsCeiling, ((int)Push).ToString());

        var grant = await f.GrantAsync();
        Assert.Equal((McpCapabilities.Default, (McpCapabilities?)Push), (grant.Capabilities, grant.MaxCapabilities));
        html = await f.Page.HtmlAsync();
        Assert.Contains("Claude Code, with your approval: Commit and push.", html);
        Assert.Equal(["Change local files", "Commit and push"], AgentSelections(html));

        await f.Page.SelectAsync(IsCeiling, "0");
        Assert.Null((await f.GrantAsync()).MaxCapabilities);

        // Only what is offered: a merge is never in it.
        await f.Page.SelectAsync(IsCeiling, ((int)McpCapabilities.Destructive).ToString());
        Assert.Null((await f.GrantAsync()).MaxCapabilities);
    }

    /// <summary>Regression: the wider permission erased the choice, so going back showed "Nothing more".</summary>
    [Fact]
    public async Task A_permission_that_includes_it_hides_the_choice_and_going_back_shows_the_same_one()
    {
        await using var f = await StartAsync(McpCapabilities.Default, Push);
        Assert.Contains(Label, await f.Page.HtmlAsync());

        await f.Page.SelectAsync(IsPermission, ((int)(McpCapabilities.Default | Push)).ToString());

        var html = await f.Page.HtmlAsync();
        Assert.DoesNotContain(Label, html);
        Assert.DoesNotContain("It can ask to", html);

        await f.Page.SelectAsync(IsPermission, ((int)McpCapabilities.Default).ToString());

        Assert.Equal((McpCapabilities?)Push, (await f.GrantAsync()).MaxCapabilities);
        html = await f.Page.HtmlAsync();
        Assert.Contains(Label, html);
        Assert.Equal(["Change local files", "Commit and push"], AgentSelections(html));
    }

    /// <summary>
    /// A kept choice counts again under smaller permissions, so the person who made them smaller reads what the client may
    /// ask for again. A change that brings nothing back says nothing of it.
    /// </summary>
    [Theory]
    [InlineData(McpCapabilities.Default | Push, Push, McpCapabilities.Default, "commit and push")]
    [InlineData(McpCapabilities.Default | Push, McpCapabilities.Commit, McpCapabilities.Default, "commit")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit, McpCapabilities.Commit, McpCapabilities.Default, "commit")]
    [InlineData(McpCapabilities.Default | Push, Push, McpCapabilities.Default | McpCapabilities.Commit, "push")]
    [InlineData(McpCapabilities.Default | Push, null, McpCapabilities.Default, null)]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit, Push, McpCapabilities.Default, null)]
    [InlineData(McpCapabilities.Default, Push, McpCapabilities.Default | Push, null)]
    public async Task Permissions_that_make_the_kept_choice_count_again_say_so(McpCapabilities before, McpCapabilities? max, McpCapabilities after, string? again)
    {
        await using var f = await StartAsync(before, max);

        await f.Page.SelectAsync(IsPermission, ((int)after).ToString());

        var html = await f.Page.HtmlAsync();
        Assert.Contains("Restart Claude Code to see the new list of tools.", html);
        if (again is null)
            Assert.DoesNotContain("It can again ask", html);
        else
            Assert.Contains($"Restart Claude Code to see the new list of tools. It can again ask to {again} in one Feature, with your approval each time.", html);
    }

    /// <summary>With commit in the permissions a stored Commit shows as "Nothing more"; choosing that after another choice clears it.</summary>
    [Fact]
    public async Task Choosing_nothing_more_clears_a_stored_choice_that_already_showed_as_nothing_more()
    {
        await using var f = await StartAsync(McpCapabilities.Default | McpCapabilities.Commit, McpCapabilities.Commit);
        Assert.Equal("Nothing more", AgentSelections(await f.Page.HtmlAsync())[^1]);

        await f.Page.SelectAsync(IsCeiling, ((int)Push).ToString());
        Assert.Equal((McpCapabilities?)Push, (await f.GrantAsync()).MaxCapabilities);

        await f.Page.SelectAsync(IsCeiling, "0");
        Assert.Null((await f.GrantAsync()).MaxCapabilities);
    }

    /// <summary>The page shows what the stored choice adds to the permissions, never something the client may do anyway.</summary>
    [Theory]
    [InlineData(McpCapabilities.Default, Push, "Commit and push", "It can ask to commit, push and open pull requests")]
    [InlineData(McpCapabilities.Default, McpCapabilities.Commit, "Commit", "It can ask to commit in one Feature")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit, Push, "Commit and push", "It can ask to push and open pull requests")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit, McpCapabilities.Commit, "Nothing more", "It cannot ask for more than its permissions.")]
    [InlineData(McpCapabilities.Default | Push, Push, "", "It cannot ask for more than its permissions.")]
    public void The_choice_shown_is_what_the_stored_one_adds(McpCapabilities capabilities, McpCapabilities max, string selected, string text)
    {
        var grant = new McpGrantSummary(1, "claude", "Claude Code", capabilities, default, null, null, null, null, max);

        Assert.Equal(selected, string.Join(", ", Settings.McpCeilingChoices(capabilities).Where(c => Settings.IsMcpCeiling(grant, c.Max)).Select(c => c.Label)));
        Assert.StartsWith(text, Settings.McpCeilingText(grant));
    }

    /// <summary>The person reads that what they approved ended with the change; a change that ended nothing says nothing of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_that_ends_approved_requests_says_so(bool byPermission)
    {
        const string ended = "Requests you had approved for it in a Feature were ended.";
        await using var f = await StartAsync(McpCapabilities.Default, Push);
        var store = f.Context.Resolve<WorkAuthorizationStore>();
        var asked = await store.RequestAsync((await f.GrantAsync()).GrantId, f.Context.WorkspaceId, new(11), Push, null, null);
        Assert.True(await store.ApproveAsync(asked.Authorization.AuthorizationId, TimeSpan.FromHours(1)));
        Task ChangeAsync(McpCapabilities permission, McpCapabilities ceiling) => byPermission
            ? f.Page.SelectAsync(IsPermission, ((int)permission).ToString())
            : f.Page.SelectAsync(IsCeiling, ((int)ceiling).ToString());

        await ChangeAsync(McpCapabilities.Default | McpCapabilities.Destructive, Push);
        var html = await f.Page.HtmlAsync();
        Assert.Contains("Restart Claude Code to see the new list of tools.", html);
        Assert.DoesNotContain(ended, html);

        await ChangeAsync(McpCapabilities.Default | Push, McpCapabilities.Commit);
        Assert.Contains("Restart Claude Code to see the new list of tools. " + ended, await f.Page.HtmlAsync());
        Assert.Equal(WorkAuthorizationState.Revoked, (await store.GetAsync(asked.Authorization.AuthorizationId))!.State);
    }

    /// <summary>Regression: the new grant was made without the old one's ceiling, so replacing a token took the choice away.</summary>
    [Theory]
    [InlineData(McpCapabilities.Default, true)]
    [InlineData(McpCapabilities.Default | Push, false)]
    public async Task Replacing_the_token_keeps_the_choice(McpCapabilities capabilities, bool shown)
    {
        await using var f = await StartAsync(capabilities, Push);
        Assert.Equal(shown, (await f.Page.HtmlAsync()).Contains(Label, StringComparison.Ordinal));
        var before = await f.GrantAsync();

        await f.Page.ClickAsync("Replace token");

        var after = await f.GrantAsync();
        Assert.NotEqual(before.GrantId, after.GrantId);
        Assert.Equal((before.Capabilities, (McpCapabilities?)Push), (after.Capabilities, after.MaxCapabilities));
    }

    [Theory]
    [InlineData(McpCapabilities.Read, "Nothing more, Commit, Commit and push")]
    [InlineData(McpCapabilities.Default, "Nothing more, Commit, Commit and push")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Destructive, "Nothing more, Commit, Commit and push")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit, "Nothing more, Commit and push")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush, "")]
    public void Only_choices_that_add_something_are_offered(McpCapabilities capabilities, string expected) =>
        Assert.Equal(expected, string.Join(", ", Settings.McpCeilingChoices(capabilities).Select(c => c.Label)));
}
