using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Agents;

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
        public Dictionary<string, bool> Installed { get; } = new() { ["cursor"] = true, ["grokCli"] = true, ["claudeCli"] = true, ["claudeApp"] = true, ["codexCli"] = true };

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

    /// <summary>The database of the Open in... choices; a test can make its next use wait, as a busy database does.</summary>
    private sealed class WaitingDatabase(IDbContextFactory<AppDbContext> inner) : IDbContextFactory<AppDbContext>
    {
        public Task Ready { get; set; } = Task.CompletedTask;

        public AppDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Ready;
            return await inner.CreateDbContextAsync(cancellationToken);
        }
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
        services.AddScoped<DesktopMcpTokenClient>();
        services.AddScoped<IMcpDesktop>(static provider => provider.GetRequiredService<DesktopMcpTokenClient>());
        services.AddScoped<McpClientConnector>();
    }

    /// <summary>Settings in GrayMoon Desktop with Claude Code connected.</summary>
    private static async Task<Fixture> StartAsync(
        McpCapabilities capabilities, McpCapabilities? max = null, string? installed = null, string? cursorChoice = null)
    {
        var desktop = new DesktopBridge();
        if (installed is not null)
        {
            foreach (var id in FeatureOpenInTools.All.Where(t => t.RequiresInstall).Select(t => t.InstallId))
                desktop.Installed[id] = installed.Split(',').Contains(id);
        }

        var context = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            AddSettingsPage(services, desktop);
            services.AddSingleton(provider => new WaitingDatabase(provider.GetRequiredService<IDbContextFactory<AppDbContext>>()));
            services.AddScoped(provider => new AgentOpenInPreferences(provider.GetRequiredService<WaitingDatabase>(), provider.GetRequiredService<HostInfoCache>()));
        });
        var (_, token) = await context.Resolve<McpGrantStore>().CreateAsync("claude", capabilities, maxCapabilities: max);
        desktop.Tokens[McpClients.Claude.TokenVariable] = token;

        var scope = context.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceOpenInRecentTools>().InDesktopWebView = true;
        await scope.ServiceProvider.GetRequiredService<AppSettingRepository>().SetValueAsync("OpenIn.WindowsApp.cursor", cursorChoice);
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
        Assert.Equal(["Cursor: Grok CLI", "Claude: Command line", "Codex: Command line"], Fields(html));
        Assert.Contains("Opens Grok CLI in a terminal in the folder.", html);
        Assert.DoesNotContain("not installed)", html);

        await f.Page.ClickWhereAsync(IsField("claude"));
        await f.Page.ClickAsync("Windows app");

        Assert.Equal([new("claude", "app")], await preferences.GetAsync());
        html = await f.Page.HtmlAsync();
        Assert.Equal(["Cursor: Grok CLI", "Claude: Windows app", "Codex: Command line"], Fields(html));
        Assert.DoesNotContain("role=\"menu\"", html);
        Assert.Contains("Opens the folder in the Claude app. Environment variables from the Worker page are not used.", html);
    }

    /// <summary>What the closed Open in... fields say, in row order.</summary>
    private static IReadOnlyList<string> Fields(string html) =>
        System.Text.RegularExpressions.Regex.Matches(html, "id=\"openIn-[^>]*aria-label=\"(?<text>[^\"]*)\"").Select(m => m.Groups["text"].Value).ToList();

    private static Func<IReadOnlyDictionary<string, object?>, bool> IsField(string providerId) =>
        button => Equals(button.GetValueOrDefault("id"), "openIn-" + providerId);

    /// <summary>The entries of the open list as "[x] text" (the marked one) or "[ ] text", with "| gray text" and "(disabled)" where they have it.</summary>
    private static IReadOnlyList<string> Entries(string html) =>
        System.Text.RegularExpressions.Regex.Matches(html, "<button[^>]*role=\"menuitemradio\"(?<attributes>[^>]*)>(?<content>.*?)</button>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m =>
            {
                var attributes = m.Groups["attributes"].Value;
                var text = System.Text.RegularExpressions.Regex.Replace(m.Groups["content"].Value, "<span class=\"text-muted[^>]*>", " |");
                text = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", ""), "\\s+", " ").Trim();
                return $"[{(attributes.Contains("aria-checked=\"true\"") ? "x" : " ")}] {text}{(attributes.Contains("disabled") ? " (disabled)" : "")}";
            }).ToList();

    [Fact]
    public async Task The_cursor_row_offers_three_ways_and_saves_a_choice_of_the_shown_one_too()
    {
        await using var f = await StartAsync(McpCapabilities.Default, installed: "cursorCli,cursor");
        var preferences = f.Scope.ServiceProvider.GetRequiredService<AgentOpenInPreferences>();
        var html = await f.Page.HtmlAsync();
        Assert.Equal("Cursor: Cursor Agent", Fields(html)[0]);
        Assert.Contains("Grok CLI is not installed. Opens Cursor Agent in a terminal in the folder.", html);

        await f.Page.ClickWhereAsync(IsField("cursor"));
        Assert.Equal(["[ ] Grok CLI | Not installed (disabled)", "[x] Cursor Agent", "[ ] Windows app"], Entries(await f.Page.HtmlAsync()));

        await f.Page.ClickWhereAsync(button => Equals(button.GetValueOrDefault("aria-checked"), "true"));
        Assert.Equal([new("cursor", "cursorAgent")], await preferences.GetAsync());
        Assert.DoesNotContain("Grok CLI is not installed.", await f.Page.HtmlAsync());
    }

    [Theory]
    [InlineData("cli", "cursor", "Cursor: Windows app", "Grok CLI is not installed. Opens the folder in the Cursor app.")]
    [InlineData("cursorAgent", "grokCli,cursor", "Cursor: Grok CLI", "Cursor Agent is not installed. Opens Grok CLI in a terminal in the folder.")]
    [InlineData("true", "cursorCli", "Cursor: Cursor Agent", "Windows app is not installed. Opens Cursor Agent in a terminal in the folder.")]
    [InlineData("false", "grokCli,cursorCli,cursor", "Cursor: Grok CLI", ">Opens Grok CLI in a terminal in the folder.")]
    [InlineData("true", "grokCli,cursorCli,cursor", "Cursor: Windows app", ">Opens the folder in the Cursor app.")]
    public async Task The_field_shows_what_opens_and_the_help_names_what_is_missing(string stored, string installed, string field, string help)
    {
        await using var f = await StartAsync(McpCapabilities.Default, installed: installed, cursorChoice: stored);
        var html = await f.Page.HtmlAsync();

        Assert.Equal(field, Fields(html)[0]);
        Assert.Contains(help, html);
    }

    [Fact]
    public async Task An_agent_that_is_not_installed_shows_only_that_and_its_list_stays_closed()
    {
        await using var f = await StartAsync(McpCapabilities.Default, installed: "claudeApp");
        var html = await f.Page.HtmlAsync();
        Assert.Equal(["Cursor: Not installed", "Claude: Windows app", "Codex: Not installed"], Fields(html));
        Assert.Contains("Command line is not installed. Opens the folder in the Claude app.", html);
        Assert.Matches("<span class=\"text-muted\"[^>]*>Not installed</span>", html);
        Assert.Matches("id=\"openIn-cursor\"[^>]* disabled", html);

        await f.Page.ClickWhereAsync(IsField("cursor"));
        Assert.Empty(Entries(await f.Page.HtmlAsync()));
    }

    /// <summary>A second choice made during a save would be dropped, so no field opens until it is done.</summary>
    [Fact]
    public async Task No_choice_can_be_made_while_one_is_saved()
    {
        await using var f = await StartAsync(McpCapabilities.Default);
        var saved = new TaskCompletionSource();
        f.Context.Resolve<WaitingDatabase>().Ready = saved.Task;
        await f.Page.ClickWhereAsync(IsField("claude"));

        var choosing = f.Page.ClickAsync("Windows app");
        try
        {
            var html = await f.Page.HtmlAsync();
            Assert.Equal(3, DisabledFields(html));
            Assert.Equal(["Cursor: Grok CLI", "Claude: Command line", "Codex: Command line"], Fields(html));
        }
        finally
        {
            saved.SetResult();
            await choosing;
        }

        var after = await f.Page.HtmlAsync();
        Assert.Equal(0, DisabledFields(after));
        Assert.Equal("Claude: Windows app", Fields(after)[1]);
    }

    private static int DisabledFields(string html) => System.Text.RegularExpressions.Regex.Count(html, "id=\"openIn-[^>]* disabled");

    /// <summary>Keys pass the entries that cannot be chosen, and Escape leaves the choice as it was.</summary>
    [Fact]
    public async Task The_list_works_with_the_keyboard()
    {
        await using var f = await StartAsync(McpCapabilities.Default, installed: "grokCli,cursor");
        var preferences = f.Scope.ServiceProvider.GetRequiredService<AgentOpenInPreferences>();
        Task PressAsync(string key) => f.Page.PressAsync(key, e => Equals(e.GetValueOrDefault("role"), "menu"));

        await f.Page.ClickWhereAsync(IsField("cursor"));
        await PressAsync("ArrowDown");
        await PressAsync("Escape");
        Assert.Empty(Entries(await f.Page.HtmlAsync()));
        Assert.Empty(await preferences.GetAsync());

        await f.Page.ClickWhereAsync(IsField("cursor"));
        await PressAsync("ArrowDown");
        await PressAsync("ArrowDown");
        await PressAsync("Enter");
        Assert.Equal([new("cursor", "app")], await preferences.GetAsync());

        await f.Page.ClickWhereAsync(IsField("cursor"));
        await PressAsync("ArrowUp");
        await PressAsync(" ");
        Assert.Equal([new("cursor", "cli")], await preferences.GetAsync());
        Assert.Empty(Entries(await f.Page.HtmlAsync()));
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
