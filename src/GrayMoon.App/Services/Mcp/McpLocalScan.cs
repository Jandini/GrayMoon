using System.Collections.Concurrent;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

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

    /// <summary>
    /// What a result suggests for repositories that are still unknown: start the Worker, ask again, or ask the user when Git or the Worker answered
    /// with a failure for each of them, because that answer stays the same.
    /// </summary>
    public string HintFor(IEnumerable<McpRepositoryRow> unknown) =>
        worker.GetUnavailableReason() is null
        && unknown.All(r => r.Changes?.LastErrorCode is { } code && !GitChangesScanErrorCodes.IsWithoutAnswer(code))
            ? McpResult.Name(McpNextAction.AskUser)
            : UnavailableHint;

    /// <summary>The same when nothing is known about the repositories: start the Worker, or simply ask again.</summary>
    public string UnavailableHint => worker.GetUnavailableReason() is null ? "retry" : "start_worker";

    /// <summary>
    /// Scans <paramref name="repositoryIds"/> (null: every repository of the context). False when the Worker cannot be
    /// used, the context is paused (GrayMoon creates or removes its folders) or the scan did not finish in time; the
    /// stored state is then what it was, and never reads as clean.
    /// </summary>
    public async Task<bool> ScanAsync(McpContextRef context, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken) =>
        await ReadAsync(context, repositoryIds, cancellationToken) is not null;

    /// <summary>
    /// The same scan for a caller that decides from it: the repositories whose status could not be read, so their stored
    /// state may be old. One that is not on this computer is not among them: it has nothing to read. Null when
    /// <see cref="ScanAsync"/> answers false.
    /// </summary>
    public async Task<IReadOnlySet<int>?> ReadAsync(McpContextRef context, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken)
    {
        if (worker.GetUnavailableReason() is not null)
            return null;

        var unread = new ConcurrentDictionary<int, bool>();
        void OnProgress(GitChangesWorkspaceScanProgress progress)
        {
            if (!progress.Success && progress.ErrorCode != "RepositoryNotFound")
                unread[progress.RepositoryId] = true;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        try
        {
            var outcome = GitChangesScanOutcome.Scanned;
            if (repositoryIds is null)
                outcome = await scanner.ScanWorkspaceAsync(context.Workspace.WorkspaceId, contextId, limit.Token, OnProgress, persistImmediately: true);
            else if (repositoryIds.Count > 0)
                outcome = await scanner.ScanRepositoriesAsync(context.Workspace.WorkspaceId, contextId, repositoryIds, limit.Token, persistImmediately: true, OnProgress);
            return outcome == GitChangesScanOutcome.Scanned ? unread.Keys.ToHashSet() : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
