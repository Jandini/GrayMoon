using GrayMoon.App.Data;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Operations;

/// <summary>
/// Ends what agents asked for, and what a person approved for them, in a Feature or Workspace that is deleted. The rows of
/// the three stores hold a bare context id with no foreign key, so without this they stay open until they expire, although
/// nothing can use them again. Every place that deletes a Feature context or a Workspace does it through here: the rows end
/// in the transaction of the deletion, so a deletion that fails ends nothing, and the stores raise <c>Changed</c> after the
/// commit.
/// <para>
/// This is GrayMoon's own clean-up, not a person's decision: it never approves, denies or revokes
/// (<c>HumanOnlyDecisionConventionTests</c>). A running merge authorization is left alone, because the run that removes its
/// own Feature is still going and closes it (<see cref="MergeAuthorizationStore.CloseAsync"/>). A hold stays too: only a
/// person releases one.
/// </para>
/// </summary>
public sealed class RemovedContextApprovals(
    WorkAuthorizationStore work,
    MergeAuthorizationStore merges,
    OperationApprovalStore approvals,
    TimeProvider timeProvider,
    ILogger<RemovedContextApprovals> logger)
{
    /// <summary>Runs <paramref name="delete"/>, which deletes the Feature's rows through <paramref name="db"/>, and ends what is open in its context.</summary>
    public Task DeleteFeatureAsync(
        AppDbContext db, int workspaceId, WorkspaceFeatureContextId contextId, Func<Task> delete, CancellationToken cancellationToken) =>
        DeleteAsync(db, workspaceId, contextId.Value, delete, cancellationToken);

    /// <summary>Runs <paramref name="delete"/>, which deletes the Workspace through <paramref name="db"/>, and ends what is open anywhere in it.</summary>
    public Task DeleteWorkspaceAsync(AppDbContext db, int workspaceId, Func<Task> delete, CancellationToken cancellationToken = default) =>
        DeleteAsync(db, workspaceId, contextId: null, delete, cancellationToken);

    private async Task DeleteAsync(AppDbContext db, int workspaceId, int? contextId, Func<Task> delete, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        int workEnded, mergesEnded, approvalsEnded;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await delete();
            workEnded = await WorkAuthorizationStore.CloseRowsOfRemovedAsync(db, workspaceId, contextId, now, cancellationToken);
            mergesEnded = await MergeAuthorizationStore.CloseRowsOfRemovedAsync(db, workspaceId, contextId, now, cancellationToken);
            approvalsEnded = await OperationApprovalStore.ExpireRowsOfRemovedAsync(db, workspaceId, contextId, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        if (workEnded + mergesEnded + approvalsEnded == 0)
            return;
        logger.LogInformation(
            "Ended with the deletion of workspace {WorkspaceId}, context {ContextId}: {WorkAuthorizations} work authorizations, {MergeAuthorizations} merge authorizations, {Approvals} one-time approvals",
            workspaceId, contextId, workEnded, mergesEnded, approvalsEnded);
        Notify(workEnded, work.NotifyChanged);
        Notify(mergesEnded, merges.NotifyChanged);
        Notify(approvalsEnded, approvals.NotifyChanged);
    }

    /// <summary>The deletion is stored by now, so a subscriber that throws is logged and does not make it look failed.</summary>
    private void Notify(int ended, Action raise)
    {
        if (ended == 0)
            return;
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A subscriber failed on what ended with a deleted Feature or Workspace; the deletion is stored");
        }
    }
}
