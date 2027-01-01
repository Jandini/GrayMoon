using GrayMoon.App.Components.Ai;
using GrayMoon.Application.Ai;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Tests.Agents;

/// <summary>Without a usable AI CLI the provider menu was empty (New Pull Request) or silent about it (Commit).</summary>
public sealed class AiMenuEmptyItemTests
{
    private static AiProviderOption Unavailable(string? version, string problem) =>
        new("claude", "Claude", "icons/claude.svg", false, version, null, true, problem);

    private static async Task<string> RenderAsync(bool workerAvailable, params AiProviderOption[] options)
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<AiMenuEmptyItem>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Menu"] = new AiProviderMenu(options, null, null),
                ["WorkerAvailable"] = workerAvailable,
            }))).ToHtmlString());
    }

    [Fact]
    public async Task With_no_CLI_installed_it_says_so_and_links_to_the_Worker_page()
    {
        var html = await RenderAsync(true, Unavailable(null, "claude was not found on the Worker's PATH."));

        Assert.Contains("No AI agents available", html);
        Assert.Contains("href=\"worker\"", html);
    }

    [Fact]
    public async Task An_installed_CLI_with_a_broken_configuration_shows_its_reason_not_an_install_hint()
    {
        var html = await RenderAsync(true, Unavailable("2.1.0", "Keep one entry."));

        Assert.Contains("Keep one entry.", html);
        Assert.DoesNotContain("Install", html);
    }

    [Fact]
    public async Task Without_the_Worker_it_does_not_ask_to_install_anything()
    {
        var html = await RenderAsync(false, Unavailable(null, "Worker not connected"));

        Assert.Contains("No AI agents available", html);
        Assert.DoesNotContain("Install", html);
        Assert.DoesNotContain("not connected", html);
    }
}
