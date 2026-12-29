using GrayMoon.App.Services.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceFileOperations(
    WorkspaceRepository workspaceRepository,
    WorkspaceFileRepository fileRepository,
    IWorkerBridge workerBridge,
    WorkspaceFileVersionService fileVersionService,
    WorkspaceGitService workspaceGitService,
    IWorkspaceContextPathResolver pathResolver,
    IDbContextFactory<AppDbContext> dbContextFactory) : IWorkspaceFileOperations
{
    public async Task<List<WorkspaceFileDto>?> ListAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return null;

        var files = await fileRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);
        var missingFlags = await fileVersionService.GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken);
        return files.Select(f => new WorkspaceFileDto
        {
            FileId = f.FileId,
            WorkspaceId = f.WorkspaceId,
            RepositoryId = f.RepositoryId,
            RepositoryName = f.Repository?.RepositoryName,
            FileName = f.FileName,
            FilePath = f.FilePath,
            IsMissingOnDisk = (missingFlags.TryGetValue(f.FileId, out var flag) ? flag : f.IsMissingOnDisk) == true
        }).ToList();
    }

    public async Task<(bool Found, int Added)> AddAsync(
        int workspaceId,
        IReadOnlyList<AddWorkspaceFileRequest> items,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return (false, 0);

        var repoIds = workspace.Repositories.Select(r => r.RepositoryId).ToHashSet();
        var accepted = new List<(int RepositoryId, string FileName, string FilePath)>();
        foreach (var item in items)
        {
            if (!repoIds.Contains(item.RepositoryId))
                continue;
            var fileName = (item.FileName ?? string.Empty).Trim();
            var filePath = (item.FilePath ?? string.Empty).Trim().Replace('\\', '/');
            if (fileName.Length == 0 || filePath.Length == 0)
                continue;
            accepted.Add((item.RepositoryId, fileName, filePath));
        }

        await fileRepository.AddRangeAsync(workspaceId, accepted, cancellationToken);
        return (true, accepted.Count);
    }

    public async Task<(bool Found, bool WorkerConnected, WorkerSearchFilesResponse? Data, string? Error)> SearchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string? pattern,
        string? repositoryName,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return (false, true, null, null);

        if (!workerBridge.IsWorkerConnected)
            return (true, false, null, "Worker not connected. Start the GrayMoon Worker to search files.");

        if (!string.IsNullOrWhiteSpace(repositoryName))
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            if (await FeatureMembership.RefusalByNameAsync(db, contextId, repositoryName, cancellationToken) is { } refusal)
                return (true, true, null, refusal.Message);
        }

        var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var searchPattern = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();
        var response = await workerBridge.SendCommandAsync("SearchFiles", new
        {
            workspaceName = workspaceFolderName,
            repositoryName = string.IsNullOrWhiteSpace(repositoryName) ? null : repositoryName.Trim(),
            searchPattern,
            workspaceRoot,
            workspaceRepositoryName
        }, cancellationToken);

        if (!response.Success || response.Data == null)
            return (true, true, null, response.Error ?? "Search failed.");

        var data = WorkerResponseJson.DeserializeWorkerResponse<WorkerSearchFilesResponse>(response.Data)
            ?? new WorkerSearchFilesResponse { Files = [] };
        return (true, true, data, null);
    }

    public async Task<WorkspaceFileVersionUpdateResult> UpdateVersionsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        IReadOnlySet<int>? selectedRepositoryIds = null,
        bool filterPatternTokensToSelectedRepositories = true,
        bool commitUpdatedFiles = false,
        bool checkAfter = false,
        IProgress<OperationProgress>? progress = null)
    {
        // The versions of a member that lost its worktree would be missing in the files of the others.
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            if (await FeatureMembership.PublishingRefusalAsync(db, contextId, cancellationToken) is { } refusal)
                return new WorkspaceFileVersionUpdateResult(0, 0, refusal, []);
        }

        progress.Report("Updating file versions...");
        var (updated, failed, error, updatedFiles) = await fileVersionService.UpdateAllVersionsAsync(
            workspaceId,
            contextId,
            selectedRepositoryIds: selectedRepositoryIds,
            filterPatternTokensToSelectedRepositories: filterPatternTokensToSelectedRepositories,
            cancellationToken: cancellationToken);

        var mappedFiles = updatedFiles
            .Select(f => new WorkspaceFileVersionUpdatedFile(f.RepositoryId, f.RepoName, f.FilePath))
            .ToList();

        if (error != null)
            return new WorkspaceFileVersionUpdateResult(updated, failed, error, mappedFiles);

        if (commitUpdatedFiles && updatedFiles.Count > 0)
        {
            progress.Report("Committing updated file versions...");
            var byRepo = updatedFiles
                .GroupBy(x => (x.RepositoryId, x.RepoName))
                .Select(g => (g.Key.RepositoryId, g.Key.RepoName, (IReadOnlyList<string>)g.Select(x => x.FilePath).Distinct().ToList()))
                .ToList();
            var commitResults = await workspaceGitService.CommitFilePathsAsync(
                workspaceId,
                contextId,
                byRepo,
                onProgress: (c, t, _) => progress.Report($"Committed version files {c} of {t}", c, t),
                cancellationToken: cancellationToken);
            foreach (var (_, _, errMsg) in commitResults)
            {
                if (!string.IsNullOrEmpty(errMsg))
                    return new WorkspaceFileVersionUpdateResult(updated, failed, errMsg, mappedFiles);
            }
        }

        if (checkAfter)
        {
            progress.Report("Checking file versions...");
            await fileVersionService.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);
        }

        return new WorkspaceFileVersionUpdateResult(updated, failed, null, mappedFiles);
    }
}
