using System.Text.RegularExpressions;
using GrayMoon.Application.WorkspaceManifest;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Branch Activity changes no shared settings (branch-activity, BA-16). Where the map is, what is open or pinned, the search and the view belong to the
/// person and stay in the storage of the browser; what was read from git is in the App's own database. Nothing of it goes to <c>graymoon.json</c> or
/// another file of the Workspace, where it would be a change to commit. This test reads the sources and fails for a way to such a file.
/// </summary>
public sealed class BranchActivityConfigurationConventionTests
{
    /// <summary>What the page of the map keeps besides.</summary>
    private const string PageMemory = @"WorkspaceGitChanges\.TreeState\.|WorkspaceGitChangesSelectionMemory|wwwroot/js/git-changes-splitter\.js";

    /// <summary>The Worker writes files too. These commands only read.</summary>
    private static readonly string[] ReadingCommands =
        ["CompareGitRevisions", "GetFileContents", "GetGitBranchHistory", "GetGitRevisionFile", "GetGitRevisionFileDiff", "GetGitRevisionTree", "QueryCodeSymbols"];

    /// <summary>Everything the service of the definition can do that is not a question.</summary>
    private static readonly string DefinitionChanges = string.Join('|', typeof(IWorkspaceManifestService).GetMethods()
        .Select(m => m.Name).Distinct().Where(n => !Regex.IsMatch(n, "^(?:Get|Is|Check|Read|Detect|Build)")));

    private static readonly (string Pattern, string What)[] Forbidden =
    [
        (@"graymoon\.json", "names the definition of the Workspace"),
        (@"\bWorkspaceLocalSettings\b", "uses the settings file of the Workspace on this computer"),
        ($@"\.(?:{DefinitionChanges})\s*\(", "changes the definition of the Workspace"),
        (@"\bFile\.(?:Write|Append|Create|Copy|Move|Delete|Replace|OpenWrite|SetAttributes)\w*\s*\(|\bDirectory\.(?:Create|Delete|Move)\w*\s*\(|\bStreamWriter\b|\bFileAccess\.(?:Write|ReadWrite)\b|\bFileMode\.(?!Open\b)\w+", "writes a file"),
        (@"\bWriteRepositoryFile\w*|\bUpdateFileVersions\w*", "writes a file of a repository"),
        (@"\bshow(?:SaveFile|Directory)Picker\b|\bmethod\s*:\s*['""](?!GET\b)\w+|\bsendBeacon\b|\bXMLHttpRequest\b", "sends or saves something past the storage of the browser"),
        (@"\bMap(?:Post|Put|Patch|Delete|Methods)\s*\(", "is a route that takes something to store"),
    ];

    private static readonly Regex Command = new(@"\bWorkerHubMethods\.(?<name>\w+)|\bSendCommandAsync\s*\(\s*""(?<name>\w+)""", RegexOptions.Compiled);

    private static List<string> Violations(string path, string source)
    {
        var text = Regex.Replace(ConventionSource.WithoutLineComments(source), @"@\*.*?\*@|/\*.*?\*/", m => Regex.Replace(m.Value, @"[^\n]", " "), RegexOptions.Singleline);
        return Forbidden.SelectMany(f => Regex.Matches(text, f.Pattern).Select(m => (m.Index, Text: $"{m.Value.Trim()} {f.What}")))
            .Concat(Command.Matches(text).Where(m => !ReadingCommands.Contains(m.Groups["name"].Value)).Select(m => (m.Index, Text: $"{m.Groups["name"].Value} is not known as a command that only reads")))
            .Select(v => $"{path}({ConventionSource.LineOf(text, v.Index)}): {v.Text}")
            .ToList();
    }

    [Fact]
    public void Branch_Activity_writes_no_file_of_the_Workspace()
    {
        var files = BranchActivitySource.Files(PageMemory);
        var violations = files.SelectMany(f => Violations(f.Path, f.Text)).ToList();
        Assert.True(violations.Count == 0,
            "Branch Activity keeps its state in the browser and in the App's database only, never in a file of the Workspace:\n" + string.Join('\n', violations));

        // The commands are found at all, and the map is given the storage of the browser.
        Assert.Contains(files, f => Command.IsMatch(f.Text));
        Assert.Contains("window.localStorage", files.Single(f => f.Path.EndsWith("/activity-host.js", StringComparison.Ordinal)).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("await manifestService.SetCodeGraphEnabledAsync(workspaceId, true);")]
    [InlineData("await manifests.WriteAuthoritativeManifestAsync(workspaceId, token);")]
    [InlineData("var file = Path.Combine(root, \"graymoon.json\");")]
    [InlineData("await File.WriteAllTextAsync(path, positions, token);")]
    [InlineData("using var stream = new FileStream(path, FileMode.Create);")]
    [InlineData("await workerBridge.SendCommandAsync(\n    \"WriteRepositoryFile\", request, token);")]
    [InlineData("await workerBridge.SendCommandAsync(WorkerHubMethods.StageGitChanges, request, token);")]
    [InlineData("window.fetch(url, { method: 'PUT', body: JSON.stringify(state) });")]
    [InlineData("group.MapPost(\"/positions\", SavePositions);")]
    public void The_scan_finds_a_way_to_such_a_file(string planted) => Assert.NotEmpty(Violations("planted.cs", planted));

    [Theory]
    [InlineData("if (await manifestService.GetCodeGraphSwitchAsync(context.WorkspaceId, token) == false)")]
    [InlineData("// graymoon.json is not changed")]
    [InlineData("await db.SaveChangesAsync(token);")]
    [InlineData("storage.setItem(PREFIX + store.name, text);")]
    [InlineData("using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);")]
    [InlineData("await workerBridge.SendCommandAsync(WorkerHubMethods.QueryCodeSymbols, request, token);")]
    public void The_scan_allows_reading_and_the_own_stores(string fine) => Assert.Empty(Violations("planted.cs", fine));
}
