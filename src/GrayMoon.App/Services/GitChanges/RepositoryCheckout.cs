using GrayMoon.App.Models;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>The one rule for whether a repository has a working tree in a context. Branch Activity and the answers of the <c>gm_</c> tools use it.</summary>
public static class RepositoryCheckout
{
    /// <summary>
    /// The last sync found no checkout, and no read says otherwise: there was none, or the last one did not find the folder. Both facts are
    /// needed. A person can have cloned the repository since the sync, and a cloned repository whose folder is gone is not known instead.
    /// </summary>
    /// <param name="isNotCloned">What the last sync of this context stored; false when there was none.</param>
    /// <param name="hasStatusRow">Whether a read of this context was stored, good or failed.</param>
    public static bool IsMissing(bool isNotCloned, bool hasStatusRow, string? lastErrorCode) =>
        isNotCloned && (!hasStatusRow || lastErrorCode == GitChangesScanErrorCodes.RepositoryNotFound);
}
