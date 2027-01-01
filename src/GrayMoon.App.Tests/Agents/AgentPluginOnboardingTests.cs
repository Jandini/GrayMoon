using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Tests.Conventions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Agents;

/// <summary>"Plugin for AI tools" (on no page now): guidance to each tool's own plugin manager, and nothing that manages a plugin.</summary>
public sealed class AgentPluginOnboardingTests
{
    private sealed class Clipboard : IJSRuntime
    {
        public string? Text { get; private set; }
        public bool Refuses { get; init; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("navigator.clipboard.writeText", identifier);
            if (Refuses)
                throw new JSException("Write permission denied.");
            Text = (string?)args![0];
            return ValueTask.FromResult<TValue>(default!);
        }
    }

    private sealed class RecordingToasts : IToastService
    {
#pragma warning disable CS0067
        public event Action? OnShow;
#pragma warning restore CS0067
        public List<string> Errors { get; } = [];
        public string? Message => null;
        public bool IsVisible => false;
        public bool IsError => false;
        public bool IsWarning => false;
        public long ShownId => 0;
        public IReadOnlyList<ToastItem> Toasts => [];
        public void Dismiss(long id) { }
        public void Show(string message) { }
        public void ShowError(string message) => Errors.Add(message);
        public void ShowWarning(string message) { }
        public void Hide() { }
    }

    private static async Task<(string Html, RecordingToasts Toasts)> RenderAsync(Clipboard clipboard, bool servesMcp = true, string? copy = null)
    {
        var toasts = new RecordingToasts();
        var services = new ServiceCollection().AddSingleton<IJSRuntime>(clipboard).AddSingleton<IToastService>(toasts);
        if (servesMcp)
            services.AddSingleton<McpEndpointRegistration>();
        await using var provider = services.BuildServiceProvider();
        await using var page = new ComponentTestRenderer(provider);
        await page.RenderAsync<AgentPluginOnboarding>();
        if (copy is not null)
            await page.ClickLabelledAsync("Copy: " + copy);
        return (await page.HtmlAsync(), toasts);
    }

    [Fact]
    public async Task Every_connected_AI_tool_has_a_closed_guide_with_its_commands_and_official_links()
    {
        var (html, _) = await RenderAsync(new Clipboard());

        Assert.Equal(["Claude Code", "Codex", "Grok Build", "Cursor"], AgentPluginGuides.All.Select(g => g.Name));
        Assert.DoesNotContain("<details open", html);
        Assert.Contains($"href=\"{AgentPluginGuides.SourceUrl}\"", html);
        foreach (var guide in AgentPluginGuides.All)
        {
            Assert.Contains($">{guide.Name}</span>", html);
            Assert.Contains($"href=\"{guide.GuideUrl}\"", html);
            Assert.StartsWith("https://", guide.GuideUrl);
            Assert.True(File.Exists(Path.Combine(ConventionSource.AppDirectory, "wwwroot", guide.IconSrc)), guide.IconSrc);
            Assert.Contains(guide.Install, s => s.Command is not null);
            Assert.Contains(guide.Update, s => s.Command is not null);
            Assert.All(guide.Install.Concat(guide.Update).Where(s => s.Command is not null), s => Assert.Contains($">{s.Command}</code>", html));
        }
    }

    /// <summary>The names in GrayMoon.Skills (.claude-plugin/marketplace.json): a typo here is a command that fails for everyone.</summary>
    [Fact]
    public void The_commands_name_the_published_repository_marketplace_and_plugin()
    {
        Assert.Equal(
        [
            "claude plugin marketplace add Jandini/GrayMoon.Skills",
            "claude plugin install graymoon@graymoon-skills",
            "codex plugin marketplace add Jandini/GrayMoon.Skills",
            "codex plugin add graymoon@graymoon-skills",
            "grok plugin install Jandini/GrayMoon.Skills --trust",
            "git clone https://github.com/Jandini/GrayMoon.Skills \"$HOME/.cursor/plugins/local/graymoon\"",
        ], AgentPluginGuides.All.SelectMany(g => g.Install).Where(s => s.Command is not null).Select(s => s.Command));
    }

    [Fact]
    public async Task Copy_puts_exactly_the_command_on_the_clipboard_and_says_when_it_could_not()
    {
        const string command = "claude plugin install graymoon@graymoon-skills";
        var clipboard = new Clipboard();

        var (_, copied) = await RenderAsync(clipboard, copy: command);
        Assert.Equal(command, clipboard.Text);
        Assert.Empty(copied.Errors);

        var (_, refused) = await RenderAsync(new Clipboard { Refuses = true }, copy: command);
        Assert.Equal(["Could not copy to clipboard."], refused.Errors);
    }

    [Fact]
    public async Task Without_an_MCP_endpoint_there_is_nothing_to_guide_to()
    {
        var (html, _) = await RenderAsync(new Clipboard(), servesMcp: false);

        Assert.Equal(string.Empty, html.Trim());
    }

    /// <summary>The card is hidden for now (it did not fit a small window); the component stays for a later place.</summary>
    [Fact]
    public void Home_does_not_show_the_guides_and_the_App_ships_no_skill()
    {
        Assert.DoesNotContain("<AgentPluginOnboarding", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "Home.razor")));
        Assert.Empty(ConventionSource.Files(ConventionSource.AppDirectory, "SKILL.md"));
        Assert.DoesNotContain(typeof(Settings).Assembly.GetManifestResourceNames(), n => n.Contains("skill", StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "agent-plugin")));
    }
}
