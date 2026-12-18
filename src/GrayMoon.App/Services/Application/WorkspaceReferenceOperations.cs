using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Git;
using GrayMoon.Common.Manifest;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Application;

/// <summary>
/// Changes which Source repositories are read only, for the team (graymoon.json, from the shared database projection) or
/// on this computer (graymoon.local.json, then the local projection). Every change runs under the structural lock and
/// checks every repository that would become read only on this computer first, whichever scope makes it so.
/// </summary>
public sealed class WorkspaceReferenceOperations(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceOperationLock operationLock,
    IWorkerBridge workerBridge,
    ReferenceActivationChecker activationChecker,
    ReferenceRevisionRecorder revisionRecorder,
    IWorkspaceManifestService manifestService,
    IHubContext<WorkspaceSyncHub> hubContext,
    ILogger<WorkspaceReferenceOperations> logger,
    WorkspaceLocalSettings? localSettings = null) : IWorkspaceReferenceOperations
{
    internal const string BusyMessage = "An operation is running for this Workspace.";

    internal const string BlockedMessage = "Nothing was changed. Some repositories have work that is only on this machine.";

    internal const string WorkerNotConnectedMessage =
        "Worker not connected. Start the GrayMoon Worker so the repositories can be checked before they become read only.";

    internal const string NoWorkspaceRepositoryNotice =
        "This Workspace has no Workspace repository, so the read only state and the commits of read only repositories are not recorded in a Workspace definition. Restoring it on another computer needs a Workspace repository.";

    public async Task<WorkspaceReferenceState> GetStateAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces
            .AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => new { w.ReferenceDefault, w.SharedReferenceDefault, w.LocalReferenceDefault, w.LocalSettingsProblem })
            .FirstOrDefaultAsync(cancellationToken);
        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(link => link.WorkspaceId == workspaceId)
            .Select(link => new
            {
                link.RepositoryId,
                link.Repository!.RepositoryName,
                link.IsReference,
                link.SharedIsReference,
                link.LocalIsReference,
                link.Role,
                link.Repository!.Archived,
            })
            .ToListAsync(cancellationToken);

        var sources = links
            .Where(link => link.Role == WorkspaceRepositoryRole.Source)
            .OrderBy(link => link.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .Select(link => new WorkspaceReferenceRepositoryState(link.RepositoryId, link.RepositoryName, link.IsReference)
            {
                Archived = link.Archived,
                SharedIsReference = link.SharedIsReference,
                LocalIsReference = link.LocalIsReference,
            })
            .ToList();

        return new WorkspaceReferenceState(
            workspace?.ReferenceDefault ?? false,
            WorkspaceReferenceAggregates.Of(sources.Count, sources.Count(source => source.IsReference)),
            sources,
            links.Any(link => link.Role == WorkspaceRepositoryRole.Workspace))
        {
            SharedReferenceDefault = workspace?.SharedReferenceDefault ?? false,
            LocalReferenceDefault = workspace?.LocalReferenceDefault,
            LocalSettingsProblem = workspace?.LocalSettingsProblem,
            SharedAggregate = WorkspaceReferenceAggregates.Of(sources.Count, sources.Count(source => source.SharedIsReference)),
        };
    }

    public Task<WorkspaceReferenceChangeResult> SetAllAsync(
        int workspaceId,
        bool reference,
        bool alsoSetDefault,
        WorkspaceReferenceScope scope,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        RunLockedAsync(
            workspaceId,
            reference ? "Making repositories read only..." : "Making repositories writable...",
            progress,
            (report, ct) => ChangeAsync(workspaceId, new Request(null, reference, alsoSetDefault ? reference : null, scope, Reset: false), report, ct),
            cancellationToken);

    public Task<WorkspaceReferenceChangeResult> SetDefaultAsync(
        int workspaceId,
        bool referenceDefault,
        WorkspaceReferenceScope scope,
        CancellationToken cancellationToken = default) =>
        RunLockedAsync(
            workspaceId,
            "Saving the read only default...",
            progress: null,
            (report, ct) => ChangeAsync(workspaceId, new Request(null, null, referenceDefault, scope, Reset: false), report, ct),
            cancellationToken,
            WorkspaceJobKeys.ReferenceDefaultOverlayKey(workspaceId));

    public Task<WorkspaceReferenceChangeResult> SetRepositoryAsync(
        int workspaceId,
        int repositoryId,
        bool reference,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        RunLockedAsync(
            workspaceId,
            MakingMessage(1, reference),
            progress,
            (report, ct) => ChangeAsync(workspaceId, new Request(repositoryId, reference, null, WorkspaceReferenceScope.Local, Reset: false), report, ct),
            cancellationToken);

    public Task<WorkspaceReferenceChangeResult> ResetLocalAsync(
        int workspaceId,
        int? repositoryId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        RunLockedAsync(
            workspaceId,
            "Using the shared read only settings...",
            progress,
            (report, ct) => ChangeAsync(workspaceId, new Request(repositoryId, null, null, WorkspaceReferenceScope.Local, Reset: true), report, ct),
            cancellationToken);

    /// <summary>Overlay text while repositories are being locked or unlocked. A count, never a repository name.</summary>
    internal static string MakingMessage(int count, bool reference)
    {
        var repositories = count == 1 ? "repository" : "repositories";
        return reference
            ? $"Making {count} {repositories} read only..."
            : $"Making {count} {repositories} writable...";
    }

    /// <summary>Overlay text once repositories have been locked or unlocked.</summary>
    internal static string MadeMessage(int completed, int total, bool reference) =>
        reference
            ? $"Made {completed} of {total} repos read only"
            : $"Made {completed} of {total} repos writable";

    /// <summary>
    /// The structural lock: the change cannot start while any operation runs for the Workspace, and no operation
    /// can start while it runs. So an operation that has already chosen its repositories keeps a true set.
    /// </summary>
    private async Task<WorkspaceReferenceChangeResult> RunLockedAsync(
        int workspaceId,
        string displayMessage,
        IProgress<OperationProgress>? progress,
        Func<IProgress<OperationProgress>, CancellationToken, Task<WorkspaceReferenceChangeResult>> work,
        CancellationToken cancellationToken,
        string? overlayKey = null)
    {
        var tcs = new TaskCompletionSource<WorkspaceReferenceChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = operationLock.TryStartStructural(
            workspaceId,
            "reference-mode",
            overlayKey ?? WorkspaceJobKeys.RepositoriesOverlayKey(workspaceId),
            displayMessage,
            async (op, ct) =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                    var report = new Progress(op, progress);
                    tcs.TrySetResult(await work(report, linked.Token));
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetResult(WorkspaceReferenceChangeResult.Failed("The change was cancelled."));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Changing read only mode threw. WorkspaceId={WorkspaceId}", workspaceId);
                    tcs.TrySetResult(WorkspaceReferenceChangeResult.Failed(ex.Message));
                }
            },
            out var operation);

        if (!started)
            return WorkspaceReferenceChangeResult.Failed(BusyMessage);

        var result = await tcs.Task;
        await operation.WhenCompleted;
        return result;
    }

    /// <param name="RepositoryId">One Source repository, or null for all of them.</param>
    /// <param name="Reference">The new state of the selected repositories, or null to leave them alone.</param>
    /// <param name="Default">The new default, or null to leave it alone.</param>
    /// <param name="Reset">Remove this computer's overrides of the selection (and of the default when all are selected).</param>
    private sealed record Request(int? RepositoryId, bool? Reference, bool? Default, WorkspaceReferenceScope Scope, bool Reset);

    /// <summary>The state of one selected link after the change.</summary>
    private sealed record Proposal(WorkspaceRepositoryLink Link, bool Shared, bool? Local)
    {
        public bool Effective => WorkspaceReferenceProjection.Effective(Shared, Local);

        public bool Changes => Shared != Link.SharedIsReference || Local != Link.LocalIsReference;
    }

    private async Task<WorkspaceReferenceChangeResult> ChangeAsync(
        int workspaceId,
        Request request,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);
        if (workspace is null)
            return WorkspaceReferenceChangeResult.Failed("Workspace not found.");

        var links = await db.WorkspaceRepositories
            .Include(link => link.Repository)
            .Where(link => link.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        var hasWorkspaceRepository = links.Any(link => link.Role == WorkspaceRepositoryRole.Workspace);
        // The Workspace repository is never read-only, so it is never selected.
        var selected = links
            .Where(link => link.Role == WorkspaceRepositoryRole.Source && (request.RepositoryId is null || link.RepositoryId == request.RepositoryId))
            .ToList();
        if (request.RepositoryId is not null && selected.Count == 0)
            return WorkspaceReferenceChangeResult.Failed("The repository is not a Source repository of this Workspace.");

        // Without a Workspace repository there is no file of either kind: the database keeps the state as before.
        var local = hasWorkspaceRepository && localSettings is not null;
        var scope = local ? request.Scope : WorkspaceReferenceScope.Shared;
        if (request.Reset && !local)
            return new WorkspaceReferenceChangeResult { Success = true };

        WorkspaceLocalManifest? localFile = null;
        if (scope == WorkspaceReferenceScope.Local)
        {
            var read = await localSettings!.ReadAsync(workspaceId, checkGit: true, cancellationToken);
            if (read.Trusted is not { } trusted)
                return WorkspaceReferenceChangeResult.Failed($"Nothing was changed. {read.Error}");
            localFile = trusted;
        }

        var proposals = selected.Select(link => Propose(link, request, scope)).ToList();
        var (sharedDefault, localDefault) = ProposeDefault(workspace, request, scope);
        var changing = proposals.Where(p => p.Changes).ToList();
        var defaultChanges = sharedDefault != workspace.SharedReferenceDefault || localDefault != workspace.LocalReferenceDefault;
        if (changing.Count == 0 && !defaultChanges)
            return new WorkspaceReferenceChangeResult { Success = true };

        var warnings = new List<string>();
        var becoming = changing.Where(p => p.Effective && !p.Link.IsReference).ToList();
        var leaving = changing.Where(p => !p.Effective && p.Link.IsReference).ToList();
        ReferenceActivationReport? report = null;
        if (becoming.Count > 0)
        {
            if (!workerBridge.IsWorkerConnected)
                return WorkspaceReferenceChangeResult.Failed(WorkerNotConnectedMessage);

            progress.Report(new OperationProgress(MakingMessage(becoming.Count, true)));
            report = await activationChecker.CheckAsync(workspaceId, [.. becoming.Select(p => p.Link.RepositoryId)], cancellationToken, progress);
            if (report.IsBlocked)
            {
                return new WorkspaceReferenceChangeResult
                {
                    Success = false,
                    Error = BlockedMessage,
                    Blocks = [.. report.Blocks.Select(ToFinding)],
                    Warnings = [.. report.Warnings.Select(finding => finding.Message)],
                };
            }

            warnings.AddRange(report.Warnings.Select(finding => finding.Message));
        }
        else if (leaving.Count > 0)
        {
            progress.Report(new OperationProgress(MakingMessage(leaving.Count, false)));
        }

        if (scope == WorkspaceReferenceScope.Local)
        {
            // The file first: when it cannot be written, nothing changes anywhere.
            progress.Report(new OperationProgress("Writing this computer's settings..."));
            var write = await localSettings!.UpdateAsync(
                workspaceId,
                manifest => ApplyToLocalFile(manifest, changing, report, localDefault, workspace.LocalReferenceDefault != localDefault),
                cancellationToken);
            if (!write.Success)
                return WorkspaceReferenceChangeResult.Failed($"Nothing was changed. {write.Error}");
        }

        // Flags and default in one save: a reader never sees half of a change.
        foreach (var proposal in changing)
        {
            proposal.Link.SharedIsReference = proposal.Shared;
            WorkspaceReferenceProjection.SetLocal(proposal.Link, proposal.Local);
        }

        workspace.SharedReferenceDefault = sharedDefault;
        WorkspaceReferenceProjection.SetLocalDefault(workspace, localDefault);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Persistence: saved read only mode. WorkspaceId={WorkspaceId}, Scope={Scope}, Reset={Reset}, Reference={Reference}, RepositoryIds=[{RepositoryIds}], Default={Default}",
            workspaceId, scope, request.Reset, request.Reference, string.Join(", ", changing.Select(p => p.Link.RepositoryId)), defaultChanges ? request.Default : null);

        if (scope == WorkspaceReferenceScope.Local)
        {
            // A repository made read only here has its head in the file already. One that is read only for the team
            // again (its override removed) inherits the shared revision, which this computer never writes.
            // Anything else the file says now (an edit by hand) goes through the same checks.
            var reconcile = await localSettings!.ReconcileAsync(workspaceId, verifyActivation: true, cancellationToken);
            if (reconcile.Problem is not null)
                warnings.Add(reconcile.Problem);
        }
        else if (hasWorkspaceRepository)
        {
            // The shared definition is rewritten from the shared projection: flags for every entry, and the recorded
            // branch and commit of a repository that is writable for the team again are dropped by that write.
            progress.Report(new OperationProgress("Writing Workspace definition..."));
            var definitionError = await manifestService.SyncDefinitionToDiskAsync(workspaceId, cancellationToken);
            if (definitionError is not null)
            {
                warnings.Add(definitionError);
            }
            else if (report is not null)
            {
                // Only repositories without an override of this computer become read only here, so their revision
                // is the shared one.
                var revisions = report.Heads
                    .Select(head => new ReferenceRevision(head.Key, head.Value.Branch, head.Value.Commit))
                    .ToList();
                var recordWarning = await revisionRecorder.RecordAsync(workspaceId, revisions, cancellationToken);
                if (recordWarning is not null)
                    warnings.Add(recordWarning);
            }
        }

        // Open pages reload their rows, badges and notifications.
        await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

        if (request.Reference is { } reference && changing.Count > 0)
            progress.Report(new OperationProgress(MadeMessage(changing.Count, changing.Count, reference)));

        var anyReference = links.Any(link => link.Role == WorkspaceRepositoryRole.Source && link.IsReference) || workspace.ReferenceDefault;
        return new WorkspaceReferenceChangeResult
        {
            Success = true,
            Warnings = warnings,
            Notice = !hasWorkspaceRepository && anyReference ? NoWorkspaceRepositoryNotice : null,
            ChangedRepositoryCount = changing.Count,
            OverriddenRepositoryCount = scope == WorkspaceReferenceScope.Shared
                ? proposals.Count(p => p.Local is { } l && l != p.Shared)
                : 0,
        };
    }

    private static Proposal Propose(WorkspaceRepositoryLink link, Request request, WorkspaceReferenceScope scope)
    {
        if (request.Reset)
            return new Proposal(link, link.SharedIsReference, null);
        if (request.Reference is not { } reference)
            return new Proposal(link, link.SharedIsReference, link.LocalIsReference);

        // A local choice equal to the shared state is no override: the entry is removed and the shared state applies.
        return scope == WorkspaceReferenceScope.Shared
            ? new Proposal(link, reference, link.LocalIsReference)
            : new Proposal(link, link.SharedIsReference, reference == link.SharedIsReference ? null : reference);
    }

    private static (bool Shared, bool? Local) ProposeDefault(Workspace workspace, Request request, WorkspaceReferenceScope scope)
    {
        if (request.Reset)
            return (workspace.SharedReferenceDefault, request.RepositoryId is null ? null : workspace.LocalReferenceDefault);
        if (request.Default is not { } value)
            return (workspace.SharedReferenceDefault, workspace.LocalReferenceDefault);
        return scope == WorkspaceReferenceScope.Shared
            ? (value, workspace.LocalReferenceDefault)
            : (workspace.SharedReferenceDefault, value == workspace.SharedReferenceDefault ? null : value);
    }

    /// <summary>
    /// The local file with the proposals applied. A repository made read only here records the head the activation
    /// check read; one that stays read only here keeps its recorded revision; any other entry has none.
    /// </summary>
    private static WorkspaceLocalManifest ApplyToLocalFile(
        WorkspaceLocalManifest manifest,
        IReadOnlyList<Proposal> changing,
        ReferenceActivationReport? report,
        bool? localDefault,
        bool defaultChanges)
    {
        foreach (var proposal in changing)
        {
            var url = proposal.Link.Repository?.CloneUrl;
            if (string.IsNullOrEmpty(url))
                continue;

            WorkspaceLocalReferenceRevision? revision = null;
            if (proposal.Local == true)
            {
                revision = report is not null
                           && report.Heads.TryGetValue(proposal.Link.RepositoryId, out var head)
                           && !string.IsNullOrWhiteSpace(head.Branch)
                           && WorkspaceDefinitionTagPin.IsFullCommitHash(head.Commit)
                    ? new WorkspaceLocalReferenceRevision(head.Branch!.Trim(), head.Commit!.Trim().ToLowerInvariant())
                    : manifest.Repository(url)?.ReferenceRevision;
            }

            manifest = manifest.WithRepository(url, proposal.Local, revision);
        }

        return defaultChanges ? manifest with { ReferenceDefault = localDefault } : manifest;
    }

    private static WorkspaceReferenceFinding ToFinding(ReferenceActivationFinding finding) =>
        new(finding.RepositoryId, finding.RepositoryName, finding.FeatureName, finding.Message);

    private sealed class Progress(IWorkspaceLockedOperation operation, IProgress<OperationProgress>? inner) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            operation.ReportProgress(value);
            inner?.Report(value);
        }
    }
}
