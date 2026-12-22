using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.App.Services.AgentSkills;
using GrayMoon.App.Services.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// GrayMoon's own agent skills: the templates match the tool catalog, and the shipped package is whole, written for
/// this MCP tool contract and copied next to the App for GrayMoon Desktop to install.
/// </summary>
public sealed partial class AgentSkillsTests
{
    [GeneratedRegex(@"\bgm_[a-z_]+\b")]
    private static partial Regex ToolName();

    [GeneratedRegex(@"`([a-z][A-Za-z0-9]*)`")]
    private static partial Regex ArgumentName();

    [GeneratedRegex(@"^---\nname: (?<name>[a-z0-9-]+)\ndescription: (?<description>[^\n]+)\nmetadata:\n  graymoon-bundle: ""(?<bundle>\d+)""\n---\n")]
    private static partial Regex Frontmatter();

    /// <summary>Output fields and words a skill may quote that are not tool arguments.</summary>
    private static readonly HashSet<string> NotArguments = ["nextAction", "coverage", "state", "readOnly", "workspaceRepository", "passed", "unknown", "none"];

    [Fact]
    public async Task Every_template_has_standard_frontmatter_and_names_only_real_tools_and_arguments()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var scope = server.Services.CreateAsyncScope();
        var tools = McpToolCatalog.Tools(scope.ServiceProvider).Select(t => t.Definition).ToList();
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var arguments = tools.SelectMany(t => t.Input.Properties.Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            ["graymoon-changes", "graymoon-ci", "graymoon-feature", "graymoon-merge", "graymoon-operation-recovery", "graymoon-publish", "graymoon-workspace"],
            AgentSkillBundle.Templates.Select(t => t.Name));
        foreach (var template in AgentSkillBundle.Templates)
        {
            var front = Frontmatter().Match(template.Content);
            Assert.True(front.Success, $"{template.Name}: frontmatter");
            Assert.Equal(template.Name, front.Groups["name"].Value);
            Assert.InRange(front.Groups["description"].Value.Length, 40, 400);
            Assert.DoesNotContain('\r', template.Content);
            Assert.All(template.Content, c => Assert.True(c < 128, $"{template.Name}: non-ASCII character"));
            // A size budget (an estimate: about 4 characters a token), so a skill stays a short guide.
            Assert.True(template.Content.Length <= 1600, $"{template.Name}: {template.Content.Length} characters");
            Assert.DoesNotMatch(@"gmcp_|Bearer [A-Za-z0-9]|[A-Za-z0-9+/]{40,}", template.Content);

            foreach (Match tool in ToolName().Matches(template.Content))
                Assert.True(toolNames.Contains(tool.Value), $"{template.Name}: unknown tool {tool.Value}");
            foreach (Match argument in ArgumentName().Matches(template.Content))
            {
                var name = argument.Groups[1].Value;
                Assert.True(arguments.Contains(name) || NotArguments.Contains(name), $"{template.Name}: `{name}` is not an argument of any tool");
            }
        }
    }

    [Fact]
    public void Workspace_and_feature_wording_triggers_the_skills_and_one_call_commits_and_pushes()
    {
        string Content(string name) => AgentSkillBundle.Templates.Single(t => t.Name == name).Content;
        string Description(string name) => Frontmatter().Match(Content(name)).Groups["description"].Value;

        Assert.Contains("\"workspace\", \"feature\" and \"workspace feature\"", Description("graymoon-workspace"));
        Assert.Contains("\"feature\"", Description("graymoon-feature"));
        Assert.Contains("\"commit workspace\"", Description("graymoon-changes"));
        Assert.Contains("\"push workspace\"", Description("graymoon-publish"));
        Assert.Contains("never loop over them with git status", Content("graymoon-changes"));
        // From the logs: agents refreshed and pushed again after every commit.
        Assert.Contains("no refresh, no second push", Content("graymoon-changes"));
        Assert.Contains("why a build failed", Description("graymoon-ci"));
    }

    /// <summary>"Wrap the workspace up" is one gm_merge call with wrap: the agent hands the whole job to GrayMoon.</summary>
    [Fact]
    public void Wrap_wording_triggers_the_merge_skill_and_the_agent_passes_only_wrap()
    {
        var content = AgentSkillBundle.Templates.Single(t => t.Name == "graymoon-merge").Content;
        var description = Frontmatter().Match(content).Groups["description"].Value;

        Assert.Contains("\"wrap the workspace (up)\"", description);
        Assert.Contains("\"wrap the feature\"", description);
        Assert.Contains("`gm_merge` with `wrap` true", content);
        Assert.Contains("Pass nothing else.", content);
        // Session report 2026-12-18, section 3: after a refused wrap the agent merged the Workspace repository alone.
        Assert.Contains("never only the Workspace repository", content);
        Assert.Contains("never wrap part of it with single merges", content);
    }

    [Fact]
    public void The_shipped_package_is_whole_and_written_for_this_MCP_tool_contract()
    {
        // The package Desktop installs is the embedded one's twin: Resources/AgentPlugin, pinned by dev/Sync-AgentPlugin.ps1.
        var folder = Path.Combine(RepositoryRoot(), "src", "GrayMoon.App", "Resources", "AgentPlugin");
        using var manifest = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(folder, "graymoon-package.json")));
        var root = manifest.RootElement;

        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        Assert.Equal("graymoon", root.GetProperty("name").GetString());
        Assert.Equal(McpToolContract.Version, root.GetProperty("mcpContract").GetInt32());
        Assert.Equal(McpToolContract.Version, AgentPluginPackageInfo.McpContract);
        Assert.Matches(@"^\d+\.\d+\.\d+$", AgentPluginPackageInfo.Version);
        Assert.Equal(root.GetProperty("version").GetString(), AgentPluginPackageInfo.Version);

        var listed = root.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("sha256").GetString()!);
        var onDisk = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
            .Where(p => p is not "graymoon-package.json" and not "source.json")
            .Order(StringComparer.Ordinal);
        Assert.Equal(listed.Keys.Order(StringComparer.Ordinal), onDisk);
        foreach (var (path, sha) in listed)
        {
            // Byte for byte: a checkout that turned LF into CRLF would fail Desktop's verification (.gitattributes).
            var bytes = System.IO.File.ReadAllBytes(Path.Combine(folder, path));
            Assert.Equal(sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
            Assert.DoesNotContain((byte)'\r', bytes);
        }

        Assert.All(listed.Keys.Where(p => p.StartsWith("skills/", StringComparison.Ordinal)), p => Assert.EndsWith(".md", p));
        Assert.Equal(AgentSkillBundle.Templates.Select(t => $"skills/{t.Name}/SKILL.md"),
            listed.Keys.Where(p => p.StartsWith("skills/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.All(AgentSkillBundle.Templates, t => Assert.Equal(listed[$"skills/{t.Name}/SKILL.md"], t.Sha256));

        using var source = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(folder, "source.json")));
        Assert.Matches("^[0-9a-f]{40}$", source.RootElement.GetProperty("commit").GetString()!);
        Assert.Equal(AgentPluginPackageInfo.Version, source.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public void The_build_copies_the_package_next_to_the_App_for_GrayMoon_Desktop()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "agent-plugin");
        Assert.True(System.IO.File.Exists(Path.Combine(copied, "graymoon-package.json")), copied);
        Assert.True(System.IO.File.Exists(Path.Combine(copied, ".claude-plugin", "plugin.json")));
        Assert.False(System.IO.File.Exists(Path.Combine(copied, "source.json")));
        foreach (var template in AgentSkillBundle.Templates)
            Assert.Equal(template.Content, System.IO.File.ReadAllText(Path.Combine(copied, "skills", template.Name, "SKILL.md")));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(Path.Combine(directory.FullName, "GrayMoon.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("GrayMoon.slnx not found above the test output.");
    }
}
