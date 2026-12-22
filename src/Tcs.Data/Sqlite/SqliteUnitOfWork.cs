using System;
using System.Data;

namespace Tcs.Data.Sqlite;

/// <summary>
/// Manages a single SQLite connection and optional explicit transaction across repositories.
/// Rolls back uncommitted transactions automatically on dispose.
/// </summary>
public sealed class SqliteUnitOfWork : IDisposable
{
    private bool _disposed;

    public SqliteUnitOfWork(SqliteDatabase database)
    {
        if (database is null)
        {
            throw new ArgumentNullException(nameof(database));
        }

        Connection = database.OpenConnection();
    }

    public IDbConnection Connection { get; }

    public IDbTransaction? Transaction { get; private set; }

    public void BeginTransaction(IsolationLevel isolationLevel = IsolationLevel.Serializable)
    {
        ThrowIfDisposed();
        if (Transaction is not null)
        {
            throw new InvalidOperationException("A transaction is already active on this unit of work.");
        }

        Transaction = Connection.BeginTransaction(isolationLevel);
    }

    public void Commit()
    {
        ThrowIfDisposed();
        if (Transaction is null)
        {
            throw new InvalidOperationException("No active transaction to commit.");
        }

        Transaction.Commit();
        Transaction.Dispose();
        Transaction = null;
    }

    public void Rollback()
    {
        ThrowIfDisposed();
        if (Transaction is null)
        {
            return;
        }

        Transaction.Rollback();
        Transaction.Dispose();
        Transaction = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            Transaction?.Rollback();
        }
        catch
        {
            // Swallow rollback errors during cleanup so connection disposal still completes.
        }
        finally
        {
            Transaction?.Dispose();
            Transaction = null;
            Connection.Dispose();
            _disposed = true;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
