using GrayMoon.App.Data;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The shared part of the Git Changes mutation tools: resolve the context and the repository, check the paths against
/// GrayMoon's stored change list (a tool never takes a path that is not a changed file it already reported), then start
/// the work through <see cref="McpOperations"/> with the same intent descriptor the Git Changes page uses.
/// </summary>
internal static class McpChangesMutation
{
    public const int MaxPaths = 200;

    public static McpProperty RepositoryId { get; } = McpProperty.Integer("repositoryId", "Repository id.", required: true);

    public static McpProperty Paths(string verb) => McpProperty.StringArray(
        "paths", $"Files to {verb}, exactly as gm_changes_details returned them. Give paths or wholeRepository.", MaxPaths, maxLength: 1024);

    public static McpProperty WholeRepository(string verb) => McpProperty.Boolean(
        "wholeRepository", $"True to {verb} every change of the repository. Never assumed.");

    public sealed record Target(McpContextRef Context, int RepositoryId, int WorkspaceRepositoryId, string Name);

    public static async Task<(Target? Target, CallToolResult? Refusal)> ResolveAsync(
        McpWorkspaceAccess access, McpContextReads reads, McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return (null, refusal);

        var repositoryId = call.Arguments.Int("repositoryId");
        var row = (await reads.LoadAsync(context!, [repositoryId], cancellationToken)).FirstOrDefault();
        return row is null
            ? (null, McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Repository {repositoryId} is not in this context."))
            : (new Target(context!, repositoryId, row.WorkspaceRepositoryId, row.Name), null);
    }

    /// <summary>
    /// The paths to pass and the scope, or a refusal: exactly one of <c>paths</c> and <c>wholeRepository</c>, and every
    /// path a changed file of the repository in GrayMoon's stored Git status of the context.
    /// </summary>
    public static async Task<(GitChangeOperationScope Scope, IReadOnlyList<string> Paths, CallToolResult? Refusal)> SelectAsync(
        IDbContextFactory<AppDbContext> dbContextFactory, Target target, McpArguments arguments, CancellationToken cancellationToken)
    {
        var paths = arguments.StringListOrNull("paths")?.Distinct(StringComparer.Ordinal).ToList();
        var whole = arguments.BoolOrNull("wholeRepository") == true;
        if (whole == (paths is { Count: > 0 }))
        {
            return (default, [], McpResult.Refused("ScopeRequired", McpNextAction.FixArguments,
                "Give either paths (from gm_changes_details) or wholeRepository: true, not both and not neither."));
        }

        if (whole)
            return (GitChangeOperationScope.Repository, [], null);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var known = await db.WorkspaceGitContextChangeEntries.AsNoTracking()
            .Where(e => e.WorkspaceFeatureContextId == target.Context.ContextId && e.WorkspaceRepositoryId == target.WorkspaceRepositoryId)
            .Where(e => paths!.Contains(e.Path))
            .Select(e => e.Path)
            .ToListAsync(cancellationToken);
        var unknown = paths!.Except(known, StringComparer.Ordinal).Take(10).ToList();
        if (unknown.Count > 0)
        {
            return (default, [], McpResult.Refused("PathNotChanged", McpNextAction.RefreshWorkspace,
                "These paths are not changed files of the repository in GrayMoon's current Git status. Read gm_changes_details again.",
                new { paths = unknown }));
        }

        return (GitChangeOperationScope.ExplicitPaths, paths!, null);
    }

    public static McpOperationStart Start(McpToolCall call, OperationDescriptor descriptor, Target target) => new(
        call.Caller,
        descriptor,
        OperationScope.Context(target.Context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(target.Context.ContextId)),
        call.Arguments.StringOrNull("idempotencyKey"),
        McpOperations.Fingerprint(descriptor.Intent, call.Arguments.Raw),
        McpOperations.WaitOf(call.Arguments));

    public static OperationOutcomeReport Report(Target target, bool success, string? errorCode, string? errorMessage, string? successMessage) =>
        success
            ? new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, successMessage,
                [new OperationTargetResult(target.Name, OperationOutcomeStatus.Succeeded, successMessage)])
            : new OperationOutcomeReport(OperationOutcomeStatus.Failed, errorMessage ?? errorCode ?? "The Worker reported a failure.",
                [new OperationTargetResult(target.Name, OperationOutcomeStatus.Failed, errorMessage ?? errorCode)]);
}

/// <summary><c>gm_changes_stage</c> and <c>gm_changes_unstage</c>: stage or unstage named changed files, or a whole repository.</summary>
public abstract class ChangesStageToolBase(
    McpWorkspaceAccess access,
    McpContextReads reads,
    IDbContextFactory<AppDbContext> dbContextFactory,
    McpOperations operations,
    IServiceScopeFactory scopeFactory) : IMcpTool
{
    protected abstract bool Unstage { get; }

    public abstract McpToolDefinition Definition { get; }

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (target, refusal) = await McpChangesMutation.ResolveAsync(access, reads, call, cancellationToken);
        if (refusal is not null)
            return refusal;
        var (scope, paths, pathRefusal) = await McpChangesMutation.SelectAsync(dbContextFactory, target!, call.Arguments, cancellationToken);
        if (pathRefusal is not null)
            return pathRefusal;

        var descriptor = Unstage ? OperationDescriptors.ChangesUnstage : OperationDescriptors.ChangesStage;
        var unstage = Unstage;
        return await operations.StartAsync(McpChangesMutation.Start(call, descriptor, target!), async (op, ct) =>
        {
            await using var workScope = scopeFactory.CreateAsyncScope();
            var changes = workScope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesOperations>();
            var contextId = new WorkspaceFeatureContextId(target!.Context.ContextId);
            var result = unstage
                ? await changes.UnstageAsync(target.Context.Workspace.WorkspaceId, contextId, target.RepositoryId, scope, paths, ct)
                : await changes.StageAsync(target.Context.Workspace.WorkspaceId, contextId, target.RepositoryId, scope, paths, ct);
            var done = scope == GitChangeOperationScope.Repository ? "every change" : $"{paths.Count} file(s)";
            return McpChangesMutation.Report(target, result.Success, result.ErrorCode, result.ErrorMessage,
                unstage ? $"Unstaged {done}." : $"Staged {done}.");
        }, cancellationToken);
    }
}

public sealed class ChangesStageTool(
    McpWorkspaceAccess access, McpContextReads reads, IDbContextFactory<AppDbContext> dbContextFactory, McpOperations operations, IServiceScopeFactory scopeFactory)
    : ChangesStageToolBase(access, reads, dbContextFactory, operations, scopeFactory)
{
    protected override bool Unstage => false;

    public override McpToolDefinition Definition { get; } = new(
        "gm_changes_stage",
        "Stage changes",
        "Stage named changed files of one repository (paths from gm_changes_details), or the whole repository with wholeRepository: true. Local only.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpChangesMutation.RepositoryId,
            McpChangesMutation.Paths("stage"), McpChangesMutation.WholeRepository("stage"),
            McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false);
}

public sealed class ChangesUnstageTool(
    McpWorkspaceAccess access, McpContextReads reads, IDbContextFactory<AppDbContext> dbContextFactory, McpOperations operations, IServiceScopeFactory scopeFactory)
    : ChangesStageToolBase(access, reads, dbContextFactory, operations, scopeFactory)
{
    protected override bool Unstage => true;

    public override McpToolDefinition Definition { get; } = new(
        "gm_changes_unstage",
        "Unstage changes",
        "Unstage named staged files of one repository (paths from gm_changes_details), or the whole repository with wholeRepository: true. The edits stay in the working tree.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpChangesMutation.RepositoryId,
            McpChangesMutation.Paths("unstage"), McpChangesMutation.WholeRepository("unstage"),
            McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false);
}

/// <summary>
/// <c>gm_changes_commit</c>: commits what is staged in one repository with the caller's message. It never stages
/// (no implicit stage-all) and never pushes.
/// </summary>
public sealed class ChangesCommitTool(
    McpWorkspaceAccess access, McpContextReads reads, McpOperations operations, IServiceScopeFactory scopeFactory) : IMcpTool
{
    public const int MaxMessageLength = 5000;

    public McpToolDefinition Definition { get; } = new(
        "gm_changes_commit",
        "Commit staged changes",
        "Commit what is staged in one repository with your message. Stage first with gm_changes_stage; this never stages and never pushes.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpChangesMutation.RepositoryId,
            McpProperty.String("message", "The commit message.", required: true, maxLength: MaxMessageLength),
            McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs),
        McpCapabilities.Commit,
        ReadOnly: false,
        Idempotent: false);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var message = call.Arguments.StringOrNull("message")!;
        if (string.IsNullOrWhiteSpace(message))
            return McpResult.Refused("MessageRequired", McpNextAction.FixArguments, "The commit message is empty.");

        var (target, refusal) = await McpChangesMutation.ResolveAsync(access, reads, call, cancellationToken);
        if (refusal is not null)
            return refusal;

        return await operations.StartAsync(McpChangesMutation.Start(call, OperationDescriptors.ChangesCommit, target!), async (op, ct) =>
        {
            await using var workScope = scopeFactory.CreateAsyncScope();
            var changes = workScope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesOperations>();
            var result = await changes.CommitAsync(
                target!.Context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(target.Context.ContextId), target.RepositoryId,
                message, stageAllFirst: false, ct);
            return McpChangesMutation.Report(target, result.Success, result.ErrorCode, result.ErrorMessage,
                result.CommitSha is { } sha ? $"Committed {sha[..Math.Min(12, sha.Length)]}." : "Committed.");
        }, cancellationToken);
    }
}
