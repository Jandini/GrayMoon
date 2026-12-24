using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The targeted local refresh of the change tools: one <c>git status</c> per repository through the Worker's read
/// pool (the scan the Git Changes page runs), stored before the answer is built. It fetches nothing and changes no
/// repository, so it needs no Workspace lock, and an agent that just edited a file needs no Workspace sync to see it.
/// </summary>
public sealed class McpLocalScan(IGitChangesWorkspaceScanner scanner, IWorkerBridge worker)
{
    /// <summary>The longest a read waits for the scan; what was stored by then is answered.</summary>
    // Must stay below DatabaseWriteGate.WaitLimit: a scan whose write waits in line ends here as "not read", not as a failed write.
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>What a result suggests for a repository that is still unknown: start the Worker, or simply ask again.</summary>
    public string UnavailableHint => worker.GetUnavailableReason() is null ? "retry" : "start_worker";

    /// <summary>
    /// Scans <paramref name="repositoryIds"/> (null: every repository of the context). False when the Worker cannot be
    /// used, the context is paused (GrayMoon creates or removes its folders) or the scan did not finish in time; the
    /// stored state is then what it was, and never reads as clean.
    /// </summary>
    public async Task<bool> ScanAsync(McpContextRef context, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken)
    {
        if (worker.GetUnavailableReason() is not null)
            return false;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        try
        {
            var outcome = GitChangesScanOutcome.Scanned;
            if (repositoryIds is null)
                outcome = await scanner.ScanWorkspaceAsync(context.Workspace.WorkspaceId, contextId, limit.Token, persistImmediately: true);
            else if (repositoryIds.Count > 0)
                outcome = await scanner.ScanRepositoriesAsync(context.Workspace.WorkspaceId, contextId, repositoryIds, limit.Token, persistImmediately: true);
            return outcome == GitChangesScanOutcome.Scanned;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
