using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.AgentSkills;
using GrayMoon.App.Services.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// Settings, "GrayMoon skills": the page asks GrayMoon Desktop over the WebView2 bridge with this App's MCP tool
/// contract, and every state Desktop answers with reaches the store that starts the legacy retirement.
/// </summary>
public sealed class DesktopAgentIntegrationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        await using (var db = new AppDbContext(options))
            await db.Database.CreateSchemaAsync();
        _provider = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .AddScoped<AppSettingRepository>()
            .BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private AgentIntegrationStateStore Store() =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentIntegrationStateStore>.Instance);

    private static DesktopAgentIntegrationClient Client(FakeBridge bridge, AgentIntegrationStateStore store, TimeProvider clock) =>
        new(bridge, store, clock, NullLogger<DesktopAgentIntegrationClient>.Instance);

    private static object? Payload(FakeBridge bridge, string name) =>
        bridge.PostedPayload?.GetType().GetProperty(name)?.GetValue(bridge.PostedPayload);

    [Fact]
    public async Task Manage_sends_the_action_the_folders_and_the_contract_and_stores_the_state_Desktop_answers()
    {
        var bridge = new FakeBridge();
        var store = Store();
        var client = Client(bridge, store, new ManualClock());

        var reply = client.ManageAsync("install", ["claude"]);
        Assert.Equal("ManageAgentIntegration", bridge.PostedCommand);
        Assert.Equal("OnAgentIntegrationResult", bridge.RegisteredMethod);
        Assert.Equal("install", Payload(bridge, "action"));
        Assert.Equal(["claude"], (IReadOnlyList<string>)Payload(bridge, "targets")!);
        Assert.Equal(McpToolContract.Version, Payload(bridge, "mcpContract"));

        var state = new AgentIntegrationWireState
        {
            PackageVersion = "0.2.0",
            McpContract = 1,
            Targets = [new AgentIntegrationWireTarget { Id = "claude", Status = AgentIntegrationStatus.Current }],
        };
        await client.OnAgentIntegrationResult(bridge.PostedId!, true, null, state);

        var answered = await reply;
        Assert.True(answered.Success);
        Assert.Same(state, answered.State);
        Assert.Equal(["claude"], await store.GetReplacedTargetsAsync());
    }

    [Fact]
    public async Task Get_asks_for_a_refresh_only_when_told_and_a_foreign_reply_is_ignored()
    {
        var bridge = new FakeBridge();
        var client = Client(bridge, Store(), new ManualClock());

        var reply = client.GetAsync(refresh: false);
        Assert.Equal("GetAgentIntegration", bridge.PostedCommand);
        Assert.Equal(false, Payload(bridge, "refresh"));
        await client.OnAgentIntegrationResult("someone-else", true, null, new AgentIntegrationWireState());

        Assert.False(reply.IsCompleted);
    }

    [Fact]
    public async Task No_Desktop_or_no_answer_is_a_failed_reply_with_the_reason()
    {
        var missing = await Client(new FakeBridge { Posts = false }, Store(), new ManualClock()).GetAsync(refresh: true);
        Assert.False(missing.Success);
        Assert.Equal("GrayMoon Desktop is not available.", missing.Message);

        var clock = new ManualClock();
        var bridge = new FakeBridge();
        var reply = Client(bridge, Store(), clock).ManageAsync("repair", []);
        clock.Advance(DesktopAgentIntegrationClient.ReplyTimeout);
        var timedOut = await reply;
        Assert.False(timedOut.Success);
        Assert.Equal(DesktopAgentIntegrationClient.NoAnswerMessage, timedOut.Message);
        Assert.Contains("graymoonDesktopBridge.unregisterPending", bridge.Calls);
    }

    [Theory]
    [InlineData(AgentIntegrationStatus.NotInstalled, false, "none", "install", "Install")]
    [InlineData(AgentIntegrationStatus.UpdateAvailable, false, "waiting", "install", "Update")]
    [InlineData(AgentIntegrationStatus.Current, false, "connected", "repair", "Repair")]
    [InlineData(AgentIntegrationStatus.Current, true, "waiting", "repair", "Repair")]
    [InlineData(AgentIntegrationStatus.Modified, false, "waiting", "repair", "Repair")]
    [InlineData(AgentIntegrationStatus.Failed, false, "failed", "repair", "Repair")]
    [InlineData(AgentIntegrationStatus.Incompatible, false, "failed", null, null)]
    public void Each_status_shows_its_color_and_offers_one_action(string status, bool restart, string kind, string? action, string? label)
    {
        var target = new AgentIntegrationWireTarget { Id = "claude", Status = status, InstalledVersion = "0.2.0", RestartRequired = restart };

        Assert.Equal(kind, Settings.AgentSkillsStatus(target).Kind);
        Assert.Equal(action, Settings.AgentSkillsPrimaryAction(target)?.Action);
        Assert.Equal(label, Settings.AgentSkillsPrimaryAction(target)?.Label);
    }

    [Fact]
    public void The_bridge_script_hands_the_reply_to_the_agent_integration_callback()
    {
        var script = File.ReadAllText(Path.Combine(GrayMoon.App.Tests.Conventions.ConventionSource.AppDirectory, "wwwroot", "js", "desktopBridge.js"));

        Assert.Contains("'OnAgentIntegrationResult'", script);
        Assert.Contains("data.agentIntegration || null", script);
    }

    private sealed class FakeBridge : IJSRuntime
    {
        public bool Posts { get; init; } = true;
        public List<string> Calls { get; } = [];
        public string? PostedCommand { get; private set; }
        public object? PostedPayload { get; private set; }
        public string? PostedId { get; private set; }
        public string? RegisteredMethod { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add(identifier);
            switch (identifier)
            {
                case "graymoonDesktopBridge.registerPending":
                    RegisteredMethod = args?[2] as string;
                    break;
                case "graymoonDesktopBridge.postCommand":
                    PostedCommand = args?[0] as string;
                    PostedPayload = args?[1];
                    PostedId = args?[2] as string;
                    return ValueTask.FromResult((TValue)(object)Posts);
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
