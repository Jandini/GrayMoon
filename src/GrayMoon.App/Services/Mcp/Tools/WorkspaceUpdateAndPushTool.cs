using System.Collections.Concurrent;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_update_push</c>: the combined Update and Push of a context, through the one application entry point
/// the Repositories page uses (<see cref="IWorkspaceUpdateAndPushOperations.ExecuteAsync"/>). The tool chains nothing
/// itself: GrayMoon updates each dependency level, commits it, pushes it and waits for its packages while it carries on
/// with the next. It commits and pushes, so it needs both capabilities.
/// Two things stay with a person, as on the page. Dependency commits on a default branch are refused until the caller
/// passes <c>allowDefaultBranch</c> after asking, and the run is refused again when another repository moved onto its
/// default branch since. A push that cannot be synchronized ends the run with the update committed and nothing more
/// pushed: the normal push that would follow is approved by a person in GrayMoon, never by this tool.
/// The receipt keeps the two lanes apart. While it runs, <c>progress</c> says how far the update and the push each are,
/// and every repository shows as a target the moment it is pushed, so an interrupted or failed run still names what
/// reached the remote. A run that did not complete also lists what was committed but not pushed.
/// </summary>
public sealed class WorkspaceUpdateAndPushTool(
    McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker, IWorkspaceCapabilitiesResolver capabilities,
    McpContextReads reads) : IMcpTool
{
    public const McpCapabilities Needed = McpCapabilities.Commit | McpCapabilities.RemotePush;

    public static OperationDescriptor Intent { get; } = new("workspace.update-push", OperationRisk.Remote, Structural: false, "Updating and pushing...",
        McpMutationStarts.ContextPublishScopeReason);

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_update_push",
        "Update and Push",
        "GrayMoon's complete Update and Push in one operation: per dependency level it updates versions, commits, pushes and waits for the packages before dependents. Call it once when asked to update and push; never chain update, commit and push yourself. The receipt names each pushed repository. .NET Dependency workspaces only.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("maxLevel", "Only levels up to this one.", minimum: 1, maximum: 1000),
            McpProperty.String("commitMessage", "Commit message; default: GrayMoon's.", maxLength: 5000),
            McpProperty.Boolean("allowDefaultBranch", "True only after the user agreed to the default-branch commits a refusal listed."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        Needed,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var workspaceId = context!.Workspace.WorkspaceId;
        var profile = await capabilities.GetAsync(workspaceId, cancellationToken);
        if (!profile.UsesDependencyAwareUpdate || !profile.UsesDependencyAwarePush)
            return McpResult.Refused("NotSupportedByProfile", McpNextAction.None, "This workspace's profile has no Update and Push. Push with gm_push_plan and gm_push_execute.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        var maxLevel = call.Arguments.IntOrNull("maxLevel");

        // The page warns a person before dependency commits land on a default branch; here the agent has to ask them.
        UpdateAndPushDefaultBranchReview review;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            review = await scope.ServiceProvider.GetRequiredService<IWorkspaceUpdateAndPushOperations>()
                .GetDefaultBranchReviewAsync(workspaceId, contextId, maxLevel, cancellationToken);
        }

        if (review.Targets.Count > 0 && call.Arguments.BoolOrNull("allowDefaultBranch") != true)
        {
            return McpResult.Refused("DefaultBranchCommits", McpNextAction.AskUser,
                "Update and Push would commit dependency updates on the default branch of these repositories. Ask the user; pass allowDefaultBranch: true only when they agree.",
                new { repositories = review.Targets.Select(t => new { repositoryId = t.RepositoryId, name = t.RepositoryName, branch = t.DefaultBranchName }) });
        }

        var commitMessage = call.Arguments.StringOrNull("commitMessage") is { } m && !string.IsNullOrWhiteSpace(m) ? m : null;
        var command = new StartUpdateAndPush(workspaceId, contextId, maxLevel, commitMessage, IncludeDepsInCommitMessage: true, RestorePackages: false,
            Origin: "mcp", ReviewedDefaultBranchRepoIds: review.OnDefaultBranchRepoIds);
        var names = (await reads.LoadAsync(context, null, cancellationToken)).ToDictionary(r => r.RepositoryId, r => r.Name);
        return await operations.StartAsync(McpMutationStarts.Start(call, Intent, McpMutationStarts.ScopeOf(context, Intent)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repositoryErrors = new ConcurrentDictionary<int, string>();
            var levelErrors = new ConcurrentDictionary<int, string>();
            var lanes = new LaneProgress(names);
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceUpdateAndPushOperations>().ExecuteAsync(
                command,
                new UpdateAndPushObserver(
                    ReportProgress: null,
                    (id, error) => repositoryErrors[id] = error,
                    (level, error) => levelErrors[level] = error,
                    level =>
                    {
                        // A pushed repository is a fact on the remote: it becomes a target now, not when the run ends.
                        foreach (var target in lanes.Record(level))
                            op.ReportTarget(target);
                        op.ReportProgress(lanes.DescribeProgress(null));
                    },
                    Report: progress => op.ReportProgress(lanes.DescribeProgress(progress))),
                ct);
            return ToReport(result, repositoryErrors, levelErrors, lanes);
        }, cancellationToken);
    }

    /// <summary>
    /// What the two lanes of one run reported, level by level: the adapter's only memory of which repository was
    /// committed and which was pushed. It never guesses: a repository is pushed only when the push lane said so.
    /// </summary>
    internal sealed class LaneProgress(IReadOnlyDictionary<int, string> names)
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, int> _committedLevelByRepository = [];
        private readonly Dictionary<int, int> _pushedLevelByRepository = [];
        private int _updatedThroughLevel;
        private int _pushedThroughLevel;
        private string? _lastMessage;
        private OperationProgress? _lastProgress;

        public string NameOf(int repositoryId) => names.GetValueOrDefault(repositoryId) ?? $"repository {repositoryId}";

        public int PushedCount { get { lock (_gate) return _pushedLevelByRepository.Count; } }

        /// <summary>Records one level report and returns the targets it adds: one for each repository just pushed.</summary>
        public IReadOnlyList<OperationTargetResult> Record(UpdateAndPushLevelProgress level)
        {
            lock (_gate)
            {
                if (!level.Pushed)
                {
                    _updatedThroughLevel = Math.Max(_updatedThroughLevel, level.Level);
                    foreach (var id in level.RepositoryIds)
                        _committedLevelByRepository[id] = level.Level;
                    return [];
                }

                _pushedThroughLevel = Math.Max(_pushedThroughLevel, level.Level);
                var added = new List<OperationTargetResult>();
                foreach (var id in level.RepositoryIds)
                {
                    if (_pushedLevelByRepository.TryAdd(id, level.Level))
                        added.Add(new OperationTargetResult(NameOf(id), OperationOutcomeStatus.Succeeded, $"pushed (level {level.Level})"));
                }

                return added;
            }
        }

        /// <summary>The progress line: where each lane is, then the latest message of whichever lane spoke.</summary>
        public string Describe(string? message)
        {
            lock (_gate)
            {
                _lastMessage = string.IsNullOrWhiteSpace(message) ? _lastMessage : message.Trim();
                if (_updatedThroughLevel == 0 && _pushedLevelByRepository.Count == 0)
                    return _lastMessage ?? string.Empty;
                var lanes = $"update: committed through level {_updatedThroughLevel}; push: {_pushedLevelByRepository.Count} pushed"
                            + (_pushedThroughLevel > 0 ? $" through level {_pushedThroughLevel}" : string.Empty);
                return _lastMessage is null ? lanes : $"{lanes}. {_lastMessage}";
            }
        }

        /// <summary>
        /// The whole progress record: the latest lane report (its level, wait and repository rows) with
        /// <see cref="Describe"/> as its one-line message. Null keeps the last report and refreshes the line.
        /// </summary>
        public OperationProgress DescribeProgress(OperationProgress? progress)
        {
            lock (_gate)
            {
                if (progress is not null && !string.IsNullOrWhiteSpace(progress.Message))
                    _lastProgress = progress;
                var line = Describe(progress?.Message);
                return (_lastProgress ?? new OperationProgress(line)) with { Message = line };
            }
        }

        /// <summary>Repositories the update committed that no push report named, with their level, lowest level first.</summary>
        public IReadOnlyList<(int RepositoryId, int Level)> CommittedNotPushed()
        {
            lock (_gate)
            {
                return _committedLevelByRepository
                    .Where(c => !_pushedLevelByRepository.ContainsKey(c.Key))
                    .OrderBy(c => c.Value).ThenBy(c => c.Key)
                    .Select(c => (c.Key, c.Value))
                    .ToList();
            }
        }
    }

    internal static OperationOutcomeReport ToReport(
        UpdateAndPushExecutionResult result, IReadOnlyDictionary<int, string> repositoryErrors, IReadOnlyDictionary<int, string> levelErrors,
        LaneProgress lanes)
    {
        var updated = result.Update?.SyncedRepoIds ?? new HashSet<int>();
        // The pushed repositories are already targets (reported as they were pushed); these are the rest of the account.
        var targets = updated.Order().Where(id => !repositoryErrors.ContainsKey(id))
            .Select(id => new OperationTargetResult(lanes.NameOf(id), OperationOutcomeStatus.Succeeded, "dependencies updated and committed"))
            .Concat(repositoryErrors.OrderBy(e => e.Key).Select(e => new OperationTargetResult(lanes.NameOf(e.Key), OperationOutcomeStatus.Failed, e.Value)))
            .Concat(levelErrors.OrderBy(e => e.Key).Select(e => new OperationTargetResult($"level {e.Key}", OperationOutcomeStatus.Failed, e.Value)))
            .Concat(result.Skipped.Select(s => new OperationTargetResult(s.RepositoryName, OperationOutcomeStatus.Skipped, s.Message)))
            .ToList();
        // Only a run that did not complete has commits nothing pushed. They are named so nobody has to work them out,
        // and so a later push is planned for them instead of the whole run being started again.
        if (result.Status is UpdateAndPushStatus.PushFailed or UpdateAndPushStatus.UpdateFailed)
        {
            targets.AddRange(lanes.CommittedNotPushed().Select(c => new OperationTargetResult(
                lanes.NameOf(c.RepositoryId), OperationOutcomeStatus.Partial, $"committed locally at level {c.Level}, not pushed")));
        }

        // The pipeline's own count leaves out a repository pushed in a level that then failed; the lane reports do not.
        var pushedCount = Math.Max(result.PushedRepoCount, lanes.PushedCount);
        var changedSomething = updated.Count > 0 || pushedCount > 0;
        return result.Status switch
        {
            UpdateAndPushStatus.Completed => new OperationOutcomeReport(OperationOutcomeStatus.Succeeded,
                $"{result.Summary} Updated {updated.Count} repositories, pushed {pushedCount}.", targets),
            UpdateAndPushStatus.NothingToPush => new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, result.Summary, targets),
            // The update is committed locally; the push that would follow is not synchronized and is a person's decision.
            UpdateAndPushStatus.ApprovalRequired => new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                $"The dependency update is committed, and nothing was pushed: {result.Summary} Only a person can continue with a normal push, in GrayMoon. Do not push another way.",
                targets),
            UpdateAndPushStatus.Rejected => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, result.Summary + " Nothing was changed.", targets),
            _ => new OperationOutcomeReport(changedSomething ? OperationOutcomeStatus.Partial : OperationOutcomeStatus.Failed,
                $"{result.Summary} Updated {updated.Count} repositories, pushed {pushedCount}: the pushed ones stay pushed. Do not run this again as it is; read gm_workspace_status, then ask the user.", targets),
        };
    }
}
