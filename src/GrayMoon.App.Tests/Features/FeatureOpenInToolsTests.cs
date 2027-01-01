using Microsoft.AspNetCore.Http;
using GrayMoon.App;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ui;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Features;

public sealed class FeatureOpenInToolsTests
{
    private static readonly Dictionary<string, string> NoChoice = [];

    private static OpenInAgent Agent(string providerId) => FeatureOpenInTools.Agents.Single(a => a.ProviderId == providerId);

    [Fact]
    public void Visible_buttons_are_empty_until_a_tool_is_added()
    {
        var everything = FeatureOpenInTools.All.Select(t => t.InstallId).ToHashSet();
        var buttons = FeatureOpenInTools.VisibleButtons([], FeatureOpenInTools.Available(everything, NoChoice));

        Assert.Empty(buttons);
    }

    [Fact]
    public void Every_tool_that_needs_an_install_has_an_install_check()
    {
        var needsInstall = FeatureOpenInTools.All.Where(t => t.RequiresInstall).Select(t => t.InstallId).Order();

        Assert.Equal(needsInstall, InstalledOpenInTools.Checks.Keys.Order());
    }

    [Fact]
    public void Install_ids_and_desktop_commands_are_unique_and_an_agent_has_one_button()
    {
        Assert.Equal(FeatureOpenInTools.All.Count, FeatureOpenInTools.All.Select(t => t.InstallId).Distinct().Count());
        Assert.Equal(FeatureOpenInTools.Agents.Count + FeatureOpenInTools.Others.Count, FeatureOpenInTools.All.Select(t => t.Id).Distinct().Count());
        Assert.All(FeatureOpenInTools.Agents, a => Assert.Single(a.Ways.Select(w => w.Tool.Id).Distinct()));
        Assert.Equal(FeatureOpenInTools.All.Count, FeatureOpenInTools.All.Select(t => t.DesktopCommand).Distinct().Count());
    }

    [Theory]
    [InlineData("cursor", "Cursor", "Grok CLI,Cursor Agent,Windows app")]
    [InlineData("claude", "Claude", "Command line,Windows app")]
    [InlineData("codex", "Codex", "Command line,Windows app")]
    public void Each_agent_lists_its_ways_in_order(string providerId, string name, string ways)
    {
        Assert.Equal(name, Agent(providerId).Name);
        Assert.Equal(ways, string.Join(",", Agent(providerId).Ways.Select(w => w.Name)));
    }

    /// <summary>The button uses the saved way, then the first installed one in the order of the list.</summary>
    [Theory]
    [InlineData("cursor", null, "grokCli,cursorCli,cursor", "OpenInGrokCli")]
    [InlineData("cursor", "cli", "grokCli,cursorCli,cursor", "OpenInGrokCli")]
    [InlineData("cursor", "cursorAgent", "grokCli,cursorCli,cursor", "OpenInCursorCli")]
    [InlineData("cursor", "app", "grokCli,cursorCli,cursor", "OpenInCursor")]
    [InlineData("cursor", null, "cursorCli,cursor", "OpenInCursorCli")]
    [InlineData("cursor", "cli", "cursorCli,cursor", "OpenInCursorCli")]
    [InlineData("cursor", "cursorAgent", "grokCli,cursor", "OpenInGrokCli")]
    [InlineData("cursor", "cursorAgent", "cursor", "OpenInCursor")]
    [InlineData("cursor", "app", "cursorCli", "OpenInCursorCli")]
    [InlineData("cursor", "cursorAgent", "", null)]
    [InlineData("claude", null, "claudeCli,claudeApp", "OpenInClaudeCli")]
    [InlineData("claude", "app", "claudeCli,claudeApp", "OpenInClaudeApp")]
    [InlineData("claude", null, "claudeApp", "OpenInClaudeApp")]
    [InlineData("claude", "app", "claudeCli", "OpenInClaudeCli")]
    [InlineData("claude", "cursorAgent", "claudeCli,claudeApp", "OpenInClaudeCli")]
    [InlineData("codex", null, "codexCli,codexApp", "OpenInCodexCli")]
    [InlineData("codex", "app", "codexCli,codexApp", "OpenInCodexApp")]
    [InlineData("codex", null, "codexApp", "OpenInCodexApp")]
    [InlineData("codex", null, "", null)]
    public void An_agent_opens_the_saved_way_or_the_first_installed_one(string providerId, string? saved, string installed, string? command)
    {
        var tools = FeatureOpenInTools.Available(
            installed.Split(',').ToHashSet(), saved is null ? NoChoice : new Dictionary<string, string> { [providerId] = saved });

        Assert.Equal(command, tools.SingleOrDefault(t => t.Id == Agent(providerId).Ways[0].Tool.Id)?.DesktopCommand);
    }

    /// <summary>The value the key held as a boolean stays readable; false was also stored for a choice nobody made.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("false", null)]
    [InlineData("something else", null)]
    [InlineData("true", "app")]
    [InlineData("app", "app")]
    [InlineData("cli", "cli")]
    [InlineData("cursorAgent", "cursorAgent")]
    public void A_stored_value_names_a_way(string? stored, string? way) => Assert.Equal(way, OpenInWayIds.FromStored(stored));

    [Theory]
    [InlineData("cli", "Open in Grok CLI")]
    [InlineData("cursorAgent", "Open in Cursor Agent")]
    [InlineData("app", "Open in Cursor")]
    public void A_cursor_button_on_the_bar_stays_when_the_choice_changes(string way, string title)
    {
        var available = FeatureOpenInTools.Available(
            new HashSet<string> { "cursor", "grokCli", "cursorCli" }, new Dictionary<string, string> { ["cursor"] = way });

        Assert.Equal(title, Assert.Single(FeatureOpenInTools.VisibleButtons(["cursor"], available)).Title);
    }

    [Fact]
    public void A_cursor_button_placed_before_the_choice_existed_stays_and_opens_the_cli()
    {
        var available = FeatureOpenInTools.Available(new HashSet<string> { "cursor", "grokCli" }, NoChoice);

        var button = Assert.Single(FeatureOpenInTools.VisibleButtons(["cursor"], available));

        Assert.Equal("OpenInGrokCli", button.DesktopCommand);
        Assert.Equal("Open in Grok CLI", button.Title);
    }

    [Fact]
    public void A_link_scheme_nobody_registered_has_no_app() =>
        Assert.False(LinkSchemeHandler.IsRegistered("graymoon-no-such-scheme"));

    [Fact]
    public void Every_open_in_tool_announces_that_it_is_starting()
    {
        Assert.Equal(
            FeatureOpenInTools.All.Select(t => $"Starting {t.Label}..."),
            FeatureOpenInTools.All.Select(FeatureOpenInTools.StartToastMessage));
    }

    [Fact]
    public void Codex_cli_is_shown_only_when_installed()
    {
        string[] recent = [FeatureOpenInTools.CodexCli, FeatureOpenInTools.Terminal];

        var missing = FeatureOpenInTools.VisibleButtons(recent, FeatureOpenInTools.Available(new HashSet<string>(), NoChoice));
        var installed = FeatureOpenInTools.VisibleButtons(recent, FeatureOpenInTools.Available(new HashSet<string> { FeatureOpenInTools.CodexCli }, NoChoice));

        Assert.Equal([FeatureOpenInTools.Terminal], missing.Select(t => t.Id));
        Assert.Equal([FeatureOpenInTools.CodexCli, FeatureOpenInTools.Terminal], installed.Select(t => t.Id));
        Assert.Equal("OpenInCodexCli", installed[0].DesktopCommand);
    }

    [Fact]
    public void Record_use_appends_a_new_tool_and_leaves_placed_tools_where_they_are()
    {
        var recent = FeatureOpenInTools.RecordUse([], FeatureOpenInTools.Cursor);
        recent = FeatureOpenInTools.RecordUse(recent, FeatureOpenInTools.Terminal);
        recent = FeatureOpenInTools.RecordUse(recent, FeatureOpenInTools.Explorer);
        var again = FeatureOpenInTools.RecordUse(recent, FeatureOpenInTools.Cursor);
        var ignored = FeatureOpenInTools.RecordUse(again, "not-a-tool");

        Assert.Equal(
            [FeatureOpenInTools.Cursor, FeatureOpenInTools.Terminal, FeatureOpenInTools.Explorer],
            recent);
        Assert.Same(recent, again);
        Assert.Same(again, ignored);
    }

    [Fact]
    public void Visible_buttons_hide_unavailable_ides_and_keep_recent_order()
    {
        var recent = new[]
        {
            FeatureOpenInTools.Explorer,
            FeatureOpenInTools.VsCode,
            FeatureOpenInTools.Cursor,
            FeatureOpenInTools.Terminal,
        };
        var installed = new HashSet<string> { FeatureOpenInTools.ClaudeCli, FeatureOpenInTools.VsCode };
        var buttons = FeatureOpenInTools.VisibleButtons(recent, FeatureOpenInTools.Available(installed, NoChoice));

        Assert.Equal(
            [FeatureOpenInTools.Explorer, FeatureOpenInTools.VsCode, FeatureOpenInTools.Terminal],
            buttons.Select(t => t.Id));
    }

    [Fact]
    public void Remove_drops_one_tool_and_keeps_the_rest_in_order()
    {
        var recent = new[]
        {
            FeatureOpenInTools.Cursor,
            FeatureOpenInTools.Terminal,
            FeatureOpenInTools.Explorer,
        };

        var removed = FeatureOpenInTools.Remove(recent, FeatureOpenInTools.Terminal);
        var missing = FeatureOpenInTools.Remove(removed, FeatureOpenInTools.VsCode);
        var unknown = FeatureOpenInTools.Remove(recent, "not-a-tool");

        Assert.Equal([FeatureOpenInTools.Cursor, FeatureOpenInTools.Explorer], removed);
        Assert.Same(removed, missing);
        Assert.Same(recent, unknown);
    }
}

public sealed class WorkspaceOpenInRecentToolsDbTests
{
    [Fact]
    public async Task Desktop_user_agent_token_marks_the_circuit_as_the_desktop_window()
    {
        await using var db = await RecentToolsDb.CreateAsync();

        Assert.True(db.CreateService("Mozilla/5.0 Edg/130 GrayMoonDesktop").InDesktopWebView);
        Assert.Null(db.CreateService("Mozilla/5.0 Edg/130").InDesktopWebView);
        Assert.Null(db.CreateService().InDesktopWebView);
    }

    [Fact]
    public async Task Record_appends_and_a_new_circuit_reads_the_same_order()
    {
        await using var db = await RecentToolsDb.CreateAsync();
        var workspaceId = await db.SeedWorkspaceAsync();
        var first = db.CreateService();

        var tools = await first.RecordAsync(workspaceId, FeatureOpenInTools.Cursor);
        tools = await first.RecordAsync(workspaceId, FeatureOpenInTools.Terminal);
        var again = await first.RecordAsync(workspaceId, FeatureOpenInTools.Cursor);
        var ignored = await first.RecordAsync(workspaceId, "not-a-tool");

        Assert.Equal([FeatureOpenInTools.Cursor, FeatureOpenInTools.Terminal], tools);
        Assert.Equal(tools, again);
        Assert.Equal(tools, ignored);
        Assert.True(first.TryGetCached(workspaceId, out var cached));
        Assert.Equal(tools, cached);
        await using (var ctx = db.CreateContext())
            Assert.Equal(2, await ctx.WorkspaceOpenInRecentTools.CountAsync());

        var second = db.CreateService();
        Assert.Equal([FeatureOpenInTools.Cursor, FeatureOpenInTools.Terminal], await second.GetAsync(workspaceId));
    }

    [Fact]
    public async Task Remove_deletes_one_tool_and_deleting_the_workspace_clears_the_rest()
    {
        await using var db = await RecentToolsDb.CreateAsync();
        var workspaceId = await db.SeedWorkspaceAsync();
        var recent = db.CreateService();
        await recent.RecordAsync(workspaceId, FeatureOpenInTools.Explorer);
        await recent.RecordAsync(workspaceId, FeatureOpenInTools.VsCode);

        var left = await recent.RemoveAsync(workspaceId, FeatureOpenInTools.Explorer);

        Assert.Equal([FeatureOpenInTools.VsCode], left);
        Assert.Equal([FeatureOpenInTools.VsCode], await db.CreateService().GetAsync(workspaceId));

        await using (var ctx = db.CreateContext())
        {
            var workspace = await ctx.Workspaces.SingleAsync();
            ctx.Workspaces.Remove(workspace);
            await ctx.SaveChangesAsync();
            Assert.Empty(await ctx.WorkspaceOpenInRecentTools.ToListAsync());
        }
    }

    [Fact]
    public async Task The_way_an_agent_opens_is_stored_and_the_other_agents_keep_the_default()
    {
        await using var db = await RecentToolsDb.CreateAsync();
        var settings = db.CreatePreferences();
        Assert.Empty(await settings.GetAsync());

        await settings.SetAsync("claude", "app");

        Assert.Equal([new("claude", "app")], await settings.GetAsync());
        Assert.Equal([new("claude", "app")], await db.CreatePreferences().GetAsync());

        // The command line is a choice of its own now, not the absence of one.
        await settings.SetAsync("claude", "cli");
        Assert.Equal([new("claude", "cli")], await settings.GetAsync());
        await settings.SetAsync("cursor", "cursorAgent");
        Assert.Equal("cursorAgent", (await db.CreatePreferences().GetAsync())["cursor"]);

        await Assert.ThrowsAsync<ArgumentException>(() => settings.SetAsync("other", "app"));
        await Assert.ThrowsAsync<ArgumentException>(() => settings.SetAsync("claude", "cursorAgent"));
    }

    [Theory]
    [InlineData("true", "app")]
    [InlineData("false", null)]
    public async Task A_choice_saved_by_an_earlier_version_is_read(string stored, string? way)
    {
        await using var db = await RecentToolsDb.CreateAsync();
        await using (var ctx = db.CreateContext())
            await new GrayMoon.App.Repositories.AppSettingRepository(ctx).SetValueAsync("OpenIn.WindowsApp.cursor", stored);

        Assert.Equal(way, (await db.CreatePreferences().GetAsync()).GetValueOrDefault("cursor"));
    }

    [Fact]
    public async Task Strict_step_7_creates_the_recent_tools_table_once()
    {
        await using var db = await RecentToolsDb.CreateAsync();
        await using var ctx = db.CreateContext();
        await ctx.Database.OpenConnectionAsync();
        var conn = ctx.Database.GetDbConnection();
        await using (var drop = conn.CreateCommand())
        {
            drop.CommandText = "DROP TABLE \"WorkspaceOpenInRecentTools\";";
            await drop.ExecuteNonQueryAsync();
        }

        var step = Migrations.StrictSteps.Single(s => s.Version == 7);
        Assert.Contains(Migrations.StrictSteps, s => s.Version == 6);
        await step.Action(ctx);
        await step.Action(ctx);

        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'WorkspaceOpenInRecentTools'";
        Assert.Equal(1, Convert.ToInt32(await check.ExecuteScalarAsync()));
    }

    private sealed class RecentToolsDb : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DbContextOptions<AppDbContext> _options;

        private RecentToolsDb(SqliteConnection connection, DbContextOptions<AppDbContext> options)
        {
            _connection = connection;
            _options = options;
        }

        public static async Task<RecentToolsDb> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys = ON;";
                await pragma.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            await using (var db = new AppDbContext(options))
                await db.Database.CreateSchemaAsync();
            return new RecentToolsDb(connection, options);
        }

        public AgentOpenInPreferences CreatePreferences() => new(new Factory(_options), new GrayMoon.App.Services.Worker.HostInfoCache(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GrayMoon.App.Services.Worker.HostInfoCache>.Instance, TestCursorCli.NoChoice));

        public WorkspaceOpenInRecentTools CreateService() => new(new Factory(_options), new HttpContextAccessor());

        public WorkspaceOpenInRecentTools CreateService(string userAgent) => new(
            new Factory(_options),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { Request = { Headers = { UserAgent = userAgent } } } });

        public AppDbContext CreateContext() => new(_options);

        public async Task<int> SeedWorkspaceAsync()
        {
            await using var db = CreateContext();
            var workspace = new Workspace { Name = "ws" };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync();
            return workspace.WorkspaceId;
        }

        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

        private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
        {
            public AppDbContext CreateDbContext() => new(options);

            public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(CreateDbContext());
        }
    }
}
