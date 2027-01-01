using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// The product files of Branch Activity in all projects, found by their names. A new file with such a name is scanned without a change here; one with another
/// kind of name is not found by itself and belongs into <see cref="Own"/>.
/// </summary>
internal static class BranchActivitySource
{
    private static readonly string[] Projects = ["GrayMoon.App", "GrayMoon.Application", "GrayMoon.Common", "GrayMoon.Worker"];

    private static readonly Regex Own = new(
        "BranchActivity|BranchHistory|Historical|UncommittedChange|GitHistory|GitRevision|CodeSymbol|CodeGraphSymbol|RevisionComparison|RevisionImage|RevisionAsset"
        + "|BranchRangeResolver|WorkingTreeDiff|WorkingTreeFingerprint|GitFileStamps|GitCommonFolderWatchers|WorkspaceGitChangesListening|PendingFiles|ChangesPageMode|GitChangesModeToggle"
        + @"|WorkspaceGitContextCommit|WorkspaceGitChanges\.(?:Mode|Activity)\.|Components/Changes/|wwwroot/js/activity/|wwwroot/css/branch-activity",
        RegexOptions.Compiled);

    /// <summary>One file of each part. When one is not found, the scan looks at the wrong place.</summary>
    private static readonly string[] Parts =
    [
        "GrayMoon.App/Components/BranchActivity/BranchActivityView.razor",
        "GrayMoon.App/Components/Changes/ChangesPanel.razor",
        "GrayMoon.App/Components/GitChanges/HistoricalChangesView.razor.cs",
        "GrayMoon.App/Components/Pages/WorkspaceGitChanges.Mode.cs",
        "GrayMoon.App/Services/BranchActivity/BranchActivityBridge.cs",
        "GrayMoon.App/Services/BranchHistory/BranchHistoryStore.cs",
        "GrayMoon.App/Services/GitChanges/UncommittedChangesReadService.cs",
        "GrayMoon.App/Services/GitChanges/WorkspaceGitChangesListening.cs",
        "GrayMoon.App/wwwroot/js/activity/activity-state.js",
        "GrayMoon.Application/BranchActivity/IWorkspaceBranchActivityQueries.cs",
        "GrayMoon.Common/Git/GitHistoryModels.cs",
        "GrayMoon.Worker/Services/GitChanges/GitRevisionReader.cs",
        "GrayMoon.Worker/Services/UncommittedChangeReader.cs",
    ];

    /// <summary>Path from <c>src</c> with forward slashes, and the text. <paramref name="alsoNamed"/>: more files, by their path.</summary>
    public static List<(string Path, string Text)> Files(string? alsoNamed = null)
    {
        var src = System.IO.Path.Combine(ConventionSource.RepositoryRoot(), "src");
        var files = Projects
            .SelectMany(p => ConventionSource.Files(System.IO.Path.Combine(src, p), ".cs", ".razor", ".js", ".css"))
            .Select(f => (Path: System.IO.Path.GetRelativePath(src, f).Replace('\\', '/'), File: f))
            .Where(f => Own.IsMatch(f.Path) || (alsoNamed is not null && Regex.IsMatch(f.Path, alsoNamed)))
            .Select(f => (f.Path, File.ReadAllText(f.File)))
            .ToList();
        var missing = Parts.Except(files.Select(f => f.Path)).ToList();
        Assert.True(missing.Count == 0, "The scan does not find these files of Branch Activity; correct its names: " + string.Join(", ", missing));
        return files;
    }
}
