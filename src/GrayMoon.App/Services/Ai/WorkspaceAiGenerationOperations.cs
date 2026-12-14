using System.Diagnostics;
using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Ai;

/// <summary>
/// One click, one generation: resolve the provider and its model, collect bounded evidence for the captured scope in a
/// single Worker request, pack one prompt, make one provider call, and validate the answer. Every failure is specific and
/// local to the AI controls; nothing here touches staging, commits, pushes or pull request creation.
/// </summary>
public sealed class WorkspaceAiGenerationOperations(
    IWorkerBridge workerBridge,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceManifestService manifestService,
    AiProviderAvailabilityCache availability,
    WorkspaceAiProviderPins pins,
    AgentEnvironmentStore agentEnvironment,
    IOptions<GitChangesOptions> gitChangesOptions,
    IOptions<AiGenerationOptions> aiOptions,
    IWorkspaceRepositoryOperationPolicy operationPolicy,
    ILogger<WorkspaceAiGenerationOperations> logger) : IWorkspaceAiGenerationOperations
{
    public async Task<AiProviderMenu> GetProvidersAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var installed = await availability.GetAsync(workerBridge, cancellationToken);
        var pinned = await pins.GetAsync(workspaceId, cancellationToken);

        WorkspaceManifestAiRead ai;
        try
        {
            // graymoon.json is read through the Worker. Without it there is nothing to read and no notice to show:
            // the provider button is refused on click and the Worker card says why.
            ai = workerBridge.GetUnavailableReason() is null
                ? await ReadAiAsync(workspaceId, cancellationToken)
                : new WorkspaceManifestAiRead(null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading the ai section of the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            ai = new WorkspaceManifestAiRead(null, "graymoon.json could not be read.");
        }

        var options = AiProviderIds.All.Select(id =>
        {
            var cli = installed.FirstOrDefault(p => p.ProviderId == id) ?? NotReported(id);
            var choice = AiProviderConfiguration.Resolve(ai.Section, id);
            var problem = cli.IsInstalled ? choice.Error : cli.Problem;
            return new AiProviderOption(
                id,
                AiProviderIds.DisplayName(id),
                IconFor(id),
                cli.IsInstalled && choice.IsValid,
                cli.Version,
                choice.Model,
                cli.HasNoTools,
                problem);
        }).ToList();

        var unknown = AiProviderConfiguration.UnknownProviderIds(ai.Section);
        var notice = ai.Error
                     ?? (unknown.Count > 0 ? $"graymoon.json lists AI providers this GrayMoon does not know: {string.Join(", ", unknown)}. They are ignored." : null);
        return new AiProviderMenu(options, pinned, notice);
    }

    public Task PinProviderAsync(int workspaceId, string? providerId, CancellationToken cancellationToken) =>
        pins.SetAsync(workspaceId, providerId, cancellationToken);

    /// <summary>
    /// A provider this App knows but the Worker's host check did not list (an older Worker, or a partial answer).
    /// It is shown as unavailable with the reason instead of failing the whole menu or the generation.
    /// </summary>
    private static AiProviderAvailability NotReported(string providerId) =>
        new(providerId, false, null, providerId != AiProviderIds.Cursor,
            $"The Worker did not report the {AiProviderIds.DisplayName(providerId)} CLI. Update the Worker and try again.");

    public async Task<AiGenerationResult<GeneratedCommitMessage>> GenerateCommitMessageAsync(
        AiCommitScope scope,
        string providerId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (scope.Repositories.Count == 0)
            return AiGenerationResult<GeneratedCommitMessage>.Fail(providerId, AiGenerationErrorKind.NothingToDescribe, "There is nothing to commit.");

        // The message describes what will be committed. A repository that is read only or on a tag is never
        // committed, so its changes are not read, whatever the caller listed.
        var eligibility = await operationPolicy.PartitionAsync(
            scope.WorkspaceId,
            scope.ContextId,
            RepositoryOperation.CommitGitChanges,
            scope.Repositories.Select(r => r.RepositoryId).ToList(),
            cancellationToken: cancellationToken);
        var leftOut = eligibility.Skipped.Select(skip => skip.RepositoryId).ToHashSet();
        var described = scope.Repositories.Where(r => !leftOut.Contains(r.RepositoryId)).ToList();
        if (described.Count == 0)
        {
            var onTag = eligibility.Skipped.Any(skip => skip.Reason == RepositoryOperationReason.OnTag);
            var readOnly = eligibility.Skipped.Any(skip => skip.Reason != RepositoryOperationReason.OnTag);
            var why = onTag && readOnly ? "read only or on a tag" : onTag ? "on a tag" : "read only";
            return AiGenerationResult<GeneratedCommitMessage>.Fail(providerId, AiGenerationErrorKind.NothingToDescribe, $"There is nothing to commit: the repositories with changes are {why}.");
        }

        var repositories = described
            .Select(r => new GitEvidenceRepositoryScope { RepositoryId = r.RepositoryId })
            .ToList();
        var branches = described.ToDictionary(r => r.RepositoryId, r => r.BranchName);

        var run = await RunAsync(
            GitEvidenceKind.Commit,
            scope.WorkspaceId,
            scope.ContextId,
            scope.Mode,
            repositories,
            providerId,
            AiPromptBudget.Commit,
            perFileBytes: 1_500,
            "the commit message",
            progress,
            evidence =>
            {
                foreach (var repository in evidence)
                    repository.HeadRef = branches.GetValueOrDefault(repository.RepositoryId);
                return AiPromptBuilder.BuildCommit(evidence, scope.Mode, AiPromptBudget.Commit);
            },
            cancellationToken);
        if (run.Failure is not null)
            return AiGenerationResult<GeneratedCommitMessage>.Fail(providerId, run.Failure.Kind, run.Failure.Message, run.Coverage);

        return AiGeneratedTextParser.TryParseCommit(run.Json, out var message, out var error)
            ? new AiGenerationResult<GeneratedCommitMessage>(message, null, providerId, run.Coverage, AcceptedWarning(run.Warning, AiGenerationWarning.CommitUserMessage))
            : AiGenerationResult<GeneratedCommitMessage>.Fail(providerId, AiGenerationErrorKind.InvalidOutput, error!, run.Coverage);
    }

    public async Task<AiGenerationResult<GeneratedPullRequestText>> GeneratePullRequestTextAsync(
        AiPullRequestScope scope,
        string providerId,
        CancellationToken cancellationToken)
    {
        if (scope.Repositories.Count == 0)
            return AiGenerationResult<GeneratedPullRequestText>.Fail(providerId, AiGenerationErrorKind.NothingToDescribe, "There are no pull requests to describe.");
        if (scope.Repositories.GroupBy(r => r.RepositoryId).Any(g => g.Count() > 1))
            return AiGenerationResult<GeneratedPullRequestText>.Fail(providerId, AiGenerationErrorKind.Evidence, "A repository is listed twice.");

        // The selected target is the only base: a missing or identical one is an error, never a default branch.
        var invalid = scope.Repositories
            .Where(r => string.IsNullOrWhiteSpace(r.HeadBranch)
                        || string.IsNullOrWhiteSpace(r.BaseBranch)
                        || string.Equals(r.HeadBranch, r.BaseBranch, StringComparison.Ordinal))
            .ToList();
        if (invalid.Count > 0)
            return AiGenerationResult<GeneratedPullRequestText>.Fail(providerId, AiGenerationErrorKind.Evidence,
                "Choose a target branch (different from the source) for every repository first.");

        var repositories = scope.Repositories
            .Select(r => new GitEvidenceRepositoryScope { RepositoryId = r.RepositoryId, HeadBranch = r.HeadBranch, BaseBranch = r.BaseBranch })
            .ToList();

        var run = await RunAsync(
            GitEvidenceKind.PullRequest,
            scope.WorkspaceId,
            scope.ContextId,
            GitCommitEvidenceMode.Staged,
            repositories,
            providerId,
            AiPromptBudget.PullRequest,
            perFileBytes: 1_200,
            "the pull request text",
            progress: null,
            evidence => AiPromptBuilder.BuildPullRequest(evidence, AiPromptBudget.PullRequest),
            cancellationToken);
        if (run.Failure is not null)
            return AiGenerationResult<GeneratedPullRequestText>.Fail(providerId, run.Failure.Kind, run.Failure.Message, run.Coverage);

        return AiGeneratedTextParser.TryParsePullRequest(run.Json, out var text, out var error)
            ? new AiGenerationResult<GeneratedPullRequestText>(text, null, providerId, run.Coverage, AcceptedWarning(run.Warning, AiGenerationWarning.PullRequestUserMessage))
            : AiGenerationResult<GeneratedPullRequestText>.Fail(providerId, AiGenerationErrorKind.InvalidOutput, error!, run.Coverage);
    }

    /// <summary>
    /// The Worker's bounded evidence for the scope, with no provider check and nothing written: the half of a generation
    /// that <c>gm_git_evidence</c> shares. Repository names come from this Workspace's links, never from the caller. All
    /// or nothing: a failed comparison, a merge conflict or no change at all is a failure that names the reason.
    /// </summary>
    public async Task<GitEvidenceCollection> CollectEvidenceAsync(
        GitEvidenceKind kind,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        GitCommitEvidenceMode mode,
        IReadOnlyList<GitEvidenceRepositoryScope> repositories,
        GitEvidenceLimits limits,
        CancellationToken cancellationToken)
    {
        if (repositories.Count == 0)
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.NothingToDescribe, "No repository was named.");
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.WorkerUnavailable, unavailable);

        var names = await RepositoryNamesAsync(workspaceId, repositories.Select(r => r.RepositoryId).ToList(), cancellationToken);
        if (repositories.Any(r => !names.ContainsKey(r.RepositoryId)))
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.Evidence, "A repository is not part of this Workspace.");
        foreach (var repository in repositories)
            repository.RepositoryName = names[repository.RepositoryId];

        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        if (string.IsNullOrWhiteSpace(args.WorkspaceRoot))
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.Evidence, "Workspace root is not configured.");

        var evidenceResponse = await workerBridge.SendCommandAsync(
            WorkerHubMethods.CollectGitEvidence,
            new
            {
                workspaceRoot = args.WorkspaceRoot,
                workspaceRepositoryName = args.WorkspaceRepositoryName,
                workspaceName = args.WorkspaceFolderName,
                maxParallelOperations = Math.Max(1, gitChangesOptions.Value.MaxParallelRepositoryOperations),
                kind,
                commitMode = mode,
                repositories,
                limits,
            },
            cancellationToken);
        var evidence = evidenceResponse.Success
            ? WorkerResponseJson.DeserializeWorkerResponse<CollectGitEvidenceWorkerResponse>(evidenceResponse.Data)
            : null;
        if (evidence is null)
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.Evidence, evidenceResponse.Error ?? "The Worker could not collect the Git changes.");

        var failed = evidence.Repositories.Where(r => !r.Success).ToList();
        if (failed.Count > 0)
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.Evidence, Describe(failed));

        var conflicted = evidence.Repositories.Where(r => r.ConflictedPaths.Count > 0).ToList();
        if (conflicted.Count > 0)
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.Evidence,
                $"Resolve the merge conflicts first ({string.Join(", ", conflicted.Select(r => r.RepositoryName))}).");

        if (evidence.Repositories.Sum(r => r.TotalFiles) == 0)
            return GitEvidenceCollection.Fail(AiGenerationErrorKind.NothingToDescribe,
                kind == GitEvidenceKind.Commit ? "There are no changes to describe in the selected scope." : "The branches have no file changes to describe.");

        // One decision for the whole evidence, for New Pull Request and gm_git_evidence alike: chore(deps) commits are left
        // out of the history unless no repository has any other commit.
        if (kind == GitEvidenceKind.PullRequest)
            DependencyUpdateCommits.Apply(evidence.Repositories);

        return new GitEvidenceCollection(evidence.Repositories, null, evidence.ElapsedMs);
    }

    private async Task<GenerationRun> RunAsync(
        GitEvidenceKind kind,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        GitCommitEvidenceMode mode,
        List<GitEvidenceRepositoryScope> repositories,
        string providerId,
        AiPromptBudget budget,
        int perFileBytes,
        string subject,
        IProgress<OperationProgress>? progress,
        Func<IReadOnlyList<RepositoryGitEvidence>, PreparedAiPrompt> buildPrompt,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        if (!AiProviderIds.IsKnown(providerId))
            return GenerationRun.Fail(AiGenerationErrorKind.Configuration, $"Unknown AI provider \"{providerId}\".");
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return GenerationRun.Fail(AiGenerationErrorKind.WorkerUnavailable, unavailable);

        // Provider and model first: a CLI that is missing or a broken configuration fails before any Git work.
        var ai = await ReadAiAsync(workspaceId, cancellationToken);
        if (ai.Error is not null)
            return GenerationRun.Fail(AiGenerationErrorKind.Configuration, ai.Error);
        var choice = AiProviderConfiguration.Resolve(ai.Section, providerId);
        if (!choice.IsValid)
            return GenerationRun.Fail(AiGenerationErrorKind.Configuration, choice.Error!);
        var cli = (await availability.GetAsync(workerBridge, cancellationToken)).FirstOrDefault(p => p.ProviderId == providerId) ?? NotReported(providerId);
        if (!cli.IsInstalled)
            return GenerationRun.Fail(AiGenerationErrorKind.NotInstalled, cli.Problem ?? $"{AiProviderIds.DisplayName(providerId)} CLI is not available on the Worker.");

        // Collection budget per repository: an even share of the evidence budget, never below a useful minimum, so a
        // large selection cannot read more than the prompt could ever use.
        var evidenceChars = (int)(budget.MaxChars * 0.6);
        var limits = new GitEvidenceLimits
        {
            MaxPatchBytesPerFile = perFileBytes,
            MaxPatchBytesPerRepository = Math.Clamp(evidenceChars / repositories.Count, 1_200, 8_000),
            MaxInventoryFiles = repositories.Count > 10 ? 60 : 200,
            MaxHistoryCommits = repositories.Count > 10 ? 60 : 200,
        };

        progress.Report($"Collecting the changes of {repositories.Count} repositor{(repositories.Count == 1 ? "y" : "ies")}...");
        var evidence = await CollectEvidenceAsync(kind, workspaceId, contextId, mode, repositories, limits, cancellationToken);
        if (evidence.Failure is { } evidenceFailure)
            return GenerationRun.Fail(evidenceFailure.Kind, evidenceFailure.Message);
        var evidenceMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        var prompt = buildPrompt(evidence.Repositories);
        var promptMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // The commit overlay names the provider only. The model is still sent to the CLI.
        var model = kind == GitEvidenceKind.Commit || choice.Model is null ? string.Empty : $" ({choice.Model})";
        progress.Report($"Writing {subject} with {AiProviderIds.DisplayName(providerId)}{model}...");
        var (generation, answer) = await SendGenerationAsync(providerId, choice.Model, prompt, cancellationToken);

        // The provider's adapter recognized a failure that an environment variable fixes (Cursor behind a company
        // proxy). Store the variable once and ask once more. A run that already had the variable carries no fix, and
        // the second answer's fix is ignored, so this can never loop.
        AgentEnvironmentVariable? addedVariable = null;
        if (answer is { Success: false } && answer.EnvironmentFix?.ToFix() is { } fix)
        {
            addedVariable = await agentEnvironment.ApplyFixAsync(providerId, fix, cancellationToken);
            if (addedVariable is not null)
            {
                progress.Report($"Added the environment variable {addedVariable.Name} for {AiProviderIds.DisplayName(providerId)}. Trying again...");
                (generation, answer) = await SendGenerationAsync(providerId, choice.Model, prompt, cancellationToken);
            }
        }

        var outcome = answer switch
        {
            null => GenerationRun.Fail(AiGenerationErrorKind.ProviderFailed, generation.Error ?? "The Worker did not return an answer.", prompt.Coverage),
            { Success: true, Json: not null } => new GenerationRun(answer.Json, null, prompt.Coverage, answer.Warning?.ToWarning()),
            _ => GenerationRun.Fail(answer.ErrorKind == AiGenerationErrorKind.None ? AiGenerationErrorKind.ProviderFailed : answer.ErrorKind,
                answer.ErrorMessage ?? "The AI provider did not answer.", prompt.Coverage),
        };
        // The request went to the provider with this model, whatever it answered: the definition now names it, so the
        // model in use is visible and can be changed there. A run that stopped earlier used no model and records nothing.
        var recorded = await manifestService.RecordAiProviderInUseAsync(workspaceId, providerId, choice.Model, cancellationToken);
        if (!recorded.Success)
        {
            // The text is kept. The warning slot holds one notice; when it is taken, or the run failed, the log has it.
            logger.LogWarning(
                "The AI provider in use was not written to the Workspace definition. WorkspaceId={WorkspaceId} Provider={Provider} Error={Error}",
                workspaceId, providerId, recorded.Error);
            if (outcome.Failure is null && outcome.Warning is null && addedVariable is null)
                outcome = outcome with { Warning = AiGenerationWarning.DefinitionNotUpdated(providerId, recorded.Error ?? "the file could not be written.") };
        }

        if (addedVariable is not null)
        {
            // The user is always told that GrayMoon changed the Environment list, whether the second run answered or not.
            outcome = outcome.Failure is { } failure
                ? outcome with { Failure = failure with { Message = $"{failure.Message} GrayMoon added the environment variable {addedVariable.Name} for {AiProviderIds.DisplayName(providerId)} (Worker, Environment) and tried again." } }
                : outcome with { Warning = AiGenerationWarning.EnvironmentVariableAdded(providerId, addedVariable.Name) };
        }

        logger.LogInformation(
            "AI generation. Kind={Kind} Provider={Provider} ModelSet={ModelSet} Repositories={Repositories} ChangedFiles={ChangedFiles} ExcerptFiles={ExcerptFiles} HistoryCommits={HistoryCommits} HistoryShown={HistoryShown} RedactedLines={RedactedLines} Partial={Partial} EstimatedTokens={EstimatedTokens} EvidenceMs={EvidenceMs} WorkerEvidenceMs={WorkerEvidenceMs} PromptMs={PromptMs} ProviderMs={ProviderMs} TotalMs={TotalMs} Outcome={Outcome} WarningCode={WarningCode} CorrelationId={CorrelationId}",
            kind, providerId, choice.Model is not null, prompt.Coverage.Repositories, prompt.Coverage.ChangedFiles, prompt.Coverage.FilesWithExcerpts,
            prompt.Coverage.HistoryCommits, prompt.Coverage.HistoryShown, prompt.Coverage.RedactedLines, prompt.Coverage.IsPartial, prompt.EstimatedTokens, evidenceMs, evidence.ElapsedMs, promptMs - evidenceMs,
            answer?.ElapsedMs, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, outcome.Failure?.Kind ?? AiGenerationErrorKind.None,
            outcome.Warning?.Code, outcome.Warning?.CorrelationId);
        return outcome;
    }

    /// <summary>
    /// One Worker <c>GenerateAiText</c> call with the variables listed for the provider (Worker page, Environment), read
    /// fresh each time so a variable stored a moment ago is part of the next call.
    /// </summary>
    private async Task<(WorkerCommandResponse Response, GenerateAiTextWorkerResponse? Answer)> SendGenerationAsync(
        string providerId,
        string? model,
        PreparedAiPrompt prompt,
        CancellationToken cancellationToken)
    {
        var environment = await agentEnvironment.ResolveAsync(providerId, cancellationToken);
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.GenerateAiText,
            new
            {
                providerId,
                model,
                systemPrompt = prompt.SystemPrompt,
                userPrompt = prompt.UserPrompt,
                jsonSchema = prompt.JsonSchema,
                timeoutSeconds = Math.Clamp(aiOptions.Value.TimeoutSeconds, 10, 600),
                environment = environment.Count == 0 ? null : environment,
            },
            cancellationToken);
        return (response, response.Success
            ? WorkerResponseJson.DeserializeWorkerResponse<GenerateAiTextWorkerResponse>(response.Data)
            : null);
    }

    /// <summary>
    /// Attaches a warning only after consumer validation succeeded; never promote an unvalidated Worker candidate. The
    /// App's own notices (it added an environment variable, it could not update graymoon.json) keep their text; a Worker
    /// candidate gets the consumer's copy.
    /// </summary>
    private static AiGenerationWarning? AcceptedWarning(AiGenerationWarning? candidate, string userMessage) =>
        candidate is null ? null
        : candidate.Code is AiGenerationWarningCodes.EnvironmentVariableAdded or AiGenerationWarningCodes.DefinitionNotUpdated ? candidate
        : candidate with { Message = userMessage };

    private static string Describe(IReadOnlyList<RepositoryGitEvidence> failed)
    {
        var shown = failed.Take(3).Select(r => $"{r.RepositoryName}: {r.ErrorMessage}");
        var more = failed.Count > 3 ? $" (and {failed.Count - 3} more)" : string.Empty;
        return $"Cannot describe every repository, so nothing was generated. {string.Join(" ", shown)}{more}";
    }

    private async Task<WorkspaceManifestAiRead> ReadAiAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var (section, error) = await manifestService.ReadAiAsync(workspaceId, cancellationToken);
        return new WorkspaceManifestAiRead(section, error);
    }

    private async Task<Dictionary<int, string>> RepositoryNamesAsync(int workspaceId, IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && repositoryIds.Contains(l.RepositoryId) && l.Repository != null)
            .Select(l => new { l.RepositoryId, l.Repository!.RepositoryName })
            .ToDictionaryAsync(l => l.RepositoryId, l => l.RepositoryName, cancellationToken);
    }

    /// <summary>The provider's icon under <c>wwwroot</c>, or empty for an id this App has no icon for. Also used by the Worker page's Environment tab.</summary>
    internal static string IconFor(string providerId) => providerId switch
    {
        AiProviderIds.Claude => "icons/claude.svg",
        AiProviderIds.Codex => "icons/codex.svg",
        AiProviderIds.Cursor => "icons/cursor.svg",
        _ => string.Empty,
    };

    private sealed record WorkspaceManifestAiRead(GrayMoon.Common.Manifest.WorkspaceManifestAi? Section, string? Error);

    private sealed record GenerationRun(string? Json, AiGenerationFailure? Failure, AiEvidenceCoverage? Coverage, AiGenerationWarning? Warning = null)
    {
        public static GenerationRun Fail(AiGenerationErrorKind kind, string message, AiEvidenceCoverage? coverage = null) =>
            new(null, new AiGenerationFailure(kind, message), coverage);
    }

    internal sealed class CollectGitEvidenceWorkerResponse
    {
        [JsonPropertyName("repositories")]
        public List<RepositoryGitEvidence> Repositories { get; set; } = [];

        [JsonPropertyName("elapsedMs")]
        public long ElapsedMs { get; set; }
    }

    internal sealed class GenerateAiTextWorkerResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("json")]
        public string? Json { get; set; }

        [JsonPropertyName("errorKind")]
        public AiGenerationErrorKind ErrorKind { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("elapsedMs")]
        public long ElapsedMs { get; set; }

        [JsonPropertyName("warning")]
        public AiGenerationWarningDto? Warning { get; set; }

        [JsonPropertyName("environmentFix")]
        public AgentEnvironmentFixDto? EnvironmentFix { get; set; }
    }
}
