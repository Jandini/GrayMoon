using System.Linq.Expressions;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.BranchHistory;

internal static class BranchHistoryRows
{
    /// <summary>
    /// Deletes histories with their commits and files, children first, so the result does not depend on SQLite foreign key
    /// enforcement. Returns the number of histories. Three statements: the caller owns the transaction.
    /// </summary>
    public static async Task<int> DeleteAsync(
        AppDbContext db, Expression<Func<WorkspaceGitContextBranchHistory, bool>> which, CancellationToken cancellationToken)
    {
        var histories = db.WorkspaceGitContextBranchHistories.Where(which).Select(h => h.Id);
        var commits = db.WorkspaceGitContextCommits.Where(c => histories.Contains(c.HistoryId));
        await db.WorkspaceGitContextCommitFiles
            .Where(f => commits.Select(c => c.Id).Contains(f.CommitId))
            .ExecuteDeleteAsync(cancellationToken);
        await commits.ExecuteDeleteAsync(cancellationToken);
        return await db.WorkspaceGitContextBranchHistories.Where(which).ExecuteDeleteAsync(cancellationToken);
    }
}
