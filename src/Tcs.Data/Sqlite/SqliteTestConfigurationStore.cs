using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dapper;
using Tcs.Core.Configuration;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;

namespace Tcs.Data.Sqlite;

/// <summary>
/// SQLite + Dapper implementation of <see cref="ITestConfigurationStore"/>.
/// Manages applications, modules (hardware/firmware/software), targets, and reusable Test Configurations.
/// </summary>
public sealed class SqliteTestConfigurationStore : ITestConfigurationStore
{
    private readonly SqliteDatabase _database;

    public SqliteTestConfigurationStore(SqliteDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void CreateApplication(ApplicationEntity application)
    {
        ArgumentNullException.ThrowIfNull(application);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO applications (id, project_id, name, executable_name, description)
            VALUES (@Id, @ProjectId, @Name, @ExecutableName, @Description);
            """,
            application);
    }

    public void CreateApplicationVersion(ApplicationVersionEntity version)
    {
        ArgumentNullException.ThrowIfNull(version);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO application_versions (id, application_id, version, build_number, artifact_hash, notes)
            VALUES (@Id, @ApplicationId, @Version, @BuildNumber, @ArtifactHash, @Notes);
            """,
            version);
    }

    public void CreateModule(ModuleEntity module)
    {
        ArgumentNullException.ThrowIfNull(module);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO modules (id, project_id, parent_module_id, name, module_code, module_type)
            VALUES (@Id, @ProjectId, @ParentModuleId, @Name, @ModuleCode, @ModuleType);
            """,
            new
            {
                module.Id,
                module.ProjectId,
                module.ParentModuleId,
                module.Name,
                module.ModuleCode,
                ModuleType = ToSql(module.ModuleType)
            });
    }

    public void CreateModuleVersion(ModuleVersionEntity version)
    {
        ArgumentNullException.ThrowIfNull(version);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO module_versions (id, module_id, version, build_number, artifact_hash, notes)
            VALUES (@Id, @ModuleId, @Version, @BuildNumber, @ArtifactHash, @Notes);
            """,
            version);
    }

    public void CreateTarget(TargetEntity target)
    {
        ArgumentNullException.ThrowIfNull(target);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO targets (id, project_id, name, target_type, host_identifier, network_identifier, notes)
            VALUES (@Id, @ProjectId, @Name, @TargetType, @HostIdentifier, @NetworkIdentifier, @Notes);
            """,
            target);
    }

    public void CreateTestConfiguration(TestConfigurationEntity configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        uow.Connection.Execute(
            """
            INSERT INTO test_configurations (
                id, project_id, name, description,
                application_id, application_version_id, target_id, adapter_type, status)
            VALUES (
                @Id, @ProjectId, @Name, @Description,
                @ApplicationId, @ApplicationVersionId, @TargetId, @AdapterType, @Status);
            """,
            new
            {
                configuration.Id,
                configuration.ProjectId,
                configuration.Name,
                configuration.Description,
                configuration.ApplicationId,
                configuration.ApplicationVersionId,
                configuration.TargetId,
                AdapterType = ToSql(configuration.AdapterType),
                Status = configuration.Status == RevisionStatus.Retired ? "RETIRED" : "ACTIVE"
            },
            uow.Transaction);

        foreach (var module in configuration.Modules)
        {
            uow.Connection.Execute(
                """
                INSERT INTO test_configuration_modules (
                    test_configuration_id, module_id, module_version_id, role)
                VALUES (
                    @TestConfigurationId, @ModuleId, @ModuleVersionId, @Role);
                """,
                new
                {
                    TestConfigurationId = configuration.Id,
                    module.ModuleId,
                    module.ModuleVersionId,
                    module.Role
                },
                uow.Transaction);
        }

        uow.Commit();
    }

    public TestConfigurationEntity? GetTestConfiguration(string testConfigurationId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var row = uow.Connection.QuerySingleOrDefault<ConfigRow>(
            """
            SELECT id AS Id,
                   project_id AS ProjectId,
                   name AS Name,
                   description AS Description,
                   application_id AS ApplicationId,
                   application_version_id AS ApplicationVersionId,
                   target_id AS TargetId,
                   adapter_type AS AdapterType,
                   status AS Status
            FROM test_configurations
            WHERE id = @Id;
            """,
            new { Id = testConfigurationId });

        return row is null ? null : HydrateConfiguration(uow, row);
    }

    public IReadOnlyList<TestConfigurationEntity> ListTestConfigurationsByProject(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<ConfigRow>(
            """
            SELECT id AS Id,
                   project_id AS ProjectId,
                   name AS Name,
                   description AS Description,
                   application_id AS ApplicationId,
                   application_version_id AS ApplicationVersionId,
                   target_id AS TargetId,
                   adapter_type AS AdapterType,
                   status AS Status
            FROM test_configurations
            WHERE project_id = @ProjectId
            ORDER BY name ASC;
            """,
            new { ProjectId = projectId }).ToList();

        return rows.Select(r => HydrateConfiguration(uow, r)).ToList();
    }

    public ConfigurationSnapshotData? BuildConfigurationSnapshot(
        string testConfigurationId,
        string? environmentSnapshotJson = null)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var row = uow.Connection.QuerySingleOrDefault<SnapshotSourceRow>(
            """
            SELECT tc.id AS ConfigId,
                   tc.application_version_id AS AppVersionId,
                   tc.target_id AS TargetId,
                   tc.adapter_type AS AdapterType,
                   a.name AS AppName,
                   av.version AS AppVersion,
                   t.name AS TargetName,
                   t.target_type AS TargetType,
                   t.host_identifier AS HostIdentifier,
                   t.network_identifier AS NetworkIdentifier
            FROM test_configurations tc
            JOIN applications a ON a.id = tc.application_id
            JOIN application_versions av ON av.id = tc.application_version_id
            JOIN targets t ON t.id = tc.target_id
            WHERE tc.id = @Id;
            """,
            new { Id = testConfigurationId });

        if (row is null)
        {
            return null;
        }

        var modules = uow.Connection.Query<ModuleSnapshotData>(
            """
            SELECT m.id AS ModuleId,
                   m.name AS ModuleName,
                   mv.version AS ModuleVersion,
                   tcm.role AS Role
            FROM test_configuration_modules tcm
            JOIN modules m ON m.id = tcm.module_id
            JOIN module_versions mv ON mv.id = tcm.module_version_id
            WHERE tcm.test_configuration_id = @ConfigId
            ORDER BY m.module_code ASC;
            """,
            new { row.ConfigId }).ToList();

        var targetSnapshotJson = JsonSerializer.Serialize(new
        {
            name = row.TargetName,
            targetType = row.TargetType,
            hostIdentifier = row.HostIdentifier,
            networkIdentifier = row.NetworkIdentifier
        });

        return new ConfigurationSnapshotData(
            SourceTestConfigurationId: row.ConfigId,
            SourceApplicationVersionId: row.AppVersionId,
            SourceTargetId: row.TargetId,
            ApplicationName: row.AppName,
            ApplicationVersion: row.AppVersion,
            TargetSnapshotJson: targetSnapshotJson,
            AdapterType: ParseAdapterType(row.AdapterType),
            AdapterVersion: null,
            EnvironmentSnapshotJson: environmentSnapshotJson,
            Modules: modules);
    }

    private static TestConfigurationEntity HydrateConfiguration(SqliteUnitOfWork uow, ConfigRow row)
    {
        var modules = uow.Connection.Query<TestConfigurationModuleSelection>(
            """
            SELECT module_id AS ModuleId,
                   module_version_id AS ModuleVersionId,
                   role AS Role
            FROM test_configuration_modules
            WHERE test_configuration_id = @ConfigId
            ORDER BY module_id ASC;
            """,
            new { ConfigId = row.Id }).ToList();

        return new TestConfigurationEntity(
            row.Id,
            row.ProjectId,
            row.Name,
            row.ApplicationId,
            row.ApplicationVersionId,
            row.TargetId,
            ParseAdapterType(row.AdapterType),
            modules,
            row.Description,
            row.Status == "RETIRED" ? RevisionStatus.Retired : RevisionStatus.Active);
    }

    private static string ToSql(ModuleType value) => value switch
    {
        ModuleType.Hardware => "HARDWARE",
        ModuleType.Firmware => "FIRMWARE",
        ModuleType.Software => "SOFTWARE",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(AdapterType value) => value switch
    {
        AdapterType.Windows => "WINDOWS",
        AdapterType.EmbeddedLinuxQt => "EMBEDDED_LINUX_QT",
        AdapterType.Web => "WEB",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static AdapterType ParseAdapterType(string value) => value?.ToUpperInvariant() switch
    {
        "WINDOWS" => AdapterType.Windows,
        "EMBEDDED_LINUX_QT" => AdapterType.EmbeddedLinuxQt,
        "WEB" => AdapterType.Web,
        _ => throw new InvalidOperationException($"Unsupported adapter type '{value}'.")
    };

    private sealed record ConfigRow
    {
        public string Id { get; init; } = string.Empty;
        public string ProjectId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? Description { get; init; }
        public string ApplicationId { get; init; } = string.Empty;
        public string ApplicationVersionId { get; init; } = string.Empty;
        public string TargetId { get; init; } = string.Empty;
        public string AdapterType { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
    }

    private sealed record SnapshotSourceRow
    {
        public string ConfigId { get; init; } = string.Empty;
        public string AppVersionId { get; init; } = string.Empty;
        public string TargetId { get; init; } = string.Empty;
        public string AdapterType { get; init; } = string.Empty;
        public string AppName { get; init; } = string.Empty;
        public string AppVersion { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public string TargetType { get; init; } = string.Empty;
        public string? HostIdentifier { get; init; }
        public string? NetworkIdentifier { get; init; }
    }
}
