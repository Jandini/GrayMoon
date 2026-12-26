using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the map shows at this moment and what is selected on it, in words.</summary>
public sealed partial class BranchActivityInspector(WorkerNoticeService workerNotice)
{
    [Parameter, EditorRequired] public BranchActivityReport Report { get; set; } = new();
    [Parameter, EditorRequired] public BranchActivityScript Script { get; set; } = null!;
    [Parameter, EditorRequired] public WorkspaceFeatureContextId ContextId { get; set; }

    /// <summary>Whether the histories can change now; null while that is not known.</summary>
    [Parameter] public BranchActivityMonitoring? Monitoring { get; set; }

    /// <summary>Reads the history of a repository again.</summary>
    [Parameter] public EventCallback<int> OnRefresh { get; set; }

    private BranchActivitySideCommits? _side;
    private (int, string)? _sideOf;
    private (int, string)? _selected;
    private string _openProblem = "";
    private bool _isOpening;

    protected override void OnParametersSet()
    {
        (int, string)? sideOf = Report.Moment is { } moment ? (moment.RepositoryId, moment.Sha) : null;
        if (_sideOf != sideOf)
        {
            _sideOf = sideOf;
            _side = null;
        }

        (int, string)? selected = Report.Selection is { } s ? (s.RepositoryId, s.Path) : null;
        if (_selected == selected)
            return;
        _selected = selected;
        _openProblem = "";
        _isOpening = false;
    }

    private Task ReviewAsync(int repositoryId, string sha) => Script.RunAsync("review", repositoryId, sha);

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

    private async Task OpenAsync(BranchActivitySelection selection)
    {
        // The untouched files are read from the checkout.
        if (workerNotice.RefuseIfUnavailable())
            return;
        _isOpening = true;
        _openProblem = "";
        var problem = await Script.OpenFolderAsync(selection.RepositoryId, selection.Path);
        if (_selected != (selection.RepositoryId, selection.Path))
            return;
        _openProblem = problem;
        _isOpening = false;
    }

    private static string Merge(BranchActivityCommit commit) => commit.IsIntegration ? ", brings in the parent branch" : commit.IsMerge ? ", a merge" : "";

    private static IEnumerable<(string Name, string? Value)> Facts(BranchActivityRepositoryInfo about, BranchActivityMonitoring? monitoring)
    {
        yield return ("History", BranchActivityText.State(about.State));
        // Without an answer yet there is nothing to say about how much of the branch is there.
        yield return ("Coverage", BranchActivityText.Coverage(about.Coverage));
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
