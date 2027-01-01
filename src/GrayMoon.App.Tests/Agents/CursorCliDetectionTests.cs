using GrayMoon.App.Services.Ui;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// A company can block Grok while it is installed, so Grok CLI and Cursor Agent are found separately.
/// </summary>
public sealed class CursorCliDetectionTests
{
    [Theory]
    [InlineData("grok.exe", true, false)]
    [InlineData("cursor-agent.cmd", false, true)]
    [InlineData("grok.cmd,cursor-agent.exe", true, true)]
    [InlineData("agent.exe", false, false)]
    public void Grok_and_cursor_agent_are_found_separately(string onPath, bool grok, bool cursorAgent)
    {
        var folder = Directory.CreateTempSubdirectory("graymoon-open-in-").FullName;
        try
        {
            foreach (var file in onPath.Split(','))
                File.WriteAllText(Path.Combine(folder, file), "");

            Assert.Equal(grok, InstalledOpenInTools.IsCursorCliOnPath("grokCli", folder));
            Assert.Equal(cursorAgent, InstalledOpenInTools.IsCursorCliOnPath("cursorCli", folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
