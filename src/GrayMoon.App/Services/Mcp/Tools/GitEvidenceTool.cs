using System.Security.Cryptography;
using System.Text;
using GrayMoon.App.Data;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_git_evidence</c>: the evidence GrayMoon's own commit and pull request text generation reads (plan 4A.3), for
/// an agent that writes the text itself. The same Worker collector, without a provider: nothing is generated and nothing
/// is written. Patches, commit subjects and paths pass the redactor; a sensitive file never shows a patch. Like the UI's
/// generation it takes any number of repositories; as the prompt builder does, the default detail per repository shrinks as
/// their number grows (<see cref="DefaultFilesFor"/>, <see cref="PatchBytesFor"/>), the rest counted. Read only.
/// </summary>
public sealed partial class GitEvidenceTool(
    McpWorkspaceAccess access,
    IServiceScopeFactory scopeFactory,
    IDbContextFactory<AppDbContext> dbContextFactory,
    McpPullRequestPlans plans,
    McpEvidenceSnapshots snapshots) : IMcpTool
{
    public const int DefaultFiles = 30;

    /// <summary>Files listed in all repositories together when the caller names no <c>maxFiles</c>.</summary>
    public const int TotalDefaultFiles = 600;

    /// <summary>Patch excerpt bytes in all repositories together (detail standard).</summary>
    public const int TotalPatchBytes = 120_000;

    /// <summary>Default files per repository: 30 up to 20 repositories, then fewer, never under 3.</summary>
    public static int DefaultFilesFor(int repositories) => Math.Clamp(TotalDefaultFiles / Math.Max(1, repositories), 3, DefaultFiles);

    /// <summary>Patch bytes per repository: 6,000 up to 20 repositories, then fewer, never under 1,200.</summary>
    public static int PatchBytesFor(int repositories) => Math.Clamp(TotalPatchBytes / Math.Max(1, repositories), 1_200, 6_000);

    public McpToolDefinition Definition { get; } = new(
        "gm_git_evidence",
        "Git evidence",
        "Redacted Git evidence for writing a commit message or pull request text. Pull request: detail overview, then expanded; give evidenceId to gm_pull_request_create. Read only.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Enum("purpose", "commit or pull_request.", ["commit", "pull_request"], required: true),
            McpProperty.IntegerArray("repositoryIds", "Repositories; overview: omit for all.", maxItems: 0),
            McpProperty.Enum("mode", "commit: staged (default) or all.", ["staged", "all"]),
            McpProperty.String("baseBranch", "summary, standard: target branch.", maxLength: 250),
            McpProperty.Enum("detail", "summary (default), standard, overview or expanded.", ["summary", "standard", "overview", "expanded"]),
            McpProperty.Integer("maxFiles", "Files per repository.", minimum: 1, maximum: 100),
            McpProperty.Integer("budgetTokens", "Answer size.", minimum: MinBudgetTokens, maximum: MaxBudgetTokens),
            McpProperty.String("evidenceId", "Overview id.", maxLength: 40),
            McpProperty.StringArray("evidenceIds", "Ids to expand, else the next with a diff.", maxItems: MaxExpansionIds, maxLength: 40)),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var kind = call.Arguments.StringOrNull("purpose") == "pull_request" ? GitEvidenceKind.PullRequest : GitEvidenceKind.Commit;
        var detail = call.Arguments.StringOrNull("detail") ?? "summary";
        if (detail is "overview" or "expanded")
        {
            if (kind != GitEvidenceKind.PullRequest)
                return McpResult.Refused("DetailNotSupported", McpNextAction.FixArguments, $"detail {detail} is for purpose pull_request only.");
            return detail == "overview" ? await OverviewAsync(call, context!, cancellationToken) : Expand(call, context!);
        }

        if (call.Arguments.Has("evidenceId") || call.Arguments.Has("evidenceIds") || call.Arguments.Has("budgetTokens"))
            return McpResult.Refused("ArgumentNotAllowed", McpNextAction.FixArguments, "evidenceId, evidenceIds and budgetTokens go with detail overview or expanded.");
        var repositoryIds = (call.Arguments.IntListOrNull("repositoryIds") ?? []).Distinct().ToList();
        if (repositoryIds.Count == 0)
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "Name at least one repository.");
        var mode = call.Arguments.StringOrNull("mode") == "all" ? GitCommitEvidenceMode.All : GitCommitEvidenceMode.Staged;
        var withPatches = detail == "standard";
        var maxFiles = call.Arguments.IntOrNull("maxFiles") ?? DefaultFilesFor(repositoryIds.Count);

        // Branches come from the context's stored state, never from the caller; only the base may be named.
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context!.ContextId && repositoryIds.Contains(s.WorkspaceRepository!.RepositoryId))
            .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.BranchName, s.WorkspaceRepository.DefaultBranchName })
            .ToListAsync(cancellationToken);
        var missing = repositoryIds.Except(rows.Select(r => r.RepositoryId)).ToList();
        if (missing.Count > 0)
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Not in this context: {string.Join(", ", missing)}.");

        var baseBranch = call.Arguments.StringOrNull("baseBranch")?.Trim();
        // Without a named base, each repository compares with the base gm_pull_request_create and the New Pull Request
        // dialog choose (PullRequestBaseResolver): the parent branch it was created from, else the default branch.
        Dictionary<int, string> parents = [];
        Dictionary<int, List<string>> remotes = [];
        if (kind == GitEvidenceKind.PullRequest && string.IsNullOrEmpty(baseBranch))
        {
            parents = await PullRequestBaseResolver.LoadParentBranchesAsync(
                db, context!.ContextId, rows.ToDictionary(r => r.RepositoryId, r => r.BranchName), cancellationToken);
            remotes = await PullRequestBaseResolver.LoadRemoteBranchesAsync(db, context.Workspace.WorkspaceId, repositoryIds, cancellationToken);
        }

        var scopes = new List<GitEvidenceRepositoryScope>();
        foreach (var row in rows.OrderBy(r => r.RepositoryId))
        {
            var scope = new GitEvidenceRepositoryScope { RepositoryId = row.RepositoryId };
            if (kind == GitEvidenceKind.PullRequest)
            {
                scope.HeadBranch = row.BranchName;
                if (string.IsNullOrEmpty(baseBranch) && !string.IsNullOrWhiteSpace(row.BranchName))
                {
                    var remote = remotes.GetValueOrDefault(row.RepositoryId) ?? [];
                    var choice = PullRequestBaseResolver.Choose(
                        parents.GetValueOrDefault(row.RepositoryId), row.DefaultBranchName, row.BranchName,
                        PullRequestBaseResolver.Candidates(remote, row.DefaultBranchName), remoteBranchesKnown: remote.Count > 0);
                    if (choice.Problem is { } problem)
                        return McpResult.Refused(problem.ToString(), McpNextAction.AskUser, $"Repository {row.RepositoryId}: {choice.Message}");
                    scope.BaseBranch = choice.BaseBranch;
                }
                else
                    scope.BaseBranch = string.IsNullOrEmpty(baseBranch) ? row.DefaultBranchName : baseBranch;
                if (string.IsNullOrWhiteSpace(scope.HeadBranch) || string.IsNullOrWhiteSpace(scope.BaseBranch)
                    || string.Equals(scope.HeadBranch, scope.BaseBranch, StringComparison.Ordinal))
                {
                    return McpResult.Refused("BaseBranchInvalid", McpNextAction.FixArguments,
                        $"Repository {row.RepositoryId} has no branch, no base, or is on its base branch.");
                }
            }

            scopes.Add(scope);
        }

        var limits = new GitEvidenceLimits
        {
            MaxInventoryFiles = Math.Max(maxFiles, 30),
            MaxPatchBytesPerFile = withPatches ? 1_200 : 200,
            MaxPatchBytesPerRepository = withPatches ? PatchBytesFor(scopes.Count) : 1_200,
            MaxHistoryCommits = 30,
        };
        await using var services = scopeFactory.CreateAsyncScope();
        var collection = await services.ServiceProvider.GetRequiredService<IWorkspaceAiGenerationOperations>().CollectEvidenceAsync(
            kind, context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), mode, scopes, limits, cancellationToken);
        if (collection.Failure is { } failure)
        {
            return failure.Kind switch
            {
                AiGenerationErrorKind.WorkerUnavailable => McpResult.Refused("WorkerUnavailable", McpNextAction.StartWorker, failure.Message),
                AiGenerationErrorKind.NothingToDescribe => McpResult.Query(McpQueryState.NoMatch, McpCoverage.Complete, new { contextId = context.ContextId, message = failure.Message }),
                _ => McpResult.Refused("EvidenceUnavailable", McpNextAction.None, failure.Message),
            };
        }

        var redacted = 0;
        string Clean(string text)
        {
            var clean = EvidenceRedactor.Redact(text, out var lines);
            redacted += lines;
            return clean;
        }

        var repositories = collection.Repositories.Select(r => new
        {
            repositoryId = r.RepositoryId,
            name = r.RepositoryName,
            headRef = r.HeadRef,
            headOid = r.HeadOid,
            baseRef = r.BaseRef,
            baseOid = r.BaseOid,
            mergeBaseOid = r.MergeBaseOid,
            totalFiles = r.TotalFiles,
            added = r.TotalAdded,
            deleted = r.TotalDeleted,
            files = r.Files.Take(maxFiles).Select(f => new
            {
                path = Clean(f.Path),
                oldPath = f.OldPath is null ? null : Clean(f.OldPath),
                change = f.Change,
                category = f.Category,
                added = f.Added,
                deleted = f.Deleted,
                binary = f.IsBinary ? true : (bool?)null,
                patch = withPatches && !f.IsSensitive && f.Patch is { } patch ? Clean(patch) : null,
                patchTruncated = withPatches && f.PatchTruncated ? true : (bool?)null,
            }).ToList(),
            filesNotListed = Math.Max(0, r.TotalFiles - Math.Min(maxFiles, r.Files.Count)),
            commits = r.Commits.Take(30).Select(c => new { oid = c.Oid, subject = Clean(c.Subject), files = c.FilesChanged }).ToList(),
            commitsNotListed = r.CommitsOmitted + Math.Max(0, r.Commits.Count - 30),
            dependencyCommitsLeftOut = r.DependencyCommitsLeftOut > 0 ? r.DependencyCommitsLeftOut : (int?)null,
        }).ToList();

        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
        {
            contextId = context.ContextId,
            purpose = kind == GitEvidenceKind.Commit ? "commit" : "pull_request",
            mode = kind == GitEvidenceKind.Commit ? (mode == GitCommitEvidenceMode.All ? "all" : "staged") : null,
            evidenceId = EvidenceId(kind, mode, collection.Repositories),
            redactedLines = redacted,
            repositories,
        });
    }

    /// <summary>
    /// Identity of what was described: per repository the head, base and merge base, and every listed path with its counts.
    /// The same Git state gives the same id, so an agent can tell its evidence still describes the repositories.
    /// </summary>
    public static string EvidenceId(GitEvidenceKind kind, GitCommitEvidenceMode mode, IReadOnlyList<RepositoryGitEvidence> repositories)
    {
        var text = new StringBuilder($"{kind}|{mode}");
        foreach (var r in repositories.OrderBy(r => r.RepositoryId))
        {
            text.Append('\n').Append(r.RepositoryId).Append('|').Append(r.HeadOid).Append('|').Append(r.BaseOid).Append('|').Append(r.MergeBaseOid);
            foreach (var f in r.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
                text.Append('\n').Append(f.Path).Append(':').Append(f.Change).Append(':').Append(f.Added).Append(':').Append(f.Deleted);
        }

        return "ev-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }
}
