using System;
using System.Data;
using Microsoft.Data.Sqlite;

namespace Tcs.Data.Sqlite;

public sealed class SqliteDatabase : IDisposable
{
    private readonly string _connectionString;

    public SqliteDatabase(string connectionString)
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
    }

    public IDbConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();

        return connection;
    }

    public void EnsureDatabase()
    {
        // Ensure the database file exists and enable WAL mode (persisted in DB file).
        // PRAGMA foreign_keys is per-connection and is applied in OpenConnection().
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL;";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        // No retained resources. Method present for compatibility.
    }
}
