using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>
/// Why there are symbols or not. Everything except <see cref="Ok"/> means that the page stays at file level: it is
/// never shown as an error, and the log already has the reason of a failure.
/// </summary>
public enum CodeSymbolAvailability
{
    Ok,

    /// <summary>CodeGraph is turned off for this Workspace or on this computer. An index that is still there is not read.</summary>
    Disabled,

    /// <summary>The Worker is away, has another version or a damaged install.</summary>
    WorkerUnavailable,
    NotInstalled,
    NotIndexed,
    Indexing,
    UnsupportedVersion,

    /// <summary>The text has characters or filters that are not passed on to CodeGraph.</summary>
    InvalidQuery,

    /// <summary>The index does not hold this file or symbol. That is not the same as a file without symbols.</summary>
    NotInIndex,
    Failed,

    /// <summary>The Worker answers one question at a time, and this one waited too long for the ones before it.</summary>
    Busy,
}

/// <param name="Freshness">
/// What the answer proves; null unless <paramref name="Availability"/> is Ok. Only
/// <see cref="CodeSymbolFreshness.VerifiedForCommit"/> may be shown as a fact about the commit that was asked for.
/// Everything else is current code and needs that label.
/// </param>
/// <param name="IsTruncated">CodeGraph has more than the symbols returned here.</param>
public sealed record CodeSymbolResult(
    CodeSymbolAvailability Availability,
    CodeSymbolFreshness? Freshness = null,
    IReadOnlyList<CodeSymbol>? Found = null,
    bool IsTruncated = false)
{
    /// <summary>Paths are relative to the context root, so they start with the folder of the repository.</summary>
    public IReadOnlyList<CodeSymbol> Symbols { get; } = Found ?? [];
}

/// <summary>Reads code symbols of one context from its own CodeGraph index, through the Worker. Never builds or updates an index.</summary>
public interface ICodeSymbolWorkerClient
{
    /// <summary>Symbols of the current code whose name matches, in every repository of the context.</summary>
    Task<CodeSymbolResult> SearchAsync(WorkspaceFeatureContextId contextId, string text, CancellationToken cancellationToken);

    /// <summary>The symbols one file declares. With <paramref name="sha"/> they can be verified for that commit.</summary>
    Task<CodeSymbolResult> GetFileSymbolsAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string? sha, CancellationToken cancellationToken);

    /// <summary>Who uses the symbol that <paramref name="filePath"/> defines, in the current code.</summary>
    Task<CodeSymbolResult> GetCallersAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string symbol, CancellationToken cancellationToken);

    /// <summary>What the symbol that <paramref name="filePath"/> defines uses, in the current code.</summary>
    Task<CodeSymbolResult> GetCalleesAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string symbol, CancellationToken cancellationToken);
}

/// <summary>
/// Scoped, one per page: it asks one question at a time, because the Worker answers one at a time for all pages. A page
/// that asks something new cancels the question before it.
/// </summary>
public sealed class CodeSymbolWorkerClient(
    IWorkerBridge workerBridge,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceManifestService manifestService) : ICodeSymbolWorkerClient
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>
    /// How long the Worker may take for the questions before this one and for this one, which has 60 seconds itself
    /// (<c>CodeGraphSymbolReader.TimeBudget</c>). Shorter than the command timeout of the App, which would read as a failure.
    /// </summary>
    internal TimeSpan WaitLimit { get; init; } = TimeSpan.FromSeconds(120);

    public Task<CodeSymbolResult> SearchAsync(WorkspaceFeatureContextId contextId, string text, CancellationToken cancellationToken) =>
        QueryAsync(contextId, CodeSymbolQueryKind.Search, null, null, text, null, cancellationToken);

    public Task<CodeSymbolResult> GetFileSymbolsAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string? sha, CancellationToken cancellationToken) =>
        QueryAsync(contextId, CodeSymbolQueryKind.File, repositoryName, filePath, null, sha, cancellationToken);

    public Task<CodeSymbolResult> GetCallersAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string symbol, CancellationToken cancellationToken) =>
        QueryAsync(contextId, CodeSymbolQueryKind.Callers, repositoryName, filePath, symbol, null, cancellationToken);

    public Task<CodeSymbolResult> GetCalleesAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string symbol, CancellationToken cancellationToken) =>
        QueryAsync(contextId, CodeSymbolQueryKind.Callees, repositoryName, filePath, symbol, null, cancellationToken);

    private async Task<CodeSymbolResult> QueryAsync(
        WorkspaceFeatureContextId contextId, CodeSymbolQueryKind kind, string? repositoryName, string? filePath, string? text, string? sha,
        CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (workerBridge.GetUnavailableReason() is not null)
                return new CodeSymbolResult(CodeSymbolAvailability.WorkerUnavailable);

            // Turning the switch off leaves the index in place, so the Worker alone cannot know. An absent switch is not "off".
            var context = await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken);
            if (await manifestService.GetCodeGraphSwitchAsync(context.WorkspaceId, cancellationToken) == false)
                return new CodeSymbolResult(CodeSymbolAvailability.Disabled);

            var paths = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(WaitLimit);
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.QueryCodeSymbols,
                new
                {
                    workspaceRoot = paths.WorkspaceRoot,
                    workspaceName = paths.WorkspaceFolderName,
                    workspaceRepositoryName = paths.WorkspaceRepositoryName,
                    repositoryName,
                    kind = (int)kind,
                    text,
                    filePath,
                    sha,
                },
                limit.Token);

            if (WorkerResponseJson.DeserializeWorkerResponse<Answer>(response.Data) is not { Outcome: { } outcome } answer)
                return new CodeSymbolResult(workerBridge.GetUnavailableReason() is null ? CodeSymbolAvailability.Failed : CodeSymbolAvailability.WorkerUnavailable);

            var availability = Availability(outcome);
            return availability == CodeSymbolAvailability.Ok
                ? new CodeSymbolResult(availability, answer.Freshness ?? CodeSymbolFreshness.NotVerified, answer.Symbols, answer.IsTruncated)
                : new CodeSymbolResult(availability);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The bridge has told the Worker to drop the question, so it does not run later for nobody.
            return new CodeSymbolResult(CodeSymbolAvailability.Busy);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private static CodeSymbolAvailability Availability(CodeSymbolOutcome outcome) => outcome switch
    {
        CodeSymbolOutcome.Ok => CodeSymbolAvailability.Ok,
        CodeSymbolOutcome.NotInstalled => CodeSymbolAvailability.NotInstalled,
        CodeSymbolOutcome.NotIndexed => CodeSymbolAvailability.NotIndexed,
        CodeSymbolOutcome.Indexing => CodeSymbolAvailability.Indexing,
        CodeSymbolOutcome.UnsupportedVersion => CodeSymbolAvailability.UnsupportedVersion,
        CodeSymbolOutcome.InvalidQuery => CodeSymbolAvailability.InvalidQuery,
        CodeSymbolOutcome.NotInIndex => CodeSymbolAvailability.NotInIndex,
        _ => CodeSymbolAvailability.Failed,
    };

    /// <summary>The Worker's answer. A value that is missing stays null, so it cannot read as "Ok" or "Current".</summary>
    private sealed class Answer
    {
        public CodeSymbolOutcome? Outcome { get; set; }
        public CodeSymbolFreshness? Freshness { get; set; }
        public List<CodeSymbol>? Symbols { get; set; }
        public bool IsTruncated { get; set; }
    }
}
