using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Ai;
using GrayMoon.App.Services.Security;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.Mcp;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// The Host tab of the Worker page follows the Cursor choice of Settings: with Cursor Agent chosen the missing tool is
/// Cursor Agent, which GrayMoon does not install, so Install Now must not install the Grok a company may block.
/// </summary>
public sealed class WorkerPageCursorCliTests
{
    private const string GrokInstallCommand = HostPrerequisiteInstallCommands.CursorAgent;

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://localhost/", "http://localhost/worker");
    }

    /// <summary>GrayMoon Desktop, which takes the install request.</summary>
    private sealed class DesktopBridge : IJSRuntime
    {
        public List<string[]> InstallRequests { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "graymoonDesktopBridge.postCommand")
                return ValueTask.FromResult<TValue>(default!);
            InstallRequests.Add((string[])args![1]!.GetType().GetProperty("prerequisites")!.GetValue(args[1])!);
            return ValueTask.FromResult((TValue)(object)true);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SyncStateTestContext Context { get; init; }
        public required AsyncServiceScope Scope { get; init; }
        public required ComponentTestRenderer Page { get; init; }
        public required DesktopBridge Desktop { get; init; }
        public required DirectoryInfo Folder { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await Scope.DisposeAsync();
            await Context.DisposeAsync();
            Folder.Delete(recursive: true);
        }
    }

    /// <summary>The Host tab in GrayMoon Desktop, with every tool there but the ones named here.</summary>
    private static async Task<Fixture> StartAsync(string? choice, string? cursorVersion = null, string? codexVersion = "0.98.0")
    {
        var desktop = new DesktopBridge();
        var folder = Directory.CreateTempSubdirectory("gm-worker-page-");
        var context = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            McpCeilingSettingsTests.AddSettingsPage(services, desktop);
            services.AddSingleton<NavigationManager, Navigation>();
            services.AddScoped<IToastService, ToastService>();
            services.AddScoped<HostPrerequisiteInstallService>();
            services.AddScoped<HostPrerequisiteRequirementsProvider>();
            services.AddScoped<WorkerInstallService>();
            services.AddScoped<WorkerRestartService>();
            services.AddSingleton<IWorkerSecretSeenStore, DbWorkerSecretSeenStore>();
            services.AddSingleton(provider => new WorkerSecretService(
                Path.Combine(folder.FullName, "worker.secret"), provider.GetRequiredService<IWorkerSecretSeenStore>(), NullLogger<WorkerSecretService>.Instance));
            services.AddSingleton<WorkerPairingService>();
            services.AddSingleton<ITokenProtector, TestTokenProtector>();
            services.AddSingleton<AgentEnvironmentStore>();
            services.AddSingleton<IComponentActivator>(new StubbingComponentActivator(typeof(LoadingOverlay)));
        });
        context.WorkerBridge.Respond("GetHostInfo", new
        {
            dotnetVersion = "10.0.100",
            gitVersion = "2.47.0",
            gitVersionToolVersion = "5.12.0",
            codeGraphVersion = "1.6.7",
            claudeVersion = "2.1.0",
            codexVersion,
            cursorAgentVersion = cursorVersion,
        });
        context.Resolve<WorkerConnectionTracker>().OnWorkerConnected("worker");

        var scope = context.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceOpenInRecentTools>().InDesktopWebView = true;
        await scope.ServiceProvider.GetRequiredService<AppSettingRepository>().SetValueAsync("OpenIn.WindowsApp.cursor", choice);
        var fixture = new Fixture { Context = context, Scope = scope, Page = new ComponentTestRenderer(scope.ServiceProvider), Desktop = desktop, Folder = folder };
        await fixture.Page.RenderAsync<Components.Pages.Worker>();
        await fixture.Page.HtmlWhenAsync(h => h.Contains(">GitVersion<", StringComparison.Ordinal));
        return fixture;
    }

    [Fact]
    public async Task A_missing_Cursor_Agent_that_was_chosen_is_named_and_not_offered_for_install()
    {
        await using var f = await StartAsync("cursorAgent");
        var html = await f.Page.HtmlAsync();

        Assert.Contains(">Cursor Agent</span>", html);
        Assert.Contains("Cursor Agent is optional: it is only needed to write AI text with Cursor Agent. GrayMoon does not install it.", html);
        Assert.DoesNotContain("Grok Build</span>", html);
        Assert.DoesNotContain("Grok Build is optional", html);
        Assert.DoesNotContain(GrokInstallCommand, html);
        Assert.DoesNotContain("Install Now", html);
        Assert.Contains("Restart the Worker after an AI agent is installed", html);
    }

    [Fact]
    public async Task Install_Now_leaves_the_chosen_Cursor_Agent_out()
    {
        await using var f = await StartAsync("cursorAgent", codexVersion: null);

        await f.Page.ClickAsync("Install Now");

        Assert.Equal([HostPrerequisiteIds.Codex], Assert.Single(f.Desktop.InstallRequests));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cli")]
    [InlineData("app")]
    public async Task Any_other_choice_still_offers_Grok_Build(string? choice)
    {
        await using var f = await StartAsync(choice);
        var html = await f.Page.HtmlAsync();
        Assert.Contains(">Grok Build</span>", html);
        Assert.Contains("Grok Build is optional: it is only needed to write AI text with Grok Build.", html);
        Assert.Contains(GrokInstallCommand, html);

        await f.Page.ClickAsync("Install Now");

        Assert.Equal([HostPrerequisiteIds.CursorAgent], Assert.Single(f.Desktop.InstallRequests));
    }

    [Fact]
    public async Task An_installed_Cursor_Agent_that_was_chosen_shows_its_version_under_its_name()
    {
        await using var f = await StartAsync("cursorAgent", cursorVersion: "2026.01.02-abc");
        var html = await f.Page.HtmlAsync();

        Assert.Contains(">Cursor Agent</span>", html);
        Assert.Contains("2026.01.02-abc", html);
        Assert.Contains("All prerequisites are installed.", html);
    }
}
