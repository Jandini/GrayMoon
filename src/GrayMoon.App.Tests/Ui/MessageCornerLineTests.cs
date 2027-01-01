using System.Text.RegularExpressions;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Ui;

/// <summary>The lines of a card in the message corner: their elements, classes, words and tooltips.</summary>
public sealed class MessageCornerLineTests
{
    [Fact]
    public async Task A_card_draws_a_rename_and_a_name_with_a_detail()
    {
        var html = await RenderAsync(
            new CornerLine("old", Owner: "acme", RenamedTo: "new"),
            new CornerLine("gone", "Used by Main, Docs", "acme"));

        Assert.Contains(
            "<div class=\"gm-callout__text\">Text</div>"
            + "<div class=\"gm-corner-lines\">"
            + "<div class=\"gm-corner-line\" title=\"acme / old to new\">"
            + "<span class=\"gm-corner-line__owner\">acme /</span>"
            + "<span class=\"gm-corner-line__old\">old</span>"
            + "<i class=\"bi bi-arrow-right gm-corner-line__arrow\" aria-label=\"renamed to\"></i>"
            + "<span class=\"gm-corner-line__name\">new</span></div>"
            + "<div class=\"gm-corner-line\" title=\"acme / gone: Used by Main, Docs\">"
            + "<span class=\"gm-corner-line__owner\">acme /</span>"
            + "<span class=\"gm-corner-line__name\">gone</span>"
            + "<span class=\"gm-corner-line__detail\">Used by Main, Docs</span></div>"
            + "</div></div>",
            html,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_card_without_lines_has_no_element_for_them()
    {
        var html = await RenderAsync();

        Assert.Contains("<div class=\"gm-callout__text\">Text</div></div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("gm-corner-line", html, StringComparison.Ordinal);
    }

    /// <summary>The corner with one card, without the white space between elements.</summary>
    private static async Task<string> RenderAsync(params CornerLine[] lines)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IFeatureRemovalQueue, NoRemovals>()
            .AddSingleton<IToastService, ToastService>()
            .AddSingleton<MessageCornerService>()
            .AddLogging()
            .AddSingleton<LateMergeFailures>()
            .BuildServiceProvider();
        services.GetRequiredService<MessageCornerService>().Post(new CornerResult("key", MessageSeverity.Warning, "Title", "Text", lines, DateTime.UtcNow));
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<MessageCorner>();
        return Regex.Replace(await page.HtmlAsync(), @">\s+<", "><");
    }

    private sealed class NoRemovals : IFeatureRemovalQueue
    {
        public event Action? Waiting { add { } remove { } }
        public event Action<FeatureRemovalCompleted>? Completed { add { } remove { } }

        public Task<bool> TryEnqueueAsync(WorkspaceFeatureContextId featureContextId, RemoveFeatureOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public bool IsPending(WorkspaceFeatureContextId featureContextId) => false;

        public IReadOnlyList<FeatureRemovalWaiting> ListWaiting() => [];
    }
}
