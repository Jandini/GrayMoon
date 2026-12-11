using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>A documents door for the MCP tests: a canned catalog and files, and a record of every file read.</summary>
internal sealed class FakeDocumentsOperations : IWorkspaceDocumentsOperations
{
    public DocumentCatalogSnapshot Catalog { get; set; } = new(DocumentStates.Missing, "No catalog yet.", [], null, false);

    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public List<string> FileReads { get; } = [];

    public Task<DocumentCatalogSnapshot> ReadCatalogAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        Task.FromResult(Catalog);

    public Task<DocumentFileResult> ReadFileAsync(WorkspaceFeatureContextId contextId, string relativePath, bool asImage, CancellationToken cancellationToken)
    {
        lock (FileReads)
            FileReads.Add(relativePath);
        return Task.FromResult(Files.TryGetValue(relativePath, out var content)
            ? new DocumentFileResult(DocumentStates.Ok, null, content, null, "text/markdown", 0)
            : new DocumentFileResult(DocumentStates.FileMissing, null, null, null, null, null));
    }

    public Task<DocumentScanResult> ScanAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("MCP reads never scan.");

    public Task<DocumentGitOverlay> GetGitOverlayAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Not used by MCP.");

    public Task<DocumentDiffResult> GetDiffAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, string repositoryPath, bool staged, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Not used by MCP.");

    public Task<string?> RefreshGitStatusAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Not used by MCP.");

    public Task<string?> GetImageTokenAsync(int workspaceRepositoryId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("MCP never reads connector tokens.");
}
