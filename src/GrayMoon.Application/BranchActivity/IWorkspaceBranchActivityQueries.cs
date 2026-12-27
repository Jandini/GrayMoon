using GrayMoon.Application.Features;

namespace GrayMoon.Application.BranchActivity;

public enum ActivityOutcome
{
    Ok,

    /// <summary>The context, the repository, the commit or the page is not there.</summary>
    NotFound,

    /// <summary>
    /// The pieces of this generation can no longer be given, because the histories changed. Read the manifest again and
    /// drop every piece of the old generation.
    /// </summary>
    GenerationGone,

    /// <summary>The question itself cannot be right.</summary>
    Invalid,
}

/// <param name="Value">Set exactly when <paramref name="Outcome"/> is Ok.</param>
/// <param name="Error">For a person, when it is not.</param>
public sealed record ActivityAnswer<T>(ActivityOutcome Outcome, T? Value = null, string? Error = null) where T : class;

/// <summary>
/// Branch Activity of one context as the browser plays it: one ordered story of all repositories, built from the stored
/// histories. Reads the database only. A context that is not in the
/// Workspace is NotFound in every method.
/// </summary>
/// <remarks>
/// Take the manifest first and every other piece with its generation. Two pieces with the same generation always
/// belong together, whatever happened to the histories between the requests.
/// </remarks>
public interface IWorkspaceBranchActivityQueries
{
    Task<ActivityAnswer<ActivityManifest>> GetManifestAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default);

    /// <param name="page">From 0; the manifest has the number of pages.</param>
    Task<ActivityAnswer<ActivityPathPage>> GetPathTableAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int page, CancellationToken cancellationToken = default);

    /// <param name="chunk">From 0; the manifest has the number of chunks.</param>
    Task<ActivityAnswer<ActivityEventChunk>> GetEventChunkAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int chunk, CancellationToken cancellationToken = default);

    /// <param name="mergeSha">The commit of a step.</param>
    Task<ActivityAnswer<ActivitySideCommits>> GetSideCommitsAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int repositoryId, string mergeSha, int offset, CancellationToken cancellationToken = default);

    /// <summary>
    /// The uncommitted files of one repository, as the last status scan stored them. They belong to no generation. NotFound also
    /// for a repository without a checkout in the context.
    /// </summary>
    Task<ActivityAnswer<ActivityPendingFiles>> GetPendingFilesAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default);
}
