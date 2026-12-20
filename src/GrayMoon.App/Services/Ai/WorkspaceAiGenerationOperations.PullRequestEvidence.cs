using System.Diagnostics;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;

namespace GrayMoon.App.Services.Ai;

/// <summary>
/// Pull request evidence through the evidence engine: discovery of every repository (refs, inventory, history, no
/// patch), then enrichment of the files that matter between the immutable commits discovery found, then one index for
/// the whole comparison. A repository whose two commits are the ones a cached entry was read between is not read again.
/// </summary>
public sealed partial class WorkspaceAiGenerationOperations
{
    /// <summary>At most this many provider calls read parts of the evidence before the final one writes the text.</summary>
    internal const int MaxMapCalls = 8;

    private AgentEnvironmentStore AgentEnvironment => agentEnvironment;

    private const int MaxEnrichmentFilesPerRepository = 400;

    public async Task<PullRequestEvidencePreparation> PreparePullRequestEvidenceAsync(
        AiPullRequestScope scope,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        if (ValidatePullRequestScope(scope) is { } invalid)
            return PullRequestEvidencePreparation.Fail(invalid);
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return PullRequestEvidencePreparation.Fail(new AiGenerationFailure(AiGenerationErrorKind.WorkerUnavailable, unavailable));

        var count = scope.Repositories.Count;
        var context = scope.ContextId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cached = scope.Repositories.ToDictionary(
            r => r.RepositoryId,
            r => evidenceCache.Get(PullRequestEvidenceCache.Key(scope.WorkspaceId, context, r.RepositoryId, r.HeadBranch, r.BaseBranch)));
        var discoveryScopes = scope.Repositories.Select(r => new GitEvidenceRepositoryScope
        {
            RepositoryId = r.RepositoryId,
            HeadBranch = r.HeadBranch,
            BaseBranch = r.BaseBranch,
            ExpectedHeadOid = cached[r.RepositoryId]?.HeadOid,
            ExpectedBaseOid = cached[r.RepositoryId]?.BaseOid,
        }).ToList();
        var limits = new GitEvidenceLimits
        {
            MaxPatchBytesPerFile = 1_200,
            MaxPatchBytesPerRepository = Math.Clamp(96_000 / count, 1_500, 12_000),
            MaxInventoryFiles = count > 50 ? 100 : 200,
            MaxHistoryCommits = count > 10 ? 60 : 200,
        };

        progress.Report($"Reading the branches of {count} repositor{(count == 1 ? "y" : "ies")}...");
        var discovery = await SendEvidenceAsync(GitEvidenceKind.PullRequest, GitEvidencePhase.Discovery, scope.WorkspaceId, scope.ContextId,
            GitCommitEvidenceMode.Staged, discoveryScopes, limits, cancellationToken);
        if (discovery.Failure is { } discoveryFailure)
            return PullRequestEvidencePreparation.Fail(discoveryFailure);

        var discovered = discovery.Repositories.ToDictionary(r => r.RepositoryId);
        var fresh = discovery.Repositories.Where(r => !r.Unchanged).ToList();
        if (discovery.Repositories.Any(r => r.Unchanged && cached.GetValueOrDefault(r.RepositoryId) is null))
            return PullRequestEvidencePreparation.Fail(new AiGenerationFailure(AiGenerationErrorKind.Evidence, "The Worker reported a repository as unchanged that was never read."));

        var all = scope.Repositories.Select(r => discovered[r.RepositoryId].Unchanged ? cached[r.RepositoryId]!.Evidence : discovered[r.RepositoryId]).ToList();
        if (all.Sum(r => r.TotalFiles) == 0)
            return PullRequestEvidencePreparation.Fail(new AiGenerationFailure(AiGenerationErrorKind.NothingToDescribe, "The branches have no file changes to describe."));

        // Enrichment: the files whose patch decides a fact (project files), the most relevant ones for excerpts, and only
        // the identity of files that may be the same change as in another repository.
        var plans = PlanEnrichment(fresh, all, count);
        if (plans.Count > 0)
        {
            progress.Report($"Reading the changes of {plans.Count} repositor{(plans.Count == 1 ? "y" : "ies")}...");
            var enrichment = await SendEvidenceAsync(GitEvidenceKind.PullRequest, GitEvidencePhase.Enrichment, scope.WorkspaceId, scope.ContextId,
                GitCommitEvidenceMode.Staged, plans, limits, cancellationToken);
            if (enrichment.Failure is { } enrichmentFailure)
                return PullRequestEvidencePreparation.Fail(enrichmentFailure);
            foreach (var enriched in enrichment.Repositories)
                Merge(discovered[enriched.RepositoryId], enriched);
        }

        var redacted = 0;
        var reused = 0;
        var evidence = new List<RepositoryGitEvidence>(count);
        foreach (var repository in scope.Repositories)
        {
            var found = discovered[repository.RepositoryId];
            PullRequestEvidenceCache.Entry entry;
            if (found.Unchanged)
            {
                entry = cached[repository.RepositoryId]!;
                reused++;
            }
            else
            {
                entry = evidenceCache.Store(PullRequestEvidenceCache.Key(scope.WorkspaceId, context, repository.RepositoryId, repository.HeadBranch, repository.BaseBranch), found);
            }

            redacted += entry.RedactedLines;
            evidence.Add(entry.Evidence);
        }

        var index = PullRequestEvidenceAggregator.Build(evidence);
        index = index with { RedactedLines = index.RedactedLines + redacted };
        var commits = scope.Repositories
            .Select(r => evidence.First(e => e.RepositoryId == r.RepositoryId))
            .Select(e => new PullRequestEvidenceCommits(
                e.RepositoryId,
                scope.Repositories.First(r => r.RepositoryId == e.RepositoryId).HeadBranch,
                scope.Repositories.First(r => r.RepositoryId == e.RepositoryId).BaseBranch,
                e.HeadOid ?? string.Empty,
                e.BaseOid ?? string.Empty))
            .ToList();
        return new PullRequestEvidencePreparation(
            index,
            commits,
            PullRequestEvidencePreparation.FingerprintOf(commits),
            null,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            reused);
    }

    /// <summary>The selected target is the only base: a missing or identical one is an error, never a default branch.</summary>
    internal static AiGenerationFailure? ValidatePullRequestScope(AiPullRequestScope scope)
    {
        if (scope.Repositories.Count == 0)
            return new AiGenerationFailure(AiGenerationErrorKind.NothingToDescribe, "There are no pull requests to describe.");
        if (scope.Repositories.GroupBy(r => r.RepositoryId).Any(g => g.Count() > 1))
            return new AiGenerationFailure(AiGenerationErrorKind.Evidence, "A repository is listed twice.");
        if (scope.Repositories.Any(r => string.IsNullOrWhiteSpace(r.HeadBranch)
                                        || string.IsNullOrWhiteSpace(r.BaseBranch)
                                        || string.Equals(r.HeadBranch, r.BaseBranch, StringComparison.Ordinal)))
            return new AiGenerationFailure(AiGenerationErrorKind.Evidence, "Choose a target branch (different from the source) for every repository first.");
        return null;
    }

    /// <summary>
    /// Which files each changed repository reads in the enrichment phase. Deterministic for equal input: project files
    /// first (their patch is the dependency fact), then the most relevant files by the classifier's score, then, as
    /// identities only, files whose path and size also appear in another repository.
    /// </summary>
    internal static List<GitEvidenceRepositoryScope> PlanEnrichment(
        IReadOnlyList<RepositoryGitEvidence> fresh,
        IReadOnlyList<RepositoryGitEvidence> all,
        int repositoryCount)
    {
        var excerptFiles = repositoryCount <= 10 ? 24 : repositoryCount <= 50 ? 8 : 4;
        var shared = all
            .SelectMany(r => r.Files.Select(f => (r.RepositoryId, Key: (f.Path, f.Added, f.Deleted))))
            .GroupBy(x => x.Key)
            .Where(g => g.Select(x => x.RepositoryId).Distinct().Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        var plans = new List<GitEvidenceRepositoryScope>();
        foreach (var repository in fresh.OrderBy(r => r.RepositoryId))
        {
            var readable = repository.Files
                .Where(f => !f.IsSensitive && !f.IsBinary && !f.IsSubmodule && f.Added is not null)
                .ToList();
            var chosen = new List<GitEvidenceFileRequest>();
            var taken = new HashSet<string>(StringComparer.Ordinal);
            void Take(GitEvidenceFile file, bool hashOnly)
            {
                if (chosen.Count < MaxEnrichmentFilesPerRepository && taken.Add(file.Path))
                    chosen.Add(new GitEvidenceFileRequest { Path = file.Path, OldPath = file.OldPath, Added = file.Added, Deleted = file.Deleted, HashOnly = hashOnly });
            }

            foreach (var file in readable.Where(f => f.Category == GitEvidenceFileCategory.Project).OrderBy(f => f.Path, StringComparer.Ordinal).Take(40))
                Take(file, hashOnly: false);
            foreach (var file in readable
                         .Where(f => f.Category != GitEvidenceFileCategory.Project && GitEvidenceClassifier.Score(f) > 0)
                         .OrderByDescending(GitEvidenceClassifier.Score).ThenBy(f => f.Path, StringComparer.Ordinal)
                         .Take(excerptFiles))
                Take(file, hashOnly: false);
            foreach (var file in readable.Where(f => shared.Contains((f.Path, f.Added, f.Deleted))).OrderBy(f => f.Path, StringComparer.Ordinal))
                Take(file, hashOnly: true);

            if (chosen.Count == 0)
                continue;
            plans.Add(new GitEvidenceRepositoryScope
            {
                RepositoryId = repository.RepositoryId,
                RepositoryName = repository.RepositoryName,
                HeadOid = repository.HeadOid,
                MergeBaseOid = repository.MergeBaseOid,
                Files = chosen,
            });
        }

        return plans;
    }

    /// <summary>Copies the patches the enrichment read onto the discovered inventory, by path.</summary>
    internal static void Merge(RepositoryGitEvidence discovered, RepositoryGitEvidence enriched)
    {
        var byPath = enriched.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        foreach (var file in discovered.Files)
        {
            if (!byPath.TryGetValue(file.Path, out var read))
                continue;
            file.Patch = read.Patch;
            file.PatchTruncated = read.PatchTruncated;
            file.PatchHash = read.PatchHash;
        }

        discovered.PatchReadTruncated |= enriched.PatchReadTruncated;
    }

    /// <summary>
    /// The prompt for the final provider call: one packet when the significant evidence fits, else a bounded hierarchy
    /// whose parts are read by earlier calls (<paramref name="ask"/>) into ledgers that cite evidence ids.
    /// </summary>
    private static async Task<PromptOrFailure> BuildPullRequestPromptAsync(
        PullRequestEvidenceIndex index,
        AiPromptBudget budget,
        Func<PreparedAiPrompt, string, Task<(string? Json, AiGenerationFailure? Failure)>> ask)
    {
        var (single, packet) = PullRequestEvidencePrompts.BuildSingle(index, budget);
        if (!packet.Coverage.RequiresHierarchy)
            return new PromptOrFailure(single, null, 1);

        var partBudget = PullRequestEvidencePrompts.AvailableBytes(budget, PullRequestEvidencePrompts.MapSystemPrompt, PullRequestEvidencePrompts.LedgerSchema);
        var partition = PullRequestEvidencePartitioner.Partition(index, partBudget, MaxMapCalls);
        var ledgers = new List<EvidenceLedger>();
        for (var i = 0; i < partition.Parts.Count; i++)
        {
            var part = partition.Parts[i];
            var (prompt, _) = PullRequestEvidencePrompts.BuildMap(part, budget);
            var (json, failure) = await ask(prompt, $"Reading part {i + 1} of {partition.Parts.Count} of the changes");
            if (failure is not null)
                return new PromptOrFailure(null, failure, i + 1);
            var allowed = part.Units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
            if (!PullRequestEvidencePrompts.TryParseLedger(json, allowed, out var ledger, out var error))
                return new PromptOrFailure(null, new AiGenerationFailure(AiGenerationErrorKind.InvalidOutput, error!), i + 1);
            ledgers.Add(ledger!);
        }

        var available = PullRequestEvidencePrompts.AvailableBytes(budget, PullRequestEvidencePrompts.PullRequestSystemPrompt, AiOutputSchemas.PullRequest);
        var shared = PullRequestEvidencePacker.Pack(partition.Shared, available / 2, EvidenceProjection.Cli);
        return new PromptOrFailure(PullRequestEvidencePrompts.BuildReduce(shared, ledgers, partition.NotSummarized, budget), null, partition.Parts.Count + 1);
    }

    private sealed record PromptOrFailure(PreparedAiPrompt? Prompt, AiGenerationFailure? Failure, int Calls);
}
