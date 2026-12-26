using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Worker;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Where the images of a rendered markdown file come from. Which implementation is given decides it, and nothing else:
/// there is no way from one to the other, so a historical preview cannot show a file of today.
/// </summary>
public interface IMarkdownAssetSource
{
    /// <param name="repositoryPath">Relative to the repository, with forward slashes.</param>
    Task<MarkdownAsset> LoadAsync(string repositoryPath, CancellationToken cancellationToken);
}

/// <param name="Image">Null when it cannot be read.</param>
/// <param name="Reason">For a person, when it cannot and the source knows why.</param>
public sealed record MarkdownAsset(MarkdownLocalImage? Image, string? Reason = null);

/// <summary>The files as they are on disk now: the preview of working changes.</summary>
public sealed class WorkingTreeAssetSource(
    IWorkerBridge workerBridge, string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName, ILogger logger)
    : IMarkdownAssetSource
{
    public async Task<MarkdownAsset> LoadAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        try
        {
            var response = await workerBridge.SendCommandAsync(
                "GetFileContents",
                new { workspaceName, workspaceRoot, workspaceRepositoryName, repositoryName, filePath = repositoryPath, asBase64 = true },
                cancellationToken);
            if (!response.Success || response.Data is null)
                return new MarkdownAsset(null);

            var result = WorkerResponseJson.DeserializeWorkerResponse<WorkerGetFileContentsResponse>(response.Data);
            return result?.ErrorMessage != null || string.IsNullOrEmpty(result?.ContentBase64)
                ? new MarkdownAsset(null)
                : new MarkdownAsset(new MarkdownLocalImage(Convert.FromBase64String(result.ContentBase64), result.ContentType));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to embed markdown image {Path}", repositoryPath);
            return new MarkdownAsset(null);
        }
    }
}
