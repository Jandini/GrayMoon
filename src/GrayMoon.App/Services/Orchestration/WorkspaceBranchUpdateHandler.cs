using GrayMoon.App.Services.Features;
using GrayMoon.App.Api.Endpoints;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.BranchHistory;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// Handles the "Update Branch from Default" operation.
/// Calls the worker directly so CommandOutput streams to TerminalSinkContext when invoked inside a background job.
/// Stateless; all UI state is provided by the caller via callbacks.
/// </summary>
public sealed class WorkspaceBranchUpdateHandler(
    IWorkerBridge workerBridge,
    WorkspaceRepository workspaceRepository,
    GitHubRepositoryRepository repoRepository,
    ConnectorHealthService connectorHealthService,
    AppDbContext dbContext,
    WorkspaceRepositoryStateWriter stateWriter,
    IHubContext<WorkspaceSyncHub> hubContext,
    IWorkspaceContextPathResolver pathResolver,
    ILogger<WorkspaceBranchUpdateHandler> logger,
    IBranchHistoryRefreshSignal? historySignal = null)
{
    public async Task<UpdateBranchFromDefaultResult> UpdateBranchFromDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), "Workspace not found.");

        var repo = await repoRepository.GetByIdAsync(repositoryId, cancellationToken);
        if (repo == null)
            return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), "Repository not found.");

        var wr = await dbContext.WorkspaceRepositories
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId && w.RepositoryId == repositoryId, cancellationToken);
        if (wr == null)
            return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), "Repository is not in the given workspace.");

        if (await FeatureMembership.RefusalAsync(dbContext, contextId, repositoryId, cancellationToken) is { } refusal)
            return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), refusal.Message);

        if (!workerBridge.IsWorkerConnected)
            return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), "Worker not connected. Start the GrayMoon Worker and try again.");

        var wasSent = false;
        try
        {
            await connectorHealthService.EnsureConnectorHealthyForRepositoryAsync(repo.RepositoryId, cancellationToken);

            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            var defaultBranchName = await dbContext.RepositoryBranches
                .Where(rb => rb.WorkspaceRepositoryId == wr.WorkspaceRepositoryId && rb.IsDefault && !rb.IsTag)
                .Select(rb => rb.BranchName)
                .FirstOrDefaultAsync(cancellationToken) ?? "main";

            // Feature: merge from the Feature parent (PR base), not the repository default.
            var parentBranch = await (
                from r in dbContext.WorkspaceFeatureRepositories.AsNoTracking()
                where r.WorkspaceFeatureContextId == contextId.Value
                    && r.WorkspaceRepositoryId == wr.WorkspaceRepositoryId
                select r.ParentBranchName
            ).FirstOrDefaultAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(parentBranch))
                defaultBranchName = parentBranch.Trim();

            // Prefer Feature context checkout branch when present.
            var currentBranchName = await dbContext.WorkspaceRepositoryContextStates
                .AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == contextId.Value
                    && s.WorkspaceRepositoryId == wr.WorkspaceRepositoryId)
                .Select(s => s.BranchName)
                .FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(currentBranchName))
                currentBranchName = wr.BranchName;

            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryName = repo.RepositoryName,
                currentBranchName,
                defaultBranchName,
                bearerToken = ConnectorHelpers.UnprotectToken(repo.Connector?.UserToken),
                workspaceRoot,
                workspaceRepositoryName
            };

            // WorkerBridge.SendCommandAsync reads TerminalSinkContext.Current (set by BackgroundJobService.StartJob)
            // so all git output streams to the loading overlay terminal automatically.
            wasSent = true;
            var response = await workerBridge.SendCommandAsync("UpdateBranchFromDefault", args, cancellationToken);

            var updateResponse = WorkerResponseJson.DeserializeWorkerResponse<UpdateBranchFromDefaultResponse>(response.Data);
            var commandSuccess = updateResponse?.Success ?? response.Success;

            if (!commandSuccess && updateResponse?.HasConflicts != true)
            {
                var errorMessage = updateResponse?.ErrorMessage ?? response.Error ?? "Failed to update branch.";
                logger.LogWarning("UpdateBranchFromDefault failed for repository {RepositoryId}: {Error}", repositoryId, errorMessage);
                return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), errorMessage);
            }

            if (commandSuccess && updateResponse != null)
            {
                // A merge from default only moves commit counts; branch identity, version and projects are
                // untouched, so no other group is marked probed and none of those columns is rewritten.
                await stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
                {
                    OutgoingCommits = updateResponse.OutgoingCommits,
                    IncomingCommits = updateResponse.IncomingCommits,
                    DefaultBranchBehind = updateResponse.DefaultBranchBehind,
                    DefaultBranchAhead = updateResponse.DefaultBranchAhead,
                    CommitCountsProbed = updateResponse.OutgoingCommits.HasValue || updateResponse.IncomingCommits.HasValue,
                }, cancellationToken: cancellationToken);
                await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);
            }

            return new UpdateBranchFromDefaultResult(
                commandSuccess,
                updateResponse?.HasConflicts ?? false,
                updateResponse?.ConflictFiles ?? Array.Empty<string>(),
                null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating branch from default for repository {RepositoryId}", repositoryId);
            return new UpdateBranchFromDefaultResult(false, false, Array.Empty<string>(), "An unexpected error occurred while updating branch.");
        }
        finally
        {
            // The Worker fetches before it merges, so branches may have moved whatever came of the merge. Only a merge
            // that succeeded stores anything, and the state writer raises the signal only for what it stores.
            if (wasSent)
                historySignal?.RefsMayHaveMoved(wr.WorkspaceRepositoryId);
        }
    }
}
