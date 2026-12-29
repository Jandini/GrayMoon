using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Workspaces;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_publish</c>: everything that brings committed work to the remotes, in one tool, so an agent never has to pick or
/// chain update, commit and push itself. <c>mode</c> names the page's command:
/// <list type="bullet">
/// <item>update_and_push: Update and Push (<see cref="McpUpdateAndPush"/>), the default where the profile updates
/// dependencies;</item>
/// <item>push: Push of commits that already exist (<see cref="McpPush"/>), the default in other profiles and when the call
/// names repositories;</item>
/// <item>update: Update dependencies without a push (<see cref="McpDependencyUpdate"/>).</item>
/// </list>
/// The tool is listed for a client that may commit, or may ask to in one Feature at a time; what the mode needs in the
/// context of the call is checked here.
/// </summary>
public sealed class PublishTool(
    McpWorkspaceAccess access, McpContextReads reads, IWorkerBridge worker, IWorkspaceCapabilitiesResolver capabilities, McpUpdateAndPush updateAndPush, McpPush push, McpDependencyUpdate update,
    McpOperations operations) : IMcpTool
{
    private const string UpdateAndPush = "update_and_push";
    private const string Push = "push";
    private const string Update = "update";

    /// <summary>The optional arguments each mode takes.</summary>
    private static readonly Dictionary<string, string[]> ModeArguments = new(StringComparer.Ordinal)
    {
        [UpdateAndPush] = ["maxLevel", "commitMessage", "allowDefaultBranch"],
        [Push] = ["repositoryIds"],
        [Update] = ["repositoryIds", "commitMessage", "allowDefaultBranch"],
    };

    public McpToolDefinition Definition { get; } = new(
        "gm_publish",
        "Publish",
        "Push a context in one operation, instead of git push each. Where repositories use each other's packages it is GrayMoon's Update and Push: per dependency level it updates versions, commits, pushes and waits for the packages before the dependents; never chain or edit versions yourself. Elsewhere, or with repositoryIds, it pushes existing commits in dependency order. Commit your changes first. Never force-pushes. Then check gm_ci.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Enum("mode", "Omit for the right one. push: existing commits only; update: update and commit dependencies, push nothing.", [UpdateAndPush, Push, Update]),
            McpProperty.IntegerArray("repositoryIds", "push, update: only these repositories.", maxItems: 200),
            McpProperty.Integer("maxLevel", "update_and_push: only levels up to this one.", minimum: 1, maximum: 1000),
            McpProperty.String("commitMessage", "Message of the dependency commits; omit for GrayMoon's.", maxLength: 5000),
            McpToolArguments.AllowDefaultBranch,
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.Commit,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var profile = await capabilities.GetAsync(context!.Workspace.WorkspaceId, cancellationToken);
        var combined = profile.UsesDependencyAwareUpdate && profile.UsesDependencyAwarePush;
        var mode = call.Arguments.StringOrNull("mode") ?? (combined && !call.Arguments.Has("repositoryIds") ? UpdateAndPush : Push);
        if (mode == UpdateAndPush && !combined || mode == Update && !profile.UsesDependencyAwareUpdate)
            return McpResult.Refused("NotSupportedByProfile", McpNextAction.FixArguments, "This workspace's profile does not update dependencies. Omit mode to push.");

        var foreign = ModeArguments.Values.SelectMany(a => a).Distinct().Where(a => call.Arguments.Has(a) && !ModeArguments[mode].Contains(a)).ToList();
        if (foreign.Count > 0)
            return McpResult.Refused("NotForThisMode", McpNextAction.FixArguments, $"{string.Join(", ", foreign)} does not go with mode {mode}. Leave it out or choose another mode. Nothing was changed.");
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds");
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or omit it for all. Nothing was changed.");
        var start = mode switch
        {
            UpdateAndPush => McpUpdateAndPush.StartOf(call, context),
            Update => McpDependencyUpdate.StartOf(call, context),
            _ => McpPush.StartOf(call, context),
        };
        if (await operations.RefuseUnlessAllowedAsync(start, start.Needed, mode == Update ? "Updating dependencies (it commits)" : "Pushing", MissingPush, cancellationToken) is { } notAllowed)
            return notAllowed;
        if (await access.RefuseWhileNeedsRepairAsync(context, cancellationToken, orFeature: mode == UpdateAndPush) is { } needsRepair)
            return needsRepair;
        // Named, so it is not left out in silence as a repository with nothing to push would be.
        if (repositoryIds is not null && await reads.LoadNonMembersAsync(context, repositoryIds, cancellationToken) is { Count: > 0 } nonMembers)
            return McpNonMember.Refuse(nonMembers, " Nothing was changed.");

        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;
        return mode switch
        {
            UpdateAndPush => await updateAndPush.RunAsync(call, context, cancellationToken),
            Update => await update.RunAsync(call, context, repositoryIds, cancellationToken),
            _ => await push.RunAsync(call, context, repositoryIds, cancellationToken),
        };

        CallToolResult MissingPush()
        {
            var missing = McpCapabilityPresets.MissingFor(call.Caller, McpCapabilities.RemotePush);
            return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, McpCapabilityPresets.MissingMessageOfListedTool("Pushing", missing), new { missing });
        }
    }
}
