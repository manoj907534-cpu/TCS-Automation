using System;
using System.IO;
using Tcs.Data.Sqlite;
using Xunit;

namespace Tcs.Data.Tests;

public class SqliteDatabaseTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _conn;

    public SqliteDatabaseTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tcs_test_{Guid.NewGuid():N}.db");
        _conn = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
    }

    [Fact]
    public void CreateDatabase_FileIsCreatedAndCanOpen()
    {
        var db = new SqliteDatabase(_conn);
        db.EnsureDatabase();
        Assert.True(File.Exists(_dbPath));

        using var conn = db.OpenConnection();
        Assert.NotNull(conn);
        Assert.Equal(System.Data.ConnectionState.Open, conn.State);
    }

    [Fact]
    public void ReopenDatabase_AllowsMultipleOpens()
    {
        var db = new SqliteDatabase(_conn);
        db.EnsureDatabase();

        using var conn1 = db.OpenConnection();
        Assert.Equal(System.Data.ConnectionState.Open, conn1.State);

        // Subsequent open returns a new open connection
        using var conn2 = db.OpenConnection();
        Assert.Equal(System.Data.ConnectionState.Open, conn2.State);
        Assert.NotSame(conn1, conn2);
    }

    [Fact]
    public void OpenConnection_EnforcesForeignKeys()
    {
        var db = new SqliteDatabase(_conn);
        db.EnsureDatabase();

        using var conn = db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys;";
        var result = Convert.ToInt64(cmd.ExecuteScalar());
        Assert.Equal(1L, result);
    }

    [Fact]
    public void OpenConnection_RejectsOrphanForeignKeyInsert()
    {
        var db = new SqliteDatabase(_conn);
        db.EnsureDatabase();

        using var conn = db.OpenConnection();
        using var setup = conn.CreateCommand();
        setup.CommandText = """
            CREATE TABLE parent (id TEXT PRIMARY KEY);
            CREATE TABLE child (id TEXT PRIMARY KEY, parent_id TEXT NOT NULL REFERENCES parent(id));
            """;
        setup.ExecuteNonQuery();

        using var insert = conn.CreateCommand();
        insert.CommandText = "INSERT INTO child (id, parent_id) VALUES ('c1', 'missing');";
        var ex = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => insert.ExecuteNonQuery());
        Assert.Equal(19, ex.SqliteErrorCode); // SQLITE_CONSTRAINT
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
            var walPath = _dbPath + "-wal";
            var shmPath = _dbPath + "-shm";
            if (File.Exists(walPath)) File.Delete(walPath);
            if (File.Exists(shmPath)) File.Delete(shmPath);
        }
        catch { }
    }
}
