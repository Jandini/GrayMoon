using GrayMoon.App.Components.Pages;

namespace GrayMoon.App.Tests.Operations;

/// <summary>The running tile shows whose step it is, then what it waits for, instead of one cut-off line.</summary>
public sealed class AiOperationsProgressTests
{
    [Theory]
    [InlineData("Edx1.Workspace: waiting for CI on 89e731a0f046 (no check run)", "Edx1.Workspace", "waiting for CI on 89e731a0f046 (no check run)")]
    [InlineData("Wave 4: level 10, 2 pull requests", null, "Wave 4: level 10, 2 pull requests")]
    [InlineData("Working...", null, "Working...")]
    public void A_repository_step_splits_into_the_repository_and_what_it_does(string text, string? step, string detail) =>
        Assert.Equal((step, detail), AiOperations.ProgressParts(text));
}
