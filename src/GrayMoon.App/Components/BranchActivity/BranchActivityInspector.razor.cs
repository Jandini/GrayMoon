using GrayMoon.App.Services.BranchActivity;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the map shows at this moment and what is selected on it, in words.</summary>
public sealed partial class BranchActivityInspector
{
    [Parameter, EditorRequired] public BranchActivityReport Report { get; set; } = new();
    [Parameter, EditorRequired] public BranchActivityScript Script { get; set; } = null!;

    /// <summary>Whether the histories can change now; null while that is not known.</summary>
    [Parameter] public BranchActivityMonitoring? Monitoring { get; set; }

    /// <summary>The file that the viewer shows, or null while the map is shown.</summary>
    [Parameter] public (int RepositoryId, string Path)? OpenFile { get; set; }

    /// <summary>A file of the commit was clicked.</summary>
    [Parameter] public EventCallback<BranchActivityFileClick> OnFile { get; set; }

    /// <summary>Reads the history of a repository again.</summary>
    [Parameter] public EventCallback<int> OnRefresh { get; set; }

    private BranchActivitySideCommits? _side;
    private (int, string)? _sideOf;

    protected override void OnParametersSet()
    {
        (int, string)? sideOf = Report.Moment is { } moment ? (moment.RepositoryId, moment.Sha) : null;
        if (_sideOf != sideOf)
        {
            _sideOf = sideOf;
            _side = null;
        }
    }

    /// <summary>The page lists its files, and not those of the merge.</summary>
    private bool IsShown(BranchActivitySideCommit side) => Report.Stop.Moment?.Sha == side.Sha;

    private Task ToggleSideAsync(BranchActivityCommit commit)
    {
        if (_side is null)
            return ReadSideAsync(commit, false);
        _side = null;
        return Task.CompletedTask;
    }

    private async Task ReadSideAsync(BranchActivityCommit commit, bool more)
    {
        var side = await Script.SideCommitsAsync(commit.RepositoryId, commit.Sha, more);
        if (_sideOf == (commit.RepositoryId, commit.Sha))
            _side = side;
    }

    private static string Merge(BranchActivityCommit commit) => commit.IsIntegration ? ", brings in the parent branch" : commit.IsMerge ? ", a merge" : "";

    private static IEnumerable<(string Name, string? Value)> Facts(BranchActivityRepositoryInfo about, BranchActivityMonitoring? monitoring)
    {
        yield return ("History", BranchActivityText.State(about.State));
        // Without an answer yet there is nothing to say about how much of the branch is there.
        // A row that was stored before its repository could not be read has the coverage of then: the failure and its reason say more.
        yield return ("Coverage", about is { State: "Failed", Coverage: "Unavailable" } ? null : BranchActivityText.Coverage(about.Coverage));
        yield return ("Range", BranchActivityText.Range(about));
        yield return ("Reason", BranchActivityText.Reason(about, monitoring));
        yield return ("Branch", about.Branch);
        if (about.CommitCount > 0)
            yield return ("Commits", $"{about.CommitsShown} of {about.CommitCount}{(about.SideCount > 0 ? $", and {about.SideCount} merged" : "")}");
        yield return ("Depends on", string.Join(", ", about.DependsOn));
        // Edits are about now. At an earlier moment they are not mentioned at all.
        if (about.IsLive)
            yield return ("Not committed", about.PendingCount is { } count ? BranchActivityText.Count(count, "file", "files") : "Status unknown");
    }
}
