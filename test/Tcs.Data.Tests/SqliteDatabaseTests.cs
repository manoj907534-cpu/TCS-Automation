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

        // Subsequent open returns the same connection
        using var conn2 = db.OpenConnection();
        Assert.Equal(System.Data.ConnectionState.Open, conn2.State);
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
        catch { }
    }
}
