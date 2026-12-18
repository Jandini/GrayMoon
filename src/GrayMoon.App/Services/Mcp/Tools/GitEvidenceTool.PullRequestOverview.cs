using System.Text;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Common.Ai;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The pull request overview and its expansions: the same evidence engine as GrayMoon's own generation, packed for an
/// agent under a token budget instead of per repository. An overview describes exactly the pull requests
/// <c>gm_pull_request_create</c> would open (<see cref="McpPullRequestPlans"/>), consolidates what the repositories share
/// once, names what did not fit by id, and is kept as a snapshot (<see cref="McpEvidenceSnapshots"/>) the agent expands by
/// those ids and passes to create. No provider is called.
/// </summary>
public sealed partial class GitEvidenceTool
{
    public const int DefaultBudgetTokens = 6_000;
    public const int MinBudgetTokens = 2_000;
    public const int MaxBudgetTokens = 16_000;

    /// <summary>Omitted ids named in one overview; the rest are reached with the cursor.</summary>
    public const int MaxOmittedListed = 60;

    public const int MaxExpansionIds = 100;

    private static int BudgetBytes(McpToolCall call) =>
        Math.Clamp(call.Arguments.IntOrNull("budgetTokens") ?? DefaultBudgetTokens, MinBudgetTokens, MaxBudgetTokens) * 4;

    private async Task<CallToolResult> OverviewAsync(McpToolCall call, McpContextRef context, CancellationToken cancellationToken)
    {
        if (call.Arguments.Has("baseBranch"))
            return McpResult.Refused("BaseBranchNotAllowed", McpNextAction.FixArguments,
                "An overview describes the pull requests gm_pull_request_create opens, each to the base GrayMoon resolves. Omit baseBranch.");
        if (call.Arguments.Has("maxFiles") || call.Arguments.Has("mode"))
            return McpResult.Refused("ArgumentNotAllowed", McpNextAction.FixArguments, "An overview takes no maxFiles or mode; size it with budgetTokens.");

        var selection = call.Arguments.IntListOrNull("repositoryIds");
        if (selection is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or omit it for every repository that needs a pull request.");
        var plan = await plans.PlanAsync(context, selection, cancellationToken);
        if (plan.Refusal is { } refusal)
            return refusal;

        var scope = new AiPullRequestScope(
            context.Workspace.WorkspaceId,
            new WorkspaceFeatureContextId(context.ContextId),
            plan.Planned.Select(p => new AiPullRequestRepository(p.Repository.RepositoryId, p.HeadBranch, p.BaseBranch)).ToList());
        await using var services = scopeFactory.CreateAsyncScope();
        var prepared = await services.ServiceProvider.GetRequiredService<IWorkspaceAiGenerationOperations>()
            .PreparePullRequestEvidenceAsync(scope, progress: null, cancellationToken);
        if (prepared.Failure is { } failure)
            return EvidenceFailure(failure, context.ContextId);

        var index = prepared.Index!;
        var repositoryIds = index.Repositories.Select(r => r.RepositoryId).ToList();
        var skipped = plan.Skipped.Count == 0 ? null : new
        {
            count = plan.Skipped.Count,
            repositories = plan.Skipped.Take(20).Select(s => new { repositoryId = s.Repository.RepositoryId, reason = s.Reason }).ToList(),
        };

        // Everything around the packet is counted first; the packet gets the rest of the budget.
        var budget = BudgetBytes(call);
        var frame = McpResult.Serialize(new
        {
            contextId = context.ContextId,
            purpose = "pull_request",
            detail = "overview",
            evidenceId = "ev-0000000000000000",
            writingRules = PullRequestEvidencePrompts.WritingRules,
            repositoryIds,
            skipped,
            omitted = Enumerable.Repeat("n0000", MaxOmittedListed),
            omittedCount = 0,
        });
        var packet = PullRequestEvidencePacker.Pack(index, Math.Max(0, budget - Encoding.UTF8.GetByteCount(frame) - 64), EvidenceProjection.Mcp);
        var snapshot = snapshots.Add(context.Workspace.WorkspaceId, context.ContextId, index, prepared.Commits, prepared.Fingerprint!, packet.Omitted);

        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
        {
            contextId = context.ContextId,
            purpose = "pull_request",
            detail = "overview",
            evidenceId = snapshot.Id,
            writingRules = PullRequestEvidencePrompts.WritingRules,
            // r1 is the first id, r2 the second: the aliases every line uses.
            repositoryIds,
            skipped,
            evidence = PullRequestEvidencePacker.ToAgentPayload(packet),
            partial = packet.Coverage.IsPartial,
            omitted = packet.Omitted.Count == 0 ? null : packet.Omitted.Take(MaxOmittedListed).ToList(),
            omittedCount = packet.Omitted.Count == 0 ? (int?)null : packet.Omitted.Count,
        });
    }

    private CallToolResult Expand(McpToolCall call, McpContextRef context)
    {
        var id = call.Arguments.StringOrNull("evidenceId")?.Trim();
        if (string.IsNullOrEmpty(id))
            return McpResult.Refused("EvidenceIdRequired", McpNextAction.FixArguments, "detail expanded needs the evidenceId of an overview.");
        var (snapshot, lookup) = snapshots.Get(id, context.Workspace.WorkspaceId, context.ContextId);
        if (lookup == McpEvidenceLookup.Expired)
            return McpResult.Refused("EvidenceExpired", McpNextAction.FixArguments, "This evidence is no longer kept. Ask for a new overview.");
        if (lookup == McpEvidenceLookup.ScopeMismatch)
            return McpResult.Refused("EvidenceScopeMismatch", McpNextAction.FixArguments, "This evidence belongs to another Workspace or context.");

        var ids = call.Arguments.StringListOrNull("evidenceIds");
        List<(EvidenceUnit Unit, bool ExcerptOnly)> wanted;
        var offset = 0;
        // Without ids: where each wanted fact is in the snapshot's omitted list, and how many facts have no diff.
        var positions = new List<int>();
        var withoutDiff = 0;
        if (ids is not null)
        {
            if (ids.Count == 0 || ids.Count > MaxExpansionIds)
                return McpResult.Refused("EvidenceSelectionInvalid", McpNextAction.FixArguments, $"Name 1 to {MaxExpansionIds} evidence ids.");
            wanted = [];
            var unknown = new List<string>();
            foreach (var raw in ids.Select(i => i.Trim()).Distinct(StringComparer.Ordinal))
            {
                var excerptOnly = raw.EndsWith(":excerpt", StringComparison.Ordinal);
                var unitId = excerptOnly ? raw[..^":excerpt".Length] : raw;
                if (snapshot!.Index.Unit(unitId) is { } unit && (!excerptOnly || unit.Excerpt is not null))
                    wanted.Add((unit, excerptOnly));
                else
                    unknown.Add(raw);
            }

            if (unknown.Count > 0)
                return McpResult.Refused("EvidenceSelectionInvalid", McpNextAction.FixArguments,
                    $"Not in this evidence: {string.Join(", ", unknown.Take(10))}{(unknown.Count > 10 ? ", ..." : string.Empty)}.");
        }
        else
        {
            // Without ids: the next omitted facts that have a diff, from where the last expansion without ids stopped. A
            // fact without one is only a path line; it is counted, and returned when it is named.
            offset = snapshot!.NextOmitted;
            wanted = [];
            for (var i = offset; i < snapshot.Omitted.Count; i++)
            {
                var omitted = snapshot.Omitted[i];
                var excerptOnly = omitted.EndsWith(":excerpt", StringComparison.Ordinal);
                var unit = snapshot.Index.Unit(excerptOnly ? omitted[..^":excerpt".Length] : omitted)!;
                if (unit.Excerpt is null)
                {
                    withoutDiff++;
                    continue;
                }

                wanted.Add((unit, excerptOnly));
                positions.Add(i);
            }
        }

        var budget = BudgetBytes(call);
        var aliasById = PullRequestEvidencePacker.AliasById(snapshot!.Index);
        var items = new List<object>();
        var used = 0;
        var taken = 0;
        foreach (var (unit, excerptOnly) in wanted)
        {
            var line = PullRequestEvidencePacker.Line(unit, aliasById)[2..];
            var item = new
            {
                id = unit.Id,
                line = excerptOnly ? null : line,
                diff = unit.Excerpt,
                diffPartial = unit.Excerpt is not null && unit.ExcerptPartial ? true : (bool?)null,
            };
            var cost = Encoding.UTF8.GetByteCount(McpResult.Serialize(item)) + 1;
            if (used + cost > budget && taken > 0)
                break;
            items.Add(item);
            used += cost;
            taken++;
        }

        if (!snapshot.TrySpend(used, McpEvidenceSnapshots.MaxExpandedBytes))
            return McpResult.Refused("ExpansionBudgetExhausted", McpNextAction.None,
                "This evidence was expanded as far as one snapshot allows. Write from what you have, or ask for a new overview.");
        if (ids is null && !snapshot.TryAdvance(offset, taken < wanted.Count ? positions[taken] : snapshot.Omitted.Count))
            return McpResult.Refused("ExpansionConflict", McpNextAction.FixArguments, "Another expansion of this evidence ran at the same time. Expand again.");

        var rest = wanted.Skip(taken).ToList();
        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
        {
            contextId = context.ContextId,
            detail = "expanded",
            evidenceId = snapshot.Id,
            items,
            notReturned = ids is not null && rest.Count > 0 ? rest.Select(r => r.ExcerptOnly ? r.Unit.Id + ":excerpt" : r.Unit.Id).ToList() : null,
            omittedLeft = ids is null && rest.Count > 0 ? rest.Count : (int?)null,
            withoutDiff = withoutDiff > 0 ? withoutDiff : (int?)null,
        });
    }

    private static CallToolResult EvidenceFailure(AiGenerationFailure failure, int contextId) => failure.Kind switch
    {
        AiGenerationErrorKind.WorkerUnavailable => McpResult.Refused("WorkerUnavailable", McpNextAction.StartWorker, failure.Message),
        AiGenerationErrorKind.NothingToDescribe => McpResult.Query(McpQueryState.NoMatch, McpCoverage.Complete, new { contextId, message = failure.Message }),
        _ => McpResult.Refused("EvidenceUnavailable", McpNextAction.None, failure.Message),
    };
}
