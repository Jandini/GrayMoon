using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The next read of the stored histories waits until the test lets it go.</summary>
internal sealed class HeldHistories : DbCommandInterceptor
{
    private int _asked;
    public int Asked => Volatile.Read(ref _asked);
    public TaskCompletionSource? Next { get; set; }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (Next is { } next && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && command.CommandText.Contains("\"WorkspaceGitContextBranchHistories\""))
        {
            Interlocked.Increment(ref _asked);
            await next.Task.WaitAsync(cancellationToken);
        }

        return result;
    }
}
