using System.Security.Cryptography;
using System.Text.Json;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using Microsoft.Net.Http.Headers;

namespace GrayMoon.App.Api.Endpoints;

/// <summary>
/// Branch Activity as the browser reads it: the manifest first, then the pages of paths and the chunks of the generation the
/// manifest names. A generation that cannot be given any more answers 409, and the browser starts again with
/// the manifest.
/// </summary>
public static class BranchActivityEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBranchActivityEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/workspaces/{workspaceId:int}/contexts/{contextId:int}/activity").WithTags("BranchActivity");
        group.MapGet("/manifest", GetManifest);
        group.MapGet("/paths/{generation}/{page:int}", GetPaths);
        group.MapGet("/chunks/{generation}/{chunk:int}", GetChunk);
        group.MapGet("/side/{generation}/{repositoryId:int}/{mergeSha}", GetSideCommits);
        group.MapGet("/tree/{repositoryId:int}/{sha}", GetTree);
        group.MapGet("/pending/{repositoryId:int}", GetPending);
        return routes;
    }

    private static async Task<IResult> GetManifest(
        int workspaceId, int contextId, HttpResponse response, IWorkspaceBranchActivityQueries activity, CancellationToken cancellationToken) =>
        Respond(response, await activity.GetManifestAsync(workspaceId, new WorkspaceFeatureContextId(contextId), cancellationToken));

    private static async Task<IResult> GetPaths(
        int workspaceId, int contextId, string generation, int page, HttpResponse response, IWorkspaceBranchActivityQueries activity, CancellationToken cancellationToken) =>
        Respond(response, await activity.GetPathTableAsync(workspaceId, new WorkspaceFeatureContextId(contextId), generation, page, cancellationToken));

    private static async Task<IResult> GetChunk(
        int workspaceId, int contextId, string generation, int chunk, HttpResponse response, IWorkspaceBranchActivityQueries activity, CancellationToken cancellationToken) =>
        Respond(response, await activity.GetEventChunkAsync(workspaceId, new WorkspaceFeatureContextId(contextId), generation, chunk, cancellationToken));

    private static async Task<IResult> GetSideCommits(
        int workspaceId, int contextId, string generation, int repositoryId, string mergeSha, int? offset,
        HttpResponse response, IWorkspaceBranchActivityQueries activity, CancellationToken cancellationToken) =>
        Respond(response, await activity.GetSideCommitsAsync(
            workspaceId, new WorkspaceFeatureContextId(contextId), generation, repositoryId, mergeSha, offset ?? 0, cancellationToken));

    private static async Task<IResult> GetTree(
        int workspaceId, int contextId, int repositoryId, string sha, string? folder, int? offset,
        HttpResponse response, IWorkspaceBranchActivityQueries activity, CancellationToken cancellationToken) =>
        Respond(response, await activity.GetTreePageAsync(
            workspaceId, new WorkspaceFeatureContextId(contextId), repositoryId, sha, folder, offset ?? 0, cancellationToken));

    private static async Task<IResult> GetPending(
        int workspaceId, int contextId, int repositoryId, HttpResponse response, IWorkspaceBranchActivityQueries activity, CancellationToken cancellationToken) =>
        Respond(response, await activity.GetPendingFilesAsync(workspaceId, new WorkspaceFeatureContextId(contextId), repositoryId, cancellationToken));

    private static IResult Respond<T>(HttpResponse response, ActivityAnswer<T> answer) where T : class
    {
        if (answer.Outcome != ActivityOutcome.Ok)
        {
            return Results.Problem(answer.Error, statusCode: answer.Outcome switch
            {
                ActivityOutcome.NotFound => StatusCodes.Status404NotFound,
                ActivityOutcome.GenerationGone => StatusCodes.Status409Conflict,
                ActivityOutcome.Invalid => StatusCodes.Status400BadRequest,
                ActivityOutcome.WorkerUnavailable => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status422UnprocessableEntity,
            });
        }

        // The tag is taken from what is sent, so nothing that can be seen can change without it: the state, the coverage
        // and the last error of a repository change without a new generation.
        var body = JsonSerializer.SerializeToUtf8Bytes(answer.Value, Json);
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(SHA256.HashData(body).AsSpan(0, 16))}\"");
        response.Headers.CacheControl = "private, no-cache";
        return Results.Bytes(body, "application/json; charset=utf-8", entityTag: tag);
    }
}
