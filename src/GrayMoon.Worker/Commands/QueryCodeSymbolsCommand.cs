using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Finds symbols by name in an existing CodeGraph index of the context, in all its repositories. CodeGraph is optional: when it is missing, still
/// indexing or of an unknown version, the command succeeds with that outcome and the page stays at file level.
/// </summary>
public sealed class QueryCodeSymbolsCommand(CodeGraphSymbolReader reader)
    : ICommandHandler<QueryCodeSymbolsRequest, QueryCodeSymbolsResponse>
{
    public async Task<QueryCodeSymbolsResponse> ExecuteAsync(QueryCodeSymbolsRequest request, CancellationToken cancellationToken = default)
    {
        var root = WorkerRepositoryPaths.GetWorkspacePath(
            request.WorkspaceRoot ?? throw new ArgumentException("workspaceRoot required"),
            request.WorkspaceName ?? throw new ArgumentException("workspaceName required"));
        if (!Directory.Exists(root))
            return new QueryCodeSymbolsResponse { ErrorMessage = "Workspace folder not found.", Outcome = CodeSymbolOutcome.Failed };

        var answer = await reader.SearchAsync(root, request.Text?.Trim(), cancellationToken);
        return new QueryCodeSymbolsResponse
        {
            Success = answer.Outcome != CodeSymbolOutcome.Failed,
            ErrorMessage = answer.Error,
            Outcome = answer.Outcome,
            Symbols = answer.Symbols?.ToList() ?? [],
            IsTruncated = answer.IsTruncated,
        };
    }
}
