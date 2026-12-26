using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Asks an existing CodeGraph index of the context for symbols. CodeGraph is optional: when it is missing, still
/// indexing or of an unknown version, the command succeeds with that outcome and the page stays at file level.
/// A search covers the whole context and names no repository.
/// </summary>
public sealed class QueryCodeSymbolsCommand(CodeGraphSymbolReader reader)
    : ICommandHandler<QueryCodeSymbolsRequest, QueryCodeSymbolsResponse>
{
    public async Task<QueryCodeSymbolsResponse> ExecuteAsync(QueryCodeSymbolsRequest request, CancellationToken cancellationToken = default)
    {
        string root;
        string repoPath;
        if (request.Kind == CodeSymbolQueryKind.Search)
        {
            root = repoPath = WorkerRepositoryPaths.GetWorkspacePath(
                request.WorkspaceRoot ?? throw new ArgumentException("workspaceRoot required"),
                request.WorkspaceName ?? throw new ArgumentException("workspaceName required"));
            if (!Directory.Exists(root))
                return Failed("Workspace folder not found.");
        }
        else
        {
            (root, repoPath) = GitRevisionCommand.ResolvePaths(request);
            if (!Directory.Exists(repoPath))
                return Failed(GitRevisionCommand.RepositoryNotFound);

            var validation = GitRepositoryPathValidator.Validate(repoPath, request.FilePath ?? throw new ArgumentException("filePath required"));
            if (!validation.IsValid)
                return Failed(validation.ErrorMessage);
        }

        var answer = await reader.QueryAsync(root, repoPath, request.Kind, request.Text?.Trim(), request.FilePath, request.Sha, cancellationToken);
        return new QueryCodeSymbolsResponse
        {
            Success = answer.Outcome != CodeSymbolOutcome.Failed,
            ErrorMessage = answer.Error,
            Outcome = answer.Outcome,
            Freshness = answer.Freshness,
            Symbols = answer.Symbols?.ToList() ?? [],
            IsTruncated = answer.IsTruncated,
        };
    }

    private static QueryCodeSymbolsResponse Failed(string? message) => new() { ErrorMessage = message, Outcome = CodeSymbolOutcome.Failed };
}
