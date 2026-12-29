using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Services.Features;

public sealed partial class WorkspaceFeatureOperations
{
    /// <summary>
    /// What this Create did on the remote so far. Kept outside the stage, so that every way out of Create (a refusal,
    /// an Abort, an exception) can still say it.
    /// </summary>
    private sealed class ParentPublicationLog
    {
        private readonly ConcurrentQueue<ParentBranchPublication> _published = new();
        private readonly ConcurrentQueue<ParentBranchPublication> _foundThere = new();
        private readonly ConcurrentQueue<ParentBranchPublication> _unconfirmed = new();
        private bool _pushesStarted;

        public IReadOnlyList<ParentBranchPublication> Published => ByRepository(_published);

        public IReadOnlyList<ParentBranchPublication> FoundThere => ByRepository(_foundThere);

        private static IReadOnlyList<ParentBranchPublication> ByRepository(IEnumerable<ParentBranchPublication> publications) =>
            [.. publications.OrderBy(p => p.RepositoryName, StringComparer.OrdinalIgnoreCase)];

        /// <summary>Set before the first push. From then on the result has something to say, also after an Abort.</summary>
        public bool PushesStarted { get => Volatile.Read(ref _pushesStarted); set => Volatile.Write(ref _pushesStarted, value); }

        public void AddPublished(ParentBranchPublication publication) => _published.Enqueue(publication);

        /// <summary>
        /// The push found the branch there at that commit. A push that was sent again after a lost answer finds its own
        /// work, so this Create may have published it.
        /// </summary>
        public void AddFoundThere(ParentBranchPublication publication) => _foundThere.Enqueue(publication);

        /// <summary>The push was sent and its answer never came: the branch may be on the remote.</summary>
        public void AddUnconfirmed(ParentBranchPublication publication) => _unconfirmed.Enqueue(publication);

        /// <summary>The result of this Create with what it did on the remote; a failure says it in its text too.</summary>
        public CreateFeatureResult Complete(CreateFeatureResult result) =>
            result with
            {
                PublishedParentBranches = Published,
                ParentBranchesFoundOnRemote = FoundThere,
                Repositories = result.Repositories?.Select(r => r with
                {
                    PublishedParent = _published.FirstOrDefault(p => p.RepositoryId == r.RepositoryId)?.BranchName,
                }).ToList(),
                Error = result.Success || (_published.IsEmpty && _foundThere.IsEmpty && _unconfirmed.IsEmpty)
                    ? result.Error
                    : Append(result.Error ?? result.Condition ?? "Feature creation failed")
            };

        private string Append(string message)
        {
            var text = message.TrimEnd(' ', '.') + ".";
            if (!_published.IsEmpty)
                text += $" Published on the remote and not taken back: {ParentBranchPublication.Describe(_published)}.";
            if (!_foundThere.IsEmpty)
                text += $" On the remote now (published or already there) and not taken back: {ParentBranchPublication.Describe(_foundThere)}.";
            if (!_unconfirmed.IsEmpty)
                text += $" Not confirmed, may be on the remote: {ParentBranchPublication.Describe(_unconfirmed)}.";
            return text;
        }
    }

    /// <summary>
    /// A pull request of the Feature goes to the branch the Feature was created from, so that branch must be on the
    /// remote. Every parent branch without a remote-tracking ref is checked by the Worker, which fetches first; when
    /// all of them can be published by name (the remote already has their commits), they are. Two phases: one refusal
    /// in the check and nothing is published anywhere. A published name stays when a later one fails.
    /// <para>
    /// Repositories on a tag, read only ones and ones without an origin have no parent branch to publish, and a push to
    /// an archived one is rejected by the provider: they join the Feature as they always did.
    /// </para>
    /// Returns null when Create goes on, else its result.
    /// </summary>
    private async Task<CreateFeatureResult?> PublishParentBranchesAsync(
        int workspaceId,
        WorkspaceFeatureContextId specialContextId,
        IReadOnlyList<WorkspaceRepositoryLink> links,
        HeadSnapshot snapshot,
        ParentPublicationConsent? consent,
        ParentPublicationLog log,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var candidates = links
            .Where(link => MayNeedPublication(link, snapshot))
            .Select(link =>
            {
                var name = link.Repository!.RepositoryName;
                return new ParentBranchPublication(link.RepositoryId, name, snapshot.Branches[name].Trim(), snapshot.Commits[name]);
            })
            .ToList();
        if (candidates.Count == 0)
            return null;

        var workerArgs = await pathResolver.GetWorkerArgsAsync(specialContextId, cancellationToken);
        var linkIds = links.ToDictionary(l => l.RepositoryId, l => l.WorkspaceRepositoryId);

        // Phase A: ask every one of them. Nothing on the remote changes.
        progress?.Report(new OperationProgress("Checking parent branches on the remote..."));
        var inspected = await ForEachParentAsync(
            candidates,
            async candidate => (Candidate: candidate, Answer: await SendPublishBranchNameAsync(workerArgs, candidate, publish: false, cancellationToken)),
            cancellationToken);

        // The branch is on the remote after all: only GrayMoon did not know, and it decides about pull requests from its own rows.
        await StoreRemoteBranchesAsync(
            inspected.Where(i => i.Answer.Verdict == PublishBranchNameVerdicts.AlreadyOnRemote).Select(i => i.Candidate), linkIds, cancellationToken);

        var needed = inspected.Where(i => i.Answer.Verdict == PublishBranchNameVerdicts.NeedsPublication).Select(i => i.Candidate).ToList();
        var unpushed = inspected.Where(i => i.Answer.Verdict == PublishBranchNameVerdicts.UnpushedCommits).ToList();
        var notChecked = inspected.Where(i => i.Answer.Verdict is not (PublishBranchNameVerdicts.AlreadyOnRemote or PublishBranchNameVerdicts.NoRemote
            or PublishBranchNameVerdicts.NeedsPublication or PublishBranchNameVerdicts.UnpushedCommits)).ToList();
        if (unpushed.Count > 0 || notChecked.Count > 0)
        {
            var problems = unpushed.Select(i => Problem(i.Candidate, UnpushedText(i.Answer.UnpushedCommits)))
                .Concat(notChecked.Select(i => Problem(i.Candidate, i.Answer.Reason)))
                .ToList();
            return new CreateFeatureResult
            {
                Success = false,
                Condition = unpushed.Count > 0
                    ? CreateFeatureResult.ParentHasUnpushedCommitsCondition
                    : CreateFeatureResult.ParentPublicationFailedCondition,
                Error = unpushed.Count > 0
                    ? $"The Feature was not created and nothing was published. A parent branch is not on the remote and has commits that are not there either: {Describe(problems)}. Push it first, then create the Feature again."
                    : $"The Feature was not created and nothing was published. A parent branch could not be checked on the remote: {Describe(problems)}.",
                ParentProblems = problems
            };
        }

        if (needed.Count == 0)
            return null;

        if (consent is null || !needed.All(consent.Covers))
        {
            return new CreateFeatureResult
            {
                Success = false,
                Condition = CreateFeatureResult.ParentPublicationRequiredCondition,
                Error = $"The parent branch is not on the remote yet and has to be published first: {ParentBranchPublication.Describe(needed)}. Nothing was published or created.",
                ParentPublications = needed
            };
        }

        // Phase B: publish them all. After the first failure no further push is started; the ones under way end.
        progress?.Report(new OperationProgress("Publishing parent branches..."));
        var failed = new ConcurrentQueue<ParentBranchProblem>();
        var unanswered = new ConcurrentQueue<ParentBranchProblem>();
        var onRemote = new ConcurrentQueue<ParentBranchPublication>();
        string? storeError;
        log.PushesStarted = true;
        try
        {
            await ForEachParentAsync(needed, async candidate =>
            {
                if (!failed.IsEmpty || !unanswered.IsEmpty)
                {
                    failed.Enqueue(Problem(candidate, "not started after the failure of another repository"));
                    return false;
                }

                PublishAnswer answer;
                try
                {
                    answer = await SendPublishBranchNameAsync(workerArgs, candidate, publish: true, cancellationToken);
                }
                catch
                {
                    log.AddUnconfirmed(candidate);
                    throw;
                }

                switch (answer.Verdict)
                {
                    case PublishBranchNameVerdicts.Published:
                        log.AddPublished(candidate);
                        break;
                    case PublishBranchNameVerdicts.AlreadyOnRemote:
                        log.AddFoundThere(candidate);
                        break;
                    case PublishBranchNameVerdicts.NoRemote:
                        failed.Enqueue(Problem(candidate, "the repository has no origin any more"));
                        return false;
                    case null:
                        log.AddUnconfirmed(candidate);
                        unanswered.Enqueue(Problem(candidate, answer.Reason));
                        return false;
                    default:
                        failed.Enqueue(Problem(candidate, answer.Reason));
                        return false;
                }

                onRemote.Enqueue(candidate);
                var done = onRemote.Count;
                progress?.Report(new OperationProgress($"Published parent branch in {done} of {needed.Count} repositories", done, needed.Count));
                return true;
            }, cancellationToken);
        }
        finally
        {
            // Also after an Abort: what is on the remote is recorded, whatever becomes of this Create.
            storeError = await TryStoreRemoteBranchesAsync([.. onRemote], linkIds);
        }

        logger.LogInformation(
            "Feature Create: published parent branches by name. WorkspaceId={WorkspaceId} Published={Published} FoundThere={FoundThere} Failed={Failed}",
            workspaceId, ParentBranchPublication.Describe(log.Published), ParentBranchPublication.Describe(log.FoundThere), failed.Count + unanswered.Count);
        if (failed.IsEmpty && unanswered.IsEmpty && storeError is null)
            return null;

        var message = "The Feature was not created.";
        if (!failed.IsEmpty)
            message += $" Not published: {Describe(failed)}.";
        if (!unanswered.IsEmpty)
            message += $" No answer: {Describe(unanswered)}.";
        if (storeError is not null)
            message += $" GrayMoon could not store the published branches ({storeError.TrimEnd('.')}); synchronize the Workspace.";
        return new CreateFeatureResult
        {
            Success = false,
            Condition = CreateFeatureResult.ParentPublicationFailedCondition,
            Error = message,
            ParentProblems = [.. failed, .. unanswered]
        };
    }

    /// <summary>Only a repository that gets a Feature branch has a parent branch; the local refs say which are on the remote.</summary>
    private static bool MayNeedPublication(WorkspaceRepositoryLink link, HeadSnapshot snapshot)
    {
        var name = link.Repository!.RepositoryName;
        if (!snapshot.Branches.TryGetValue(name, out var branch) || string.IsNullOrWhiteSpace(branch)
            || !snapshot.HasOrigin.GetValueOrDefault(name)
            || snapshot.BranchTrackedOnOrigin.GetValueOrDefault(name))
            return false;

        // The live branch and tag: the link was loaded before the stored state was brought up to date.
        var subject = RepositoryPolicySubject.ForCheckout(
            branch,
            snapshot.Tags.GetValueOrDefault(name),
            isWorkspaceRepository: link.Role == WorkspaceRepositoryRole.Workspace,
            isReference: link.IsReference,
            isArchived: link.Repository.Archived);
        return RepositoryOperationPolicy.IsAllowed(RepositoryOperation.Push, subject);
    }

    private async Task<IReadOnlyList<T>> ForEachParentAsync<T>(
        IReadOnlyList<ParentBranchPublication> parents,
        Func<ParentBranchPublication, Task<T>> action,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(MaxParallel);
        return await Task.WhenAll(parents.Select(async parent =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await action(parent);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    /// <summary>A null verdict means that the Worker gave no answer, so what it did is not known.</summary>
    private sealed record PublishAnswer(string? Verdict, int? UnpushedCommits, string Reason);

    private async Task<PublishAnswer> SendPublishBranchNameAsync(
        WorkerWorkspaceArgs workerArgs, ParentBranchPublication parent, bool publish, CancellationToken cancellationToken)
    {
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.PublishBranchName,
            new
            {
                workspaceName = workerArgs.WorkspaceFolderName,
                workspaceRoot = workerArgs.WorkspaceRoot,
                workspaceRepositoryName = workerArgs.WorkspaceRepositoryName,
                repositoryName = parent.RepositoryName,
                repositoryId = parent.RepositoryId,
                branchName = parent.BranchName,
                expectedSha = parent.CommitSha,
                publish
            },
            cancellationToken);

        var payload = WorkerResponseJson.DeserializeWorkerResponse<PublishBranchNameWorkerResponse>(response.Data);
        return new PublishAnswer(
            string.IsNullOrWhiteSpace(payload?.Verdict) ? null : payload.Verdict,
            payload?.UnpushedCommits,
            payload?.ErrorMessage ?? response.Error ?? "the Worker gave no answer");
    }

    /// <summary>Remote branch rows are what <c>gm_pull_request_create</c> and New Pull Request look for the base in.</summary>
    private async Task StoreRemoteBranchesAsync(
        IEnumerable<ParentBranchPublication> parents, IReadOnlyDictionary<int, int> linkIdByRepositoryId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
        foreach (var parent in parents)
            await git.EnsureRemoteBranchRowPersistedAsync(linkIdByRepositoryId[parent.RepositoryId], parent.BranchName, cancellationToken);
    }

    /// <summary>After a push the row write must not hide what is on the remote: its failure is returned, not thrown.</summary>
    private async Task<string?> TryStoreRemoteBranchesAsync(
        IReadOnlyList<ParentBranchPublication> parents, IReadOnlyDictionary<int, int> linkIdByRepositoryId)
    {
        try
        {
            await StoreRemoteBranchesAsync(parents, linkIdByRepositoryId, CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Feature Create: could not store the remote rows of parent branches: {Branches}", ParentBranchPublication.Describe(parents));
            return ex.Message;
        }
    }

    private static ParentBranchProblem Problem(ParentBranchPublication parent, string reason) =>
        new(parent.RepositoryId, parent.RepositoryName, parent.BranchName, reason);

    private static string UnpushedText(int? count) => $"{count} unpushed {(count == 1 ? "commit" : "commits")}";

    private static string Describe(IEnumerable<ParentBranchProblem> problems) =>
        string.Join("; ", problems
            .OrderBy(p => p.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"{p.BranchName} in {p.RepositoryName} ({p.Reason.Trim().TrimEnd('.')})"));

    private sealed class PublishBranchNameWorkerResponse
    {
        [JsonPropertyName("verdict")]
        public string? Verdict { get; set; }

        [JsonPropertyName("unpushedCommits")]
        public int? UnpushedCommits { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }

    /// <summary>HEAD and the refs of every repository, as the Worker read them at the start of Create.</summary>
    private sealed record HeadSnapshot(
        IReadOnlyDictionary<string, string> Commits,
        IReadOnlyDictionary<string, string> Branches,
        IReadOnlyDictionary<string, string> Tags,
        IReadOnlyDictionary<string, List<string>> BranchCollisions,
        IReadOnlyDictionary<string, bool> HasOrigin,
        IReadOnlyDictionary<string, bool> BranchTrackedOnOrigin);
}
