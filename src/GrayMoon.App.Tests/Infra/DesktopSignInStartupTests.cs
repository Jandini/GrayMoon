using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Ui;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Infra;

/// <summary>
/// Settings: "Start GrayMoon when I sign in" asks GrayMoon Desktop over the WebView2 bridge, and the removed
/// terminal colour setting is deleted from the database.
/// </summary>
public sealed class DesktopSignInStartupTests
{
    [Fact]
    public async Task Get_sends_the_command_and_returns_the_state_Desktop_reports()
    {
        var script = new FakeBridge();
        var client = CreateClient(script, new ManualClock());

        var reply = client.GetAsync();
        Assert.Equal("GetSignInStartup", script.PostedCommand);
        Assert.Equal("OnSignInStartupResult", script.RegisteredMethod);

        await client.OnSignInStartupResult(script.PostedId!, true, null,
            new DesktopSignInStartupWireState { Status = "TurnedOffInWindows", StartsAnotherCopy = true });

        Assert.Equal(new DesktopSignInStartupReply(true, null, DesktopSignInStartupStatus.TurnedOffInWindows, true), await reply);
    }

    [Fact]
    public async Task Set_carries_the_requested_state_and_a_failure_keeps_Desktops_reason()
    {
        var script = new FakeBridge();
        var client = CreateClient(script, new ManualClock());

        var reply = client.SetAsync(true);
        Assert.Equal("SetSignInStartup", script.PostedCommand);
        Assert.Equal(true, script.PostedPayload?.GetType().GetProperty("enabled")?.GetValue(script.PostedPayload));

        await client.OnSignInStartupResult(script.PostedId!, false, "Windows refused the change: denied",
            new DesktopSignInStartupWireState { Status = "Off" });

        Assert.Equal(new DesktopSignInStartupReply(false, "Windows refused the change: denied", DesktopSignInStartupStatus.Off, false), await reply);
    }

    [Fact]
    public async Task A_reply_for_another_request_is_ignored()
    {
        var script = new FakeBridge();
        var client = CreateClient(script, new ManualClock());

        var reply = client.GetAsync();
        await client.OnSignInStartupResult("someone-else", true, null, new DesktopSignInStartupWireState { Status = "On" });

        Assert.False(reply.IsCompleted);
    }

    [Fact]
    public async Task No_bridge_is_reported_and_does_not_wait()
    {
        var client = CreateClient(new FakeBridge { Posts = false }, new ManualClock());

        var reply = await client.GetAsync();

        Assert.False(reply.Success);
        Assert.Null(reply.Status);
        Assert.Equal("GrayMoon Desktop is not available.", reply.Message);
    }

    [Fact]
    public async Task Desktop_that_never_answers_ends_in_a_timeout_and_frees_the_client()
    {
        var script = new FakeBridge();
        var clock = new ManualClock();
        var client = CreateClient(script, clock);

        var reply = client.GetAsync();
        clock.Advance(DesktopSignInStartupClient.ReplyTimeout);

        var result = await reply;
        Assert.False(result.Success);
        Assert.Equal(DesktopSignInStartupClient.NoAnswerMessage, result.Message);
        Assert.Contains("graymoonDesktopBridge.unregisterPending", script.Calls);

        // The next request is not refused as "still in progress".
        var next = client.GetAsync();
        await client.OnSignInStartupResult(script.PostedId!, true, null, new DesktopSignInStartupWireState { Status = "Off" });
        Assert.True((await next).Success);
    }

    [Fact]
    public async Task A_second_request_while_one_is_open_is_refused()
    {
        var client = CreateClient(new FakeBridge(), new ManualClock());

        _ = client.GetAsync();
        var second = await client.SetAsync(true);

        Assert.False(second.Success);
        Assert.Equal("A change is still in progress.", second.Message);
    }

    [Fact]
    public async Task A_state_this_version_does_not_know_is_a_failure()
    {
        var script = new FakeBridge();
        var client = CreateClient(script, new ManualClock());

        var reply = client.GetAsync();
        await client.OnSignInStartupResult(script.PostedId!, true, null, new DesktopSignInStartupWireState { Status = "Paused" });

        var result = await reply;
        Assert.False(result.Success);
        Assert.Null(result.Status);
    }

    [Fact]
    public async Task Strict_step_25_deletes_only_the_terminal_colour_setting()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        db.Settings.Add(new Setting { Key = "Terminal.ColorScheme", Value = "Green" });
        db.Settings.Add(new Setting { Key = AppSettingRepository.TerminalTransparentBackdropKey, Value = "false" });
        await db.SaveChangesAsync();

        var step = Migrations.StrictSteps.Single(s => s.Version == 25);
        await step.Action(db);
        await step.Action(db);

        db.ChangeTracker.Clear();
        var keys = await db.Settings.AsNoTracking().Select(s => s.Key).ToListAsync();
        Assert.Equal([AppSettingRepository.TerminalTransparentBackdropKey], keys);
    }

    [Fact]
    public async Task Show_command_log_has_one_default_when_nothing_is_stored()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();

        // The layout read true and the Settings page read false for a database without the row.
        Assert.True(await new AppSettingRepository(db).GetTerminalShowByDefaultAsync());
    }

    private static DesktopSignInStartupClient CreateClient(FakeBridge script, TimeProvider clock) =>
        new(script, clock, NullLogger<DesktopSignInStartupClient>.Instance);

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
