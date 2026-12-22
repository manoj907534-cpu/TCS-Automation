using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Dapper;

namespace Tcs.Data.Sqlite;

/// <summary>
/// Applies embedded SQLite SQL migrations in version order and records them in <c>schema_migrations</c>.
/// </summary>
public sealed class SqliteSchemaMigrator
{
    private const string MigrationsResourceMarker = ".Sqlite.Migrations.";
    private readonly SqliteDatabase _database;
    private readonly Assembly _migrationAssembly;

    public SqliteSchemaMigrator(SqliteDatabase database, Assembly? migrationAssembly = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _migrationAssembly = migrationAssembly ?? typeof(SqliteSchemaMigrator).Assembly;
    }

    public IReadOnlyList<string> Migrate()
    {
        _database.EnsureDatabase();

        using var connection = _database.OpenConnection();
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version     TEXT PRIMARY KEY,
                name        TEXT NOT NULL,
                applied_at  TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
            );
            """);

        var appliedVersions = connection
            .Query<string>("SELECT version FROM schema_migrations;")
            .ToHashSet(StringComparer.Ordinal);

        var migrations = DiscoverMigrations(_migrationAssembly);
        var newlyApplied = new List<string>();

        foreach (var migration in migrations)
        {
            if (appliedVersions.Contains(migration.Version))
            {
                continue;
            }

            var sql = ReadEmbeddedSql(_migrationAssembly, migration.ResourceName);

            using var transaction = connection.BeginTransaction();
            try
            {
                using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }

                connection.Execute(
                    "INSERT INTO schema_migrations (version, name) VALUES (@Version, @Name);",
                    new { migration.Version, migration.Name },
                    transaction);

                transaction.Commit();
                newlyApplied.Add(migration.Version);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        return newlyApplied;
    }

    private static IReadOnlyList<MigrationDescriptor> DiscoverMigrations(Assembly assembly)
    {
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.Contains(MigrationsResourceMarker, StringComparison.Ordinal)
                        && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal);

        var result = new List<MigrationDescriptor>();
        foreach (var resourceName in resources)
        {
            var markerIndex = resourceName.IndexOf(MigrationsResourceMarker, StringComparison.Ordinal);
            var fileName = resourceName[(markerIndex + MigrationsResourceMarker.Length)..];
            var baseName = fileName[..^4]; // strip ".sql"

            var separatorIndex = baseName.IndexOf('_');
            if (separatorIndex <= 0 || separatorIndex == baseName.Length - 1)
            {
                throw new InvalidOperationException(
                    $"Invalid migration filename '{fileName}'. Expected '<version>_<name>.sql'.");
            }

            var version = baseName[..separatorIndex];
            var name = baseName[(separatorIndex + 1)..];
            result.Add(new MigrationDescriptor(version, name, resourceName));
        }

        return result
            .OrderBy(m => m.Version, StringComparer.Ordinal)
            .ToList();
    }

    private static string ReadEmbeddedSql(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' could not be opened.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record MigrationDescriptor(string Version, string Name, string ResourceName);
}
