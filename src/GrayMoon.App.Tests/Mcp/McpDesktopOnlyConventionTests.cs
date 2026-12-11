using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// Release check (plan phase 8): a Docker App has no MCP endpoint, no MCP server and writes no skill files. The
/// endpoint, the SDK server and the skills updater are registered only inside <c>if (isDesktopMode)</c> blocks of
/// Program.cs; the runtime check (non-Desktop App answers 404 on /mcp) is recorded in the build log.
/// </summary>
public sealed class McpDesktopOnlyConventionTests
{
    [Theory]
    [InlineData("app.MapGrayMoonMcp(")]
    [InlineData("AddGrayMoonMcpServer(")]
    [InlineData("AddGrayMoonAgentSkillsUpdater(")]
    public void A_desktop_only_registration_appears_only_inside_an_isDesktopMode_block(string call)
    {
        var source = ConventionSource.WithoutLineComments(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Program.cs")));
        var blocks = Regex.Matches(source, @"if \(isDesktopMode\)\s*\{")
            .Select(m => (Start: m.Index + m.Length - 1, End: m.Index + m.Length - 1 + ConventionSource.Balanced(source, m.Index + m.Length - 1, '{', '}').Length))
            .ToList();

        var uses = Regex.Matches(source, Regex.Escape(call)).Select(m => m.Index).ToList();

        Assert.NotEmpty(uses);
        foreach (var index in uses)
        {
            Assert.True(
                blocks.Any(b => index > b.Start && index < b.End),
                $"{call} at line {ConventionSource.LineOf(source, index)} is outside an if (isDesktopMode) block");
        }
    }
}
