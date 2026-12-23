using System.Collections.Generic;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;

namespace Tcs.Core.Configuration;

public sealed record ApplicationEntity(
    string Id,
    string ProjectId,
    string Name,
    string? ExecutableName = null,
    string? Description = null);

public sealed record ApplicationVersionEntity(
    string Id,
    string ApplicationId,
    string Version,
    string? BuildNumber = null,
    string? ArtifactHash = null,
    string? Notes = null);

public sealed record ModuleEntity(
    string Id,
    string ProjectId,
    string Name,
    string ModuleCode,
    ModuleType ModuleType,
    string? ParentModuleId = null);

public sealed record ModuleVersionEntity(
    string Id,
    string ModuleId,
    string Version,
    string? BuildNumber = null,
    string? ArtifactHash = null,
    string? Notes = null);

public sealed record TargetEntity(
    string Id,
    string ProjectId,
    string Name,
    string TargetType,
    string? HostIdentifier = null,
    string? NetworkIdentifier = null,
    string? Notes = null);

public sealed record TestConfigurationModuleSelection(
    string ModuleId,
    string ModuleVersionId,
    string? Role = null);

public sealed record TestConfigurationEntity(
    string Id,
    string ProjectId,
    string Name,
    string ApplicationId,
    string ApplicationVersionId,
    string TargetId,
    AdapterType AdapterType,
    IReadOnlyList<TestConfigurationModuleSelection> Modules,
    string? Description = null,
    RevisionStatus Status = RevisionStatus.Active);

/// <summary>
/// Technology-independent persistence port for applications, modules, targets, and reusable Test Configurations.
/// </summary>
public interface ITestConfigurationStore
{
    void CreateApplication(ApplicationEntity application);

    void CreateApplicationVersion(ApplicationVersionEntity version);

    void CreateModule(ModuleEntity module);

    void CreateModuleVersion(ModuleVersionEntity version);

    void CreateTarget(TargetEntity target);

    void CreateTestConfiguration(TestConfigurationEntity configuration);

    TestConfigurationEntity? GetTestConfiguration(string testConfigurationId);

    IReadOnlyList<TestConfigurationEntity> ListTestConfigurationsByProject(string projectId);

    /// <summary>
    /// Resolves a reusable Test Configuration into an immutable <see cref="ConfigurationSnapshotData"/>
    /// ready for Test Run execution without coupling callers to SQLite.
    /// </summary>
    ConfigurationSnapshotData? BuildConfigurationSnapshot(
        string testConfigurationId,
        string? environmentSnapshotJson = null);
}
