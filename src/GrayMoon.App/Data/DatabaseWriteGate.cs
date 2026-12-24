using System.Data.Common;
using System.Runtime.CompilerServices;

namespace GrayMoon.App.Data;

/// <summary>
/// The line of database writers. SQLite has one write transaction at a time, and a writer it blocks polls and gives
/// up after the command timeout, so a steady stream of writes can starve another one. Here a writer waits for its turn
/// before it asks SQLite: one <see cref="DatabaseWriteLease"/> at a time, in the order the writers asked for it.
/// <see cref="DatabaseWriteInterceptor"/> takes the lease for every write of an <see cref="AppDbContext"/>, so no
/// caller takes it.
/// </summary>
/// <remarks>
/// The lease belongs to a connection. Code that holds it (an open transaction) must not write through a second
/// context or wait for another lock: that write waits for itself and ends in <see cref="DatabaseWriteTimeoutException"/>.
/// </remarks>
/// <param name="currentOperation">Names the GrayMoon operation running on the calling flow, for the messages.</param>
public sealed class DatabaseWriteGate(
    TimeProvider timeProvider,
    ILogger<DatabaseWriteGate> logger,
    Func<string?>? currentOperation = null) : IDisposable
{
    /// <summary>A writer that waited this long gives up.</summary>
    public static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>A lease held longer than this is logged once.</summary>
    public static readonly TimeSpan LongHold = TimeSpan.FromSeconds(1);

    private const int StatementShown = 200;

    private readonly object _sync = new();
    private readonly LinkedList<Waiter> _waiters = [];
    private readonly ConditionalWeakTable<DbConnection, DatabaseWriteLease> _byConnection = [];
    private DatabaseWriteLease? _holder;
    private ITimer? _longHoldTimer;
    private volatile bool _refusesWritesOutsideLease;

    /// <summary>
    /// From now on every connection opens read-only for SQLite (<c>PRAGMA query_only</c>) and only the lease lifts
    /// that, so a write that bypasses the line fails at once. Called after startup: the migrations and their backup
    /// write on the plain connection.
    /// </summary>
    public void RefuseWritesOutsideLease() => _refusesWritesOutsideLease = true;

    internal bool RefusesWritesOutsideLease => _refusesWritesOutsideLease;

    internal bool IsHeld
    {
        get
        {
            lock (_sync)
                return _holder is not null;
        }
    }

    internal int WaitingCount
    {
        get
        {
            lock (_sync)
                return _waiters.Count;
        }
    }

    /// <summary>The lease this connection holds, or null.</summary>
    internal DatabaseWriteLease? LeaseOf(DbConnection? connection) =>
        connection is not null && _byConnection.TryGetValue(connection, out var lease) ? lease : null;

    internal async ValueTask<DatabaseWriteLease> EnterAsync(DbConnection connection, DbCommand? command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiter = EnterOrQueue(connection, command, out var lease);
        if (waiter is not null)
        {
            using var limit = StartLimit(waiter);
            using var registration = cancellationToken.UnsafeRegister(
                _ =>
                {
                    if (waiter.Granted.TrySetCanceled(cancellationToken))
                        Leave(waiter);
                },
                null);
            await waiter.Granted.Task.ConfigureAwait(false);
        }

        return Start(lease);
    }

    /// <summary>As <see cref="EnterAsync"/> for a synchronous write, in the same line. Blocks the calling thread.</summary>
    internal DatabaseWriteLease Enter(DbConnection connection, DbCommand? command)
    {
        var waiter = EnterOrQueue(connection, command, out var lease);
        if (waiter is not null)
        {
            using var limit = StartLimit(waiter);
            waiter.Granted.Task.GetAwaiter().GetResult();
        }

        return Start(lease);
    }

    private Waiter? EnterOrQueue(DbConnection connection, DbCommand? command, out DatabaseWriteLease lease)
    {
        lease = new DatabaseWriteLease(this, connection, command, currentOperation?.Invoke());
        lock (_sync)
        {
            if (_holder is null)
            {
                Grant(lease);
                return null;
            }

            var waiter = new Waiter(lease, timeProvider.GetTimestamp());
            waiter.Node = _waiters.AddLast(waiter);
            return waiter;
        }
    }

    private DatabaseWriteLease Start(DatabaseWriteLease lease)
    {
        try
        {
            _byConnection.AddOrUpdate(lease.Connection, lease);
            lease.AllowWrites();
            return lease;
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    private ITimer StartLimit(Waiter waiter) =>
        timeProvider.CreateTimer(_ => GiveUp(waiter), null, WaitLimit, Timeout.InfiniteTimeSpan);

    private void GiveUp(Waiter waiter)
    {
        string holder;
        lock (_sync)
            holder = _holder is null ? "nobody" : Describe(_holder);

        var waited = timeProvider.GetElapsedTime(waiter.Since);
        if (waiter.Granted.TrySetException(new DatabaseWriteTimeoutException(waited, holder)))
            Leave(waiter);
    }

    private void Leave(Waiter waiter)
    {
        lock (_sync)
        {
            if (waiter.Node?.List is not null)
                _waiters.Remove(waiter.Node);
        }
    }

    // Under _sync.
    private void Grant(DatabaseWriteLease lease)
    {
        _holder = lease;
        lease.HeldSince = timeProvider.GetTimestamp();
        if (_longHoldTimer is null)
            _longHoldTimer = timeProvider.CreateTimer(_ => WarnAboutLongHold(), null, LongHold, Timeout.InfiniteTimeSpan);
        else
            _longHoldTimer.Change(LongHold, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Called once per lease, by <see cref="DatabaseWriteLease.Release"/>.</summary>
    internal void Exit(DatabaseWriteLease lease)
    {
        if (_byConnection.TryGetValue(lease.Connection, out var current) && ReferenceEquals(current, lease))
            _byConnection.Remove(lease.Connection);

        lock (_sync)
        {
            _holder = null;
            while (_waiters.First is { } next)
            {
                _waiters.RemoveFirst();
                // A waiter that was cancelled or gave up at this moment has left; the next one is asked.
                Grant(next.Value.Lease);
                if (next.Value.Granted.TrySetResult())
                    return;
                _holder = null;
            }

            _longHoldTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void WarnAboutLongHold()
    {
        string description;
        lock (_sync)
        {
            if (_holder is null || _holder.LongHoldReported)
                return;

            // The timer can fire for a lease that has just ended, or a moment early: look at the current holder's own time.
            var left = LongHold - timeProvider.GetElapsedTime(_holder.HeldSince);
            if (left > TimeSpan.Zero)
            {
                _longHoldTimer?.Change(left + TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
                return;
            }

            _holder.LongHoldReported = true;
            description = Describe(_holder);
        }

        logger.LogWarning("A database write holds up all other writes: {Holder}", description);
    }

    /// <summary>Command text only: parameter values can hold user data.</summary>
    private string Describe(DatabaseWriteLease lease)
    {
        var statement = lease.LastStatement?.ReplaceLineEndings(" ") ?? "none yet";
        if (statement.Length > StatementShown)
            statement = statement[..StatementShown] + "...";
        return FormattableString.Invariant(
            $"held for {timeProvider.GetElapsedTime(lease.HeldSince).TotalSeconds:F1} s by {lease.Operation ?? "a write outside an operation"}, last statement: {statement}");
    }

    internal void ReportGuardNotRestored(Exception exception) =>
        logger.LogWarning(exception, "The write guard of a database connection could not be restored; it is set again when the connection is opened next");

    public void Dispose()
    {
        lock (_sync)
            _longHoldTimer?.Dispose();
    }

    private sealed class Waiter(DatabaseWriteLease lease, long since)
    {
        public DatabaseWriteLease Lease { get; } = lease;
        public long Since { get; } = since;
        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
    }
}

/// <summary>The right to write to the database, held by one connection from the start of its write to the end.</summary>
internal sealed class DatabaseWriteLease(DatabaseWriteGate gate, DbConnection connection, DbCommand? command, string? operation)
{
    private int _released;
    private bool _writesAllowed;
    private volatile string? _lastStatement = command?.CommandText;

    public DbConnection Connection { get; } = connection;

    /// <summary>The single command this lease was taken for; null when it was taken for a transaction.</summary>
    public DbCommand? Command { get; } = command;

    public string? Operation { get; } = operation;

    public string? LastStatement
    {
        get => _lastStatement;
        set => _lastStatement = value;
    }

    public long HeldSince { get; set; }
    public bool LongHoldReported { get; set; }

    public void AllowWrites()
    {
        if (!gate.RefusesWritesOutsideLease)
            return;
        _writesAllowed = true;
        SetQueryOnly(Connection, on: false);
    }

    /// <summary>Puts the guard back while the connection is still open; it may return to the pool right after.</summary>
    public void ForbidWrites()
    {
        if (!_writesAllowed || Connection.State != System.Data.ConnectionState.Open)
            return;
        _writesAllowed = false;
        try
        {
            SetQueryOnly(Connection, on: true);
        }
        catch (DbException ex)
        {
            // The write itself is done and must not be reported as failed.
            gate.ReportGuardNotRestored(ex);
        }
    }

    /// <summary>Lets the next writer in. Safe to call more than once: a transaction ends in several ways.</summary>
    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;
        try
        {
            ForbidWrites();
        }
        finally
        {
            gate.Exit(this);
        }
    }

    internal static void SetQueryOnly(DbConnection connection, bool on)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = on ? "PRAGMA query_only=ON;" : "PRAGMA query_only=OFF;";
        pragma.ExecuteNonQuery();
    }
}

/// <summary>
/// A write waited <see cref="DatabaseWriteGate.WaitLimit"/> for its turn and gave up. Deliberately not a
/// <see cref="TimeoutException"/> or another type that existing code answers by trying again.
/// </summary>
public sealed class DatabaseWriteTimeoutException(TimeSpan waited, string holder)
    : Exception(FormattableString.Invariant($"The database write waited {waited.TotalSeconds:F0} seconds for its turn and gave up. The database is {holder}"));
