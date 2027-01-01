using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Connecting an AI client for the Windows user. The Workspace tab said "on" while Claude Code could not see GrayMoon
/// (2026-12-22), so Ready must come from what is on the computer.
/// </summary>
public sealed class McpClientConnectorTests
{
    /// <summary>GrayMoon Desktop's part: the token variables and the clients' configuration.</summary>
    private sealed class FakeDesktop : IMcpDesktop
    {
        public Dictionary<string, string> Tokens { get; } = [];
        public HashSet<string> Registered { get; } = [];
        public List<string> Changes { get; } = [];
        public string? TokenError { get; set; }
        public string? RegisterError { get; set; }
        public string? Unavailable { get; set; }

        public Task<string?> SetAsync(string variable, string token)
        {
            Changes.Add("token");
            if (TokenError is null)
                Tokens[variable] = token;
            return Task.FromResult(TokenError);
        }

        public Task<McpClientsReply> ManageClientsAsync(string action, string? clientId = null)
        {
            if (Unavailable is not null)
                return Task.FromResult(new McpClientsReply(Unavailable, null));
            string? error = null;
            if (action != "get")
            {
                Changes.Add(action);
                error = RegisterError;
                if (error is null && action == "register")
                    Registered.Add(clientId!);
                if (error is null && action == "remove")
                    Registered.Remove(clientId!);
            }

            return Task.FromResult(new McpClientsReply(error, McpClients.All.Select(c => new McpClientWireState(
                c.Id, Detected: c.Id != "cursor", Registered.Contains(c.Id),
                Tokens.TryGetValue(c.TokenVariable, out var token) ? McpToken.Hash(token) : null, null)).ToList()));
        }
    }

    private static async Task<(ManifestTestFixture Fixture, McpGrantStore Grants, FakeDesktop Desktop, McpClientConnector Connector)> CreateAsync()
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var grants = new McpGrantStore(fixture.Factory, TimeProvider.System);
        var desktop = new FakeDesktop();
        return (fixture, grants, desktop, new McpClientConnector(desktop, grants));
    }

    [Fact]
    public async Task Connect_makes_the_token_and_the_entry_and_a_second_time_changes_nothing()
    {
        var (fixture, grants, desktop, connector) = await CreateAsync();
        await using var _ = fixture;

        Assert.All(await connector.GetAsync(), c => Assert.False(c.Ready));
        var connected = await connector.ConnectAsync(McpClients.Claude);

        Assert.True(connected.Ready);
        Assert.Null(connected.Problem);
        Assert.NotNull(await grants.AuthenticateAsync(desktop.Tokens[McpClients.Claude.TokenVariable]));
        Assert.Equal(["token", "register"], desktop.Changes);
        // Codex kept its old token in open terminals (seen 2026-12-22), so a new session alone is not enough.
        Assert.StartsWith("Ready. Close open terminals", WorkspaceAiAgentsSection.ClientText(connected, connectedNow: true));

        Assert.True((await connector.ConnectAsync(McpClients.Claude)).Ready);
        Assert.Equal(2, desktop.Changes.Count);
    }

    [Fact]
    public async Task A_client_that_does_not_name_GrayMoon_is_not_ready_even_with_a_good_token_and_keeps_that_token()
    {
        var (fixture, grants, desktop, connector) = await CreateAsync();
        await using var _ = fixture;
        var (_, token) = await grants.CreateAsync("claude", McpCapabilities.Default);
        desktop.Tokens[McpClients.Claude.TokenVariable] = token;

        var before = (await connector.GetAsync()).Single(c => c.Client.Id == "claude");
        Assert.False(before.Ready);
        Assert.Contains("cannot see GrayMoon", WorkspaceAiAgentsSection.ClientText(before, connectedNow: false));
        Assert.Equal("Not connected", Settings.McpClientStatus(before).Text);

        var after = await connector.ConnectAsync(McpClients.Claude);
        Assert.True(after.Ready);
        Assert.False(after.NewToken);
        Assert.Equal(token, desktop.Tokens[McpClients.Claude.TokenVariable]);
    }

    [Fact]
    public async Task A_token_GrayMoon_no_longer_accepts_is_replaced_and_the_permissions_stay()
    {
        var (fixture, grants, desktop, connector) = await CreateAsync();
        await using var _ = fixture;
        await grants.CreateAsync("codex", McpCapabilities.Read);
        desktop.Tokens[McpClients.Codex.TokenVariable] = McpToken.Create();
        desktop.Registered.Add("codex");
        Assert.False((await connector.GetAsync()).Single(c => c.Client.Id == "codex").Ready);

        var connected = await connector.ConnectAsync(McpClients.Codex);

        Assert.True(connected.Ready);
        Assert.Equal(McpCapabilities.Read, connected.Grant!.Capabilities);
    }

    /// <summary>Regression: the new grant was made without the old one's ceiling, so reconnecting took the opt-in away.</summary>
    [Fact]
    public async Task Connecting_with_a_new_token_keeps_what_the_client_may_ask_for()
    {
        var (fixture, grants, desktop, connector) = await CreateAsync();
        await using var _ = fixture;
        const McpCapabilities push = McpCapabilities.Commit | McpCapabilities.RemotePush;
        await grants.CreateAsync("codex", McpCapabilities.Default, maxCapabilities: push);
        desktop.Registered.Add("codex");

        var connected = await connector.ConnectAsync(McpClients.Codex);

        Assert.True(connected.NewToken);
        Assert.Equal((McpCapabilities.Default, (McpCapabilities?)push), (connected.Grant!.Capabilities, connected.Grant.MaxCapabilities));
    }

    [Fact]
    public async Task A_failure_is_shown_and_never_ready()
    {
        var (fixture, grants, desktop, connector) = await CreateAsync();
        await using var _ = fixture;

        desktop.TokenError = "Windows refused";
        Assert.Equal("Windows refused", (await connector.ConnectAsync(McpClients.Claude)).Problem);
        Assert.Empty(await grants.ListActiveAsync());

        desktop.TokenError = null;
        desktop.RegisterError = "Claude Code refused the change";
        var refused = await connector.ConnectAsync(McpClients.Claude);
        Assert.False(refused.Ready);
        Assert.Equal("Claude Code refused the change", WorkspaceAiAgentsSection.ClientText(refused, connectedNow: false));

        desktop.Unavailable = DesktopMcpTokenClient.NoDesktopMessage;
        var unknown = await connector.GetAsync();
        Assert.All(unknown, c => Assert.Equal(DesktopMcpTokenClient.NoDesktopMessage, c.Problem));
        Assert.Equal(3, WorkspaceAiAgentsSection.Shown(unknown).Count);
    }

    [Fact]
    public async Task The_tab_lists_only_the_tools_on_this_computer_and_says_what_is_left_to_do()
    {
        var (fixture, _, _, connector) = await CreateAsync();
        await using var __ = fixture;
        await connector.ConnectAsync(McpClients.Claude);
        var claude = await connector.ConnectAsync(McpClients.Claude);

        Assert.Equal(["claude", "codex"], WorkspaceAiAgentsSection.Shown(await connector.GetAsync()).Select(c => c.Client.Id));
        Assert.Equal("Ready. Start a new session to use GrayMoon.", WorkspaceAiAgentsSection.ClientText(claude, connectedNow: true));
        var used = claude with { Grant = claude.Grant! with { LastSeenAt = new DateTime(2026, 12, 22, 3, 56, 0, DateTimeKind.Utc) } };
        Assert.Equal("Ready. Last used 2026-12-22 03:56 UTC.", WorkspaceAiAgentsSection.ClientText(used, connectedNow: false));
    }

    [Fact]
    public void The_bridge_script_hands_the_clients_to_the_callback()
    {
        var script = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "desktopBridge.js"));

        Assert.Contains("data.mcpClients || null", script);
    }
}
