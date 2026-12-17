using GrayMoon.App.Repositories;
using GrayMoon.Application.Workspaces;

namespace GrayMoon.App.Services.Application;

public sealed partial class WorkspaceRepositoryOperations
{

    public async Task<AddRepositoriesResult> AddRepositoriesAsync(
        int workspaceId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken = default)
    {
        AddRepositoriesResult? added = null;
        var outcome = await RunStructuralAsync(
            workspaceId,
            "add-workspace-repositories",
            "Adding repositories...",
            progress: null,
            "No repository was added.",
            async (_, token) =>
            {
                // Planned under the lock, so the membership read is the one the write sees.
                added = await workspaceRepository.AddSourceLinksAsync(workspaceId, repositoryIds, token);
                if (!added.Success)
                    return OperationResult.Fail(added.Refusal!);

                // A new Source starts with the shared default; this computer's default (graymoon.local.json) then
                // applies, still under the lock, so no operation sees the new link in between.
                if (localSettings is not null && added.Added.Count > 0)
                {
                    var problem = await localSettings.AdoptNewSourcesAsync(workspaceId, added.Added, token);
                    if (problem is not null)
                        added = added with { Warning = problem };
                }

                return OperationResult.Ok();
            },
            cancellationToken);
        return added ?? AddRepositoriesResult.Refused(outcome.Error ?? "No repository was added.");
    }
}
