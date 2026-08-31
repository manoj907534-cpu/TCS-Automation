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
        return connection;
    }

    public void EnsureDatabase()
    {
        // Minimal initialization: ensure the database file exists and PRAGMA foreign_keys=ON
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        // No retained resources. Method present for compatibility.
    }
}
