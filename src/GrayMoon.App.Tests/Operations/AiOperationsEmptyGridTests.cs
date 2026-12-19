using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// When Recent is empty the Agents grid shows a robot. That icon was painted with the blue
/// <c>--info</c> color; it is gray, like the Documents empty icon.
/// </summary>
public sealed class AiOperationsEmptyGridTests
{
    private static readonly string Styles = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "AiOperations.razor.css"));

    private static readonly string Markup = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "AiOperations.razor"));

    [Fact]
    public void The_empty_Recent_grid_shows_a_gray_robot()
    {
        Assert.Contains("class=\"ai-ops-empty\"", Markup);
        Assert.Contains("bi bi-robot", Markup);

        var start = Styles.IndexOf(".ai-ops-table.table tbody td.ai-ops-empty > .bi {", StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected the empty-grid robot rule in AiOperations.razor.css.");
        var rule = Styles[start..Styles.IndexOf('}', start)];

        Assert.Contains("color: var(--text-muted)", rule);
        Assert.DoesNotContain("--info", rule);
    }
}
