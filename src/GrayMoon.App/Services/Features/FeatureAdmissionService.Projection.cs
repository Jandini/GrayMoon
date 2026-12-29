using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// The step after the worktree, which an addition and Repair share: what the Feature knows of a repository is stored first,
/// and then the repository is a member.
/// </summary>
public sealed partial class FeatureAdmissionService
{
    /// <summary>A row whose worktree is there and complete.</summary>
    /// <param name="IsAtBase">This call created the worktree of a repository that never was a member, so it is at its base commit.</param>
    internal sealed record RowWithWorktree(WorkspaceFeatureRepository Row, WorkspaceRepositoryLink Link, bool IsAtBase);

    /// <param name="Reason">One of <see cref="FeatureAdditionReasons"/>.</param>
    internal sealed record RowFailure(string Message, string Reason);

    /// <param name="Error">Why the step stopped, or null. Then no row became a member and no project was stored.</param>
    /// <param name="FailedRows">Why a row is no member, by the id of its Workspace link. Every row when the step stopped.</param>
    /// <param name="IsRecomputeOwed">Everything is stored except the dependency levels and counts.</param>
    internal sealed record ProjectionOutcome(string? Error, IReadOnlyDictionary<int, RowFailure> FailedRows, bool IsRecomputeOwed);

    /// <summary>
    /// Reads the projects, stores the state rows that are missing and the projects of the members and of <paramref name="rows"/>, sets those rows
    /// <see cref="WorkspaceFeatureRepositoryState.Ready"/> and recomputes the dependency levels. The members are read too:
    /// a reference to a repository that the Feature did not have was not stored. A row whose own projects cannot be read stays
    /// out alone, without a state row. Any other failure keeps every row out. The caller holds the lock and the finalization barrier.
    /// </summary>
    /// <param name="refreshMembers">Do it for the members also when there is no row to finish.</param>
    internal async Task<ProjectionOutcome> FinishRowsAsync(
        RowTarget target,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<RowWithWorktree> rows,
        bool refreshMembers,
        CancellationToken cancellationToken)
    {
        var failed = new Dictionary<int, RowFailure>();
        RowFailure? error = null;
        IReadOnlyList<int> unknown = [];
        // Whether there is something to store: not when each row failed on its own.
        bool HasWork() => error is null && (failed.Count < rows.Count || refreshMembers);
        try
        {
            ProjectScan[] scans = [];
            if ((await capabilitiesResolver.GetAsync(target.WorkspaceId, cancellationToken)).DiscoversDotNetProjects)
            {
                scans = await ScanProjectsAsync(target, contextId, rows, cancellationToken);
                foreach (var scan in scans.Where(s => s.Error is not null))
                {
                    var message = $"The projects of '{scan.Link.Repository?.RepositoryName}' could not be read. {scan.Error}";
                    if (rows.Any(r => r.Link.WorkspaceRepositoryId == scan.Link.WorkspaceRepositoryId))
                        failed[scan.Link.WorkspaceRepositoryId] = Retry(message);
                    else
                        error ??= new RowFailure(
                            $"{message} It is in the Feature already, and without its projects the dependencies of the Feature would be wrong.",
                            FeatureAdditionReasons.MemberNotReadable);
                }
            }

            if (HasWork())
            {
                var stored = rows.Where(r => !failed.ContainsKey(r.Link.WorkspaceRepositoryId)).ToList();
                await using var scope = scopeFactory.CreateAsyncScope();
                var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
                unknown = await writer.AddMissingStatesAsync(
                    contextId, target.FeatureName,
                    [.. stored.Select(r => r.Link.WorkspaceRepositoryId)],
                    [.. stored.Where(r => r.IsAtBase).Select(r => r.Link.WorkspaceRepositoryId)],
                    cancellationToken);
                await writer.ApplyProjectsAsync(
                    contextId, target.WorkspaceId,
                    [.. scans.Where(s => s.Error is null).Select(s => (s.Link.RepositoryId, new RepositoryStateSnapshot { ProjectsProbed = true, Projects = s.Projects }))],
                    cancellationToken);

                // Not on the caller's token: with the projects stored, an abort must not keep the repository out.
                await StoreReadyAsync(contextId, [.. stored.Select(r => r.Row.WorkspaceFeatureRepositoryId)]);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feature {Operation} could not store the state and the projects. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                target.Operation, target.WorkspaceId, target.FeatureName);
            error = Retry(ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "This was stopped before the projects of the repository were stored."
                : WorkspaceFeatureOperations.DescribeFailureMessage(ex));
        }

        // Also after a failure: the state row is stored. The read waits until this operation has ended.
        foreach (var repositoryId in unknown)
            stateReconciler.Request(target.WorkspaceId, contextId, repositoryId, "a repository of the Feature had no stored state");

        if (error is not null)
        {
            foreach (var row in rows)
                failed.TryAdd(row.Link.WorkspaceRepositoryId, error);
        }

        foreach (var row in rows)
        {
            var name = row.Link.Repository?.RepositoryName;
            if (failed.TryGetValue(row.Link.WorkspaceRepositoryId, out var failure))
            {
                await StoreReasonAsync(row.Row, failure.Message);
                logger.FeatureRepositoryFailed(target.Operation, target.WorkspaceId, target.FeatureName, name, failure.Message);
            }
            else
            {
                logger.FeatureRepositoryDone(target.Operation, target.WorkspaceId, target.FeatureName, name, "Ready");
            }
        }

        return new ProjectionOutcome(error?.Message, failed, HasWork() && !await TryRecomputeAsync(target, contextId, cancellationToken));

        static RowFailure Retry(string message) => new(message, FeatureAdditionReasons.ProjectionFailed);
    }

    private sealed record ProjectScan(WorkspaceRepositoryLink Link, List<RepositorySyncProjectNotification>? Projects, string? Error);

    /// <summary>
    /// Reads the project files of every member and of <paramref name="rows"/> in the worktrees of the Feature. A repository on a
    /// tag is read too: this changes nothing, and what it references and publishes is part of the graph.
    /// </summary>
    private async Task<ProjectScan[]> ScanProjectsAsync(
        RowTarget target, WorkspaceFeatureContextId contextId, IReadOnlyList<RowWithWorktree> rows, CancellationToken cancellationToken)
    {
        List<WorkspaceRepositoryLink> links;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            links = await FeatureMembership.Members(db, contextId).Include(l => l.Repository).ToListAsync(cancellationToken);
        links.AddRange(rows.Select(r => r.Link).ExceptBy(links.Select(l => l.WorkspaceRepositoryId), l => l.WorkspaceRepositoryId));

        var folder = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        // The Worker reads several project files of one repository at once, so the limit is shared between the two.
        var limit = Math.Max(1, workspaceOptions.Value.MaxParallelOperations);
        var repositoriesAtOnce = Math.Clamp(links.Count, 1, limit);
        var filesAtOnce = limit / repositoriesAtOnce;
        using var gate = new SemaphoreSlim(repositoriesAtOnce);
        return await Task.WhenAll(links.Select(async link =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var response = await workerBridge.SendCommandAsync(
                    "RefreshRepositoryProjects",
                    new
                    {
                        workspaceName = folder.WorkspaceFolderName,
                        repositoryName = link.Repository!.RepositoryName,
                        workspaceRoot = folder.WorkspaceRoot,
                        workspaceRepositoryName = folder.WorkspaceRepositoryName,
                        maxParallelOperations = filesAtOnce,
                        capabilities = target.Capabilities
                    },
                    cancellationToken);
                if (!response.Success)
                    return new ProjectScan(link, null, response.Error ?? "The Worker gave no reason.");

                // No list is not an empty list: nothing was read, so nothing may be concluded.
                var projects = WorkerResponseJson.DeserializeWorkerResponse<RefreshProjectsWorkerResponse>(response.Data)?.Projects;
                return new ProjectScan(link, projects, projects is null ? "Its folder was not found." : null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return new ProjectScan(link, null, WorkspaceFeatureOperations.DescribeFailureMessage(ex));
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task StoreReadyAsync(WorkspaceFeatureContextId contextId, IReadOnlyList<int> rowIds)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        await db.WorkspaceFeatureRepositories.Where(r => rowIds.Contains(r.WorkspaceFeatureRepositoryId))
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.Ready).SetProperty(r => r.LastError, (string?)null), CancellationToken.None);

        // The Feature is in sync when each member is.
        var members = FeatureMembership.Members(db, contextId);
        var isInSync = await members.AllAsync(
            l => db.WorkspaceRepositoryContextStates.Any(s => s.WorkspaceFeatureContextId == contextId.Value
                && s.WorkspaceRepositoryId == l.WorkspaceRepositoryId && s.SyncStatus == RepoSyncStatus.InSync),
            CancellationToken.None);
        await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == contextId.Value)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsInSync, isInSync), CancellationToken.None);

        // A reader that asks what changed since its last read has to hear of a new member.
        await ContextStateRevision.BumpAsync(db, contextId.Value, CancellationToken.None);
    }

    /// <summary>
    /// Writes the levels and counts of the members from the stored graph. The members are stored, so a failure does not take
    /// them back: the next sync of the Feature does it.
    /// </summary>
    private async Task<bool> TryRecomputeAsync(RowTarget target, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var key = $"{target.WorkspaceId}:{contextId.Value}";
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var recompute = scope.ServiceProvider.GetRequiredService<WorkspaceStateRecomputeScope>();
            await recomputeCoalescer.RunAsync(key, () => recompute.RecomputeDependencyStatsAsync(target.WorkspaceId, contextId, cancellationToken));
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feature {Operation} could not write the dependency levels; the next sync of the Feature does. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                target.Operation, target.WorkspaceId, target.FeatureName);
            recomputeCoalescer.MarkOwed(key);
            return false;
        }
    }

    private sealed class RefreshProjectsWorkerResponse
    {
        [JsonPropertyName("projects")]
        public List<RepositorySyncProjectNotification>? Projects { get; set; }
    }
}
