using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace GrayMoon.App.Data;

/// <summary>
/// Takes the write lease of <see cref="DatabaseWriteGate"/> for every write of a context, so callers do not have to:
/// a transaction (every <c>SaveChanges</c> has one, see <see cref="AppDbContext"/>) holds it from before its
/// <c>BEGIN IMMEDIATE</c> until it is cleared by <see cref="LeasedTransaction"/>; <c>ExecuteUpdate</c>,
/// <c>ExecuteDelete</c> and raw SQL outside a transaction hold it for that one command. Reading takes no lease.
/// </summary>
internal sealed class DatabaseWriteInterceptor(DatabaseWriteGate gate) : IDbConnectionInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
{
    // ---- Connection: the guard, and the last way a lease ends ----

    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Guard(connection);

    public Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Guard(connection);
        return Task.CompletedTask;
    }

    // Whatever happened to the transaction, a closed connection writes nothing. Without this, another interceptor
    // that throws right after the begin would keep the lease, because EF Core never gets a transaction to dispose.
    public void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData) => gate.LeaseOf(connection)?.Release();

    public Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
    {
        gate.LeaseOf(connection)?.Release();
        return Task.CompletedTask;
    }

    public void ConnectionDisposed(DbConnection connection, ConnectionEndEventData eventData) => gate.LeaseOf(connection)?.Release();

    public Task ConnectionDisposedAsync(DbConnection connection, ConnectionEndEventData eventData)
    {
        gate.LeaseOf(connection)?.Release();
        return Task.CompletedTask;
    }

    private void Guard(DbConnection connection)
    {
        if (gate.RefusesWritesOutsideLease)
            DatabaseWriteLease.SetQueryOnly(connection, on: true);
    }

    // ---- Transaction: lease, then BEGIN, then EF Core gets the begun transaction ----

    public InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        if (result.HasResult || gate.LeaseOf(connection) is not null)
            return result;

        var lease = gate.Enter(connection, command: null);
        try
        {
            return Begun(connection.BeginTransaction(eventData.IsolationLevel), lease);
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    public async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        if (result.HasResult || gate.LeaseOf(connection) is not null)
            return result;

        var lease = await gate.EnterAsync(connection, command: null, cancellationToken).ConfigureAwait(false);
        try
        {
            return Begun(await connection.BeginTransactionAsync(eventData.IsolationLevel, cancellationToken).ConfigureAwait(false), lease);
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    private static InterceptionResult<DbTransaction> Begun(DbTransaction transaction, DatabaseWriteLease lease)
    {
        LeasedTransactionFactory.Leases.Add(transaction, lease);
        return InterceptionResult<DbTransaction>.SuppressWithResult(transaction);
    }

    // ---- Commands ----

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        if (NeedsLease(command))
            gate.Enter(command.Connection!, command);
        return result;
    }

    public async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (NeedsLease(command))
            await gate.EnterAsync(command.Connection!, command, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Remember(command);
        return result;
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Remember(command);
        return ValueTask.FromResult(result);
    }

    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        End(command);
        return result;
    }

    public ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        End(command);
        return ValueTask.FromResult(result);
    }

    public void CommandFailed(DbCommand command, CommandErrorEventData eventData) => End(command);

    public Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        End(command);
        return Task.CompletedTask;
    }

    public void CommandCanceled(DbCommand command, CommandEndEventData eventData) => End(command);

    public Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        End(command);
        return Task.CompletedTask;
    }

    /// <summary>False inside a transaction: its connection holds the lease already.</summary>
    private bool NeedsLease(DbCommand command)
    {
        Remember(command);
        return command.Transaction is null && gate.LeaseOf(command.Connection) is null;
    }

    private void Remember(DbCommand command)
    {
        if (gate.LeaseOf(command.Connection) is { } lease)
            lease.LastStatement = command.CommandText;
    }

    private void End(DbCommand command)
    {
        if (gate.LeaseOf(command.Connection) is { } lease && ReferenceEquals(lease.Command, command))
            lease.Release();
    }
}

/// <summary>Wraps the transactions <see cref="DatabaseWriteInterceptor"/> began, so their end releases the lease.</summary>
internal sealed class LeasedTransactionFactory(RelationalTransactionFactoryDependencies dependencies) : IRelationalTransactionFactory
{
    internal static readonly ConditionalWeakTable<DbTransaction, DatabaseWriteLease> Leases = [];

    public RelationalTransaction Create(
        IRelationalConnection connection,
        DbTransaction transaction,
        Guid transactionId,
        IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger,
        bool transactionOwned) =>
        Leases.TryGetValue(transaction, out var lease)
            ? new LeasedTransaction(connection, transaction, transactionId, logger, transactionOwned, dependencies.SqlGenerationHelper, lease)
            : new RelationalTransaction(connection, transaction, transactionId, logger, transactionOwned, dependencies.SqlGenerationHelper);
}

/// <summary>
/// A transaction that ends its write lease when EF Core is done with it. EF Core calls <c>ClearTransaction</c> after a
/// commit, a rollback and a dispose, but an update of EF Core can change that: the release tests in
/// <c>DatabaseWriteLeaseTests</c> guard it. A commit that fails keeps the lease until the transaction is disposed,
/// because SQLite keeps the transaction open until then.
/// </summary>
internal sealed class LeasedTransaction(
    IRelationalConnection connection,
    DbTransaction transaction,
    Guid transactionId,
    IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger,
    bool transactionOwned,
    ISqlGenerationHelper sqlGenerationHelper,
    DatabaseWriteLease lease)
    : RelationalTransaction(connection, transaction, transactionId, logger, transactionOwned, sqlGenerationHelper)
{
    protected override void ClearTransaction()
    {
        try
        {
            // Before the base closes the connection, which may return it to the pool.
            lease.ForbidWrites();
            base.ClearTransaction();
        }
        finally
        {
            lease.Release();
        }
    }

    protected override async Task ClearTransactionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            lease.ForbidWrites();
            await base.ClearTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lease.Release();
        }
    }

    public override void Dispose()
    {
        try
        {
            base.Dispose();
        }
        finally
        {
            lease.Release();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            lease.Release();
        }
    }
}
