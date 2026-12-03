using GrayMoon.App.Models;

namespace GrayMoon.App.Services.GitHub;

/// <summary>
/// The repository fetch of the Repositories page: asks every active connector for its repositories and merges the
/// answers into the stored list. <see cref="GitHubRepositoryService"/> implements it; a caller that only needs the
/// fetch depends on this.
/// </summary>
public interface IRepositoryCatalogRefresher
{
    Task<RefreshRepositoriesResult> RefreshRepositoriesAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default);
}
