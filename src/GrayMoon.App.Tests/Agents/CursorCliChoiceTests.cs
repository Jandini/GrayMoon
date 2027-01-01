using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Ai;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Common.Ai;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// The Cursor choice of Settings reaches every host check, because a check starts the CLI to read its version: a person
/// who chose Cursor Agent has a company that blocks Grok.
/// </summary>
public sealed class CursorCliChoiceTests
{
    private static Task<SyncStateTestContext> CreateAsync() =>
        SyncStateTestContext.CreateAsync(configureServices: services => services.AddScoped<AgentOpenInPreferences>());

    private static async Task StoreAsync(SyncStateTestContext ctx, string? value)
    {
        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppSettingRepository>().SetValueAsync("OpenIn.WindowsApp.cursor", value);
    }

    private static async Task ChooseAsync(SyncStateTestContext ctx, string providerId, string way)
    {
        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AgentOpenInPreferences>().SetAsync(providerId, way);
    }

    private static string? CliOf(object args) => ManifestTestFixture.ToJson(args).GetProperty("cursorCliName").GetString();

    private static object HostInfo(object args) => new
    {
        userProfilePath = "/home/dev",
        aiProviders = new[] { new { providerId = "cursor", isInstalled = true, version = (CliOf(args) ?? "any") + " 1.0", hasNoTools = false } },
    };

    private static async Task<string?> CursorVersionAsync(SyncStateTestContext ctx)
    {
        var query = await ctx.Resolve<HostInfoCache>().GetAsync(ctx.WorkerBridge, refresh: false, CancellationToken.None);
        return query.Read!.AiProviders.Single(p => p.ProviderId == AiProviderIds.Cursor).Version;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("false", null)]
    [InlineData("true", null)]
    [InlineData("app", null)]
    [InlineData("cli", "grok")]
    [InlineData("cursorAgent", "cursor-agent")]
    public async Task Every_host_check_names_the_cli_of_the_stored_choice(string? stored, string? cli)
    {
        await using var ctx = await CreateAsync();
        await StoreAsync(ctx, stored);
        var asked = new List<string?>();
        ctx.WorkerBridge.Respond("GetHostInfo", args => { asked.Add(CliOf(args)); return new WorkerCommandResponse(true, HostInfo(args), null); });

        await CursorVersionAsync(ctx);
        await using var scope = ctx.CreateScope();
        // Settings asks for the default Feature folder with the same command.
        await scope.ServiceProvider.GetRequiredService<WorkspaceService>().TryGetWorkerDefaultFeatureStorageRootAsync();

        Assert.Equal([cli, cli], asked);
    }

    [Fact]
    public async Task A_new_cursor_choice_asks_the_worker_again_and_another_agents_choice_does_not()
    {
        await using var ctx = await CreateAsync();
        var checks = 0;
        ctx.WorkerBridge.Respond("GetHostInfo", args => { checks++; return new WorkerCommandResponse(true, HostInfo(args), null); });
        Assert.Equal("any 1.0", await CursorVersionAsync(ctx));

        await ChooseAsync(ctx, "claude", "app");
        await CursorVersionAsync(ctx);
        Assert.Equal(1, checks);

        await ChooseAsync(ctx, "cursor", "cursorAgent");
        Assert.Equal("cursor-agent 1.0", await CursorVersionAsync(ctx));
        await CursorVersionAsync(ctx);
        Assert.Equal(2, checks);
    }

    /// <summary>The check that was running when the choice was saved looked at the other CLI, so its answer is neither kept nor returned.</summary>
    [Fact]
    public async Task A_check_that_was_running_when_the_choice_was_saved_asks_again()
    {
        await using var ctx = await CreateAsync();
        var checks = 0;
        ctx.WorkerBridge.RespondAsync("GetHostInfo", async (args, _) =>
        {
            if (++checks == 1)
                await ChooseAsync(ctx, "cursor", "cursorAgent");
            return new WorkerCommandResponse(true, HostInfo(args), null);
        });

        Assert.Equal("cursor-agent 1.0", await CursorVersionAsync(ctx));
        Assert.Equal("cursor-agent 1.0", await CursorVersionAsync(ctx));
        Assert.Equal(2, checks);
    }

    /// <summary>
    /// The facts that do not depend on the choice (Git, CodeGraph, the other agents) stay known when the check after a new
    /// choice fails. The Cursor CLI does not: the last answer was about the other one.
    /// </summary>
    [Fact]
    public async Task A_failed_check_after_a_new_choice_keeps_every_fact_but_the_cursor_cli()
    {
        await using var ctx = await CreateAsync();
        var checks = 0;
        ctx.WorkerBridge.Respond("GetHostInfo", _ => ++checks == 2
            ? new WorkerCommandResponse(false, null, "The Worker is restarting.")
            : new WorkerCommandResponse(true, new
            {
                gitVersion = "2.47.0",
                codeGraphVersion = "0.4.0",
                cursorAgentVersion = "grok 1.0",
                aiProviders = new[]
                {
                    new { providerId = "claude", isInstalled = true, version = "2.1.0" },
                    new { providerId = "cursor", isInstalled = true, version = "grok 1.0" },
                },
            }, null));
        Task<HostInfoQuery> CheckAsync() => ctx.Resolve<HostInfoCache>().GetAsync(ctx.WorkerBridge, refresh: false, CancellationToken.None);
        await CheckAsync();
        await ChooseAsync(ctx, "cursor", "cursorAgent");

        var read = (await CheckAsync()).Read;

        Assert.NotNull(read);
        Assert.Equal("2.47.0", read.Versions.GitVersion);
        Assert.True(read.IsCodeGraphInstalled);
        Assert.True(read.AiProviders.Single(p => p.ProviderId == AiProviderIds.Claude).IsInstalled);
        Assert.Null(read.Versions.CursorAgentVersion);
        var cursor = read.AiProviders.Single(p => p.ProviderId == AiProviderIds.Cursor);
        Assert.Equal((false, null, "The Worker is restarting."), (cursor.IsInstalled, cursor.Version, cursor.Problem));

        // The kept answer is not a new one: the next reader asks again.
        Assert.True((await CheckAsync()).Read!.AiProviders.Single(p => p.ProviderId == AiProviderIds.Cursor).IsInstalled);
        Assert.Equal(3, checks);
    }
}
