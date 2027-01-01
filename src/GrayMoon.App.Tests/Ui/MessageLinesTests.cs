using System.Text.RegularExpressions;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.Ui;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Ui;

/// <summary>The one component that draws the lines of a message, and the line of a renamed repository.</summary>
public sealed class MessageLinesTests
{
    [Fact]
    public async Task A_rename_is_the_owner_the_old_name_an_arrow_and_the_new_name()
    {
        Assert.Equal(
            "<div class=\"gm-corner-lines\"><div class=\"gm-corner-line\" title=\"acme / old to new\">"
            + "<span class=\"gm-corner-line__owner\">acme /</span>"
            + "<span class=\"gm-corner-line__old\">old</span>"
            + "<i class=\"bi bi-arrow-right gm-corner-line__arrow\" aria-label=\"renamed to\"></i>"
            + "<span class=\"gm-corner-line__name\">new</span></div></div>",
            await RenderAsync(CornerLine.Rename("acme", "old", "new")));
    }

    [Fact]
    public async Task A_name_with_a_detail_has_no_arrow()
    {
        Assert.Equal(
            "<div class=\"gm-corner-lines\"><div class=\"gm-corner-line\" title=\"github: Bad credentials\">"
            + "<span class=\"gm-corner-line__name\">github</span>"
            + "<span class=\"gm-corner-line__detail\">Bad credentials</span></div></div>",
            await RenderAsync(new CornerLine("github", "Bad credentials")));
    }

    [Fact]
    public async Task No_lines_draw_nothing()
    {
        Assert.Equal(string.Empty, await RenderAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_rename_with_a_blank_owner_has_no_owner(string? owner)
    {
        var line = CornerLine.Rename(owner, "old", "new");

        Assert.Equal(new CornerLine("old", RenamedTo: "new"), line);
        Assert.Equal("old to new", line.ToString());
    }

    /// <summary>The HTML of the lines, without the white space between elements.</summary>
    private static async Task<string> RenderAsync(params CornerLine[] lines)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<MessageLines>(new() { [nameof(MessageLines.Lines)] = lines });
        return Regex.Replace(await page.HtmlAsync(), @">\s+<", "><").Trim();
    }
}
