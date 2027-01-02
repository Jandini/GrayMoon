using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// The files before the first commit of the branch. Nothing has changed there, so every file is the one of the commit that its repository starts from.
/// It reads commits only.
/// </summary>
public sealed class StartViewerSource(int workspaceId, WorkspaceFeatureContextId contextId, IHistoricalChangesReadService reader, HistoricalMarkdownRenderer documents) : IFileViewerSource
{
    public string Name => CommitViewerSource.StartOfTheBranch;
    public bool IsFixed => true;
    public string? Comparison => null;

    /// <summary>Never raised: no list asks here again.</summary>
    public event Action<int>? Renewed
    {
        add { }
        remove { }
    }

    public Task<ViewerNews?> FindNewsAsync(ViewerFile file, string? readAt, CancellationToken cancellationToken) => Task.FromResult<ViewerNews?>(null);

    public async Task<ViewerAnswer<ViewerDocument>> OpenAsync(ViewerFile file, bool isRetry, CancellationToken cancellationToken)
    {
        var start = await reader.OpenStartAsync(workspaceId, contextId, file.RepositoryId, cancellationToken);
        return start switch
        {
            { Value: { } moment } => await CommitViewerSource.WithoutChanges(moment, reader, documents).OpenAsync(file, isRetry, cancellationToken),
            { Outcome: HistoricalOutcome.FileMissing } => new(HistoricalOutcome.FileMissing, Error: CommitViewerSource.NotInThisCommit),
            { Outcome: HistoricalOutcome.NotFound } => new(HistoricalOutcome.FileMissing, Error: "Not known at the start of the branch"),
            _ => new(start.Outcome, Error: start.Error),
        };
    }
}
