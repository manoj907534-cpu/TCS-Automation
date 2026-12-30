using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using Tcs.Core.Domain;
using Tcs.Core.Workspace;
using Tcs.Data.Models;
using Tcs.Data.Repositories;

namespace Tcs.Data.Sqlite;

/// <summary>
/// SQLite + Dapper implementation of <see cref="IOperatorWorkspaceStore"/>.
/// Reuses existing repositories and keeps all SQL isolated inside Tcs.Data.
/// </summary>
public sealed class SqliteOperatorWorkspaceStore : IOperatorWorkspaceStore
{
    private readonly SqliteDatabase _database;

    public SqliteOperatorWorkspaceStore(SqliteDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void CreateProject(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        using var uow = new SqliteUnitOfWork(_database);
        new ProjectRepository(uow.Connection).Insert(new ProjectRecord
        {
            Id = project.Id,
            ProjectCode = project.ProjectCode,
            Name = project.Name,
            Description = project.Description,
            Status = project.Status == ProjectStatus.Archived ? "ARCHIVED" : "ACTIVE",
            CreatedBy = project.CreatedBy
        });
    }

    public IReadOnlyList<ProjectSummary> ListProjects()
    {
        using var uow = new SqliteUnitOfWork(_database);
        return new ProjectRepository(uow.Connection)
            .List()
            .Select(p => new ProjectSummary(
                p.Id,
                p.ProjectCode,
                p.Name,
                p.Description,
                string.Equals(p.Status, "ARCHIVED", StringComparison.OrdinalIgnoreCase)
                    ? ProjectStatus.Archived
                    : ProjectStatus.Active,
                p.CreatedBy))
            .ToList();
    }

    public IReadOnlyList<TemplateOption> ListTemplatesByProject(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<TemplateOptionRow>(
            """
            SELECT t.id AS TemplateId,
                   t.name AS TemplateName,
                   tr.id AS LatestRevisionId,
                   tr.revision_number AS LatestRevisionNumber,
                   tr.definition AS DefinitionJson
            FROM tcs_templates t
            JOIN tcs_template_revisions tr ON tr.template_id = t.id
            WHERE t.project_id = @ProjectId
              AND t.status = 'ACTIVE'
              AND tr.revision_number = (
                  SELECT MAX(tr2.revision_number)
                  FROM tcs_template_revisions tr2
                  WHERE tr2.template_id = t.id
              )
            ORDER BY t.name ASC;
            """,
            new { ProjectId = projectId });

        return rows
            .Select(r => new TemplateOption(
                r.TemplateId,
                r.TemplateName,
                r.LatestRevisionId,
                (int)r.LatestRevisionNumber,
                r.DefinitionJson))
            .ToList();
    }

    public IReadOnlyList<AtcRevisionOption> ListAtcRevisionsByTcsRevision(string tcsRevisionId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<AtcOptionRow>(
            """
            SELECT ar.id AS Id,
                   ar.tcs_revision_id AS TcsRevisionId,
                   ar.atc_key AS AtcKey,
                   ar.revision_number AS RevisionNumber,
                   ar.title AS Title,
                   (SELECT COUNT(1) FROM atc_steps s WHERE s.atc_revision_id = ar.id) AS StepCount,
                   (SELECT COUNT(1) FROM atc_datasets d WHERE d.atc_revision_id = ar.id AND d.status = 'ACTIVE') AS DatasetCount
            FROM atc_revisions ar
            WHERE ar.tcs_revision_id = @TcsRevisionId
              AND ar.status = 'ACTIVE'
            ORDER BY ar.atc_key ASC, ar.revision_number DESC;
            """,
            new { TcsRevisionId = tcsRevisionId });

        return rows.Select(MapAtcOption).ToList();
    }

    public IReadOnlyList<AtcRevisionOption> ListAtcRevisionsByProject(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<AtcOptionRow>(
            """
            SELECT ar.id AS Id,
                   ar.tcs_revision_id AS TcsRevisionId,
                   ar.atc_key AS AtcKey,
                   ar.revision_number AS RevisionNumber,
                   ar.title AS Title,
                   (SELECT COUNT(1) FROM atc_steps s WHERE s.atc_revision_id = ar.id) AS StepCount,
                   (SELECT COUNT(1) FROM atc_datasets d WHERE d.atc_revision_id = ar.id AND d.status = 'ACTIVE') AS DatasetCount
            FROM atc_revisions ar
            JOIN tcs_revisions tr ON tr.id = ar.tcs_revision_id
            JOIN tcs_documents td ON td.id = tr.tcs_document_id
            WHERE td.project_id = @ProjectId
              AND ar.status = 'ACTIVE'
            ORDER BY ar.atc_key ASC, ar.revision_number DESC;
            """,
            new { ProjectId = projectId });

        return rows.Select(MapAtcOption).ToList();
    }

    public IReadOnlyList<DatasetOption> ListDatasetsByAtcRevision(string atcRevisionId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<DatasetOptionRow>(
            """
            SELECT id AS Id,
                   atc_revision_id AS AtcRevisionId,
                   dataset_key AS DatasetKey,
                   name AS Name,
                   revision_number AS RevisionNumber
            FROM atc_datasets
            WHERE atc_revision_id = @AtcRevisionId
              AND status = 'ACTIVE'
            ORDER BY dataset_key ASC, revision_number DESC;
            """,
            new { AtcRevisionId = atcRevisionId });

        return rows
            .Select(r => new DatasetOption(
                r.Id,
                r.AtcRevisionId,
                r.DatasetKey,
                r.Name,
                (int)r.RevisionNumber))
            .ToList();
    }

    public IReadOnlyList<TestConfigurationSummary> ListTestConfigurationSummariesByProject(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<ConfigSummaryRow>(
            """
            SELECT tc.id AS Id,
                   tc.project_id AS ProjectId,
                   tc.name AS Name,
                   a.name AS ApplicationName,
                   av.version AS ApplicationVersion,
                   t.name AS TargetName,
                   tc.adapter_type AS AdapterType,
                   tc.status AS Status
            FROM test_configurations tc
            JOIN applications a ON a.id = tc.application_id
            JOIN application_versions av ON av.id = tc.application_version_id
            JOIN targets t ON t.id = tc.target_id
            WHERE tc.project_id = @ProjectId
            ORDER BY tc.name ASC;
            """,
            new { ProjectId = projectId });

        return rows
            .Select(r => new TestConfigurationSummary(
                r.Id,
                r.ProjectId,
                r.Name,
                r.ApplicationName,
                r.ApplicationVersion,
                r.TargetName,
                ParseAdapterType(r.AdapterType),
                string.Equals(r.Status, "RETIRED", StringComparison.OrdinalIgnoreCase)
                    ? RevisionStatus.Retired
                    : RevisionStatus.Active))
            .ToList();
    }

    public IReadOnlyList<TestRunSummary> ListTestRunsByProject(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        return new TestRunRepository(uow.Connection)
            .ListTestRunsByProject(projectId)
            .Select(MapTestRun)
            .ToList();
    }

    public int GetNextRunNumber(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var next = uow.Connection.QuerySingle<long>(
            """
            SELECT COALESCE(MAX(run_number), 0) + 1
            FROM test_runs
            WHERE project_id = @ProjectId;
            """,
            new { ProjectId = projectId });

        return (int)next;
    }

    public IReadOnlyList<TestRunValidationSummary> ListValidationsByTestRun(string testRunId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var rows = uow.Connection.Query<ValidationRow>(
            """
            SELECT id AS Id,
                   test_run_id AS TestRunId,
                   validated_at AS ValidatedAt,
                   validator_version AS ValidatorVersion,
                   result AS Result,
                   findings AS Findings,
                   superseded AS Superseded
            FROM test_run_validations
            WHERE test_run_id = @TestRunId
            ORDER BY validated_at DESC;
            """,
            new { TestRunId = testRunId });

        return rows
            .Select(r => new TestRunValidationSummary(
                r.Id,
                r.TestRunId,
                r.ValidatedAt,
                r.ValidatorVersion,
                string.Equals(r.Result, "PASSED", StringComparison.OrdinalIgnoreCase)
                    ? ValidationResult.Passed
                    : ValidationResult.Failed,
                r.Findings,
                r.Superseded != 0))
            .ToList();
    }

    public TestRunTraceSummary? GetTestRunTrace(string testRunId, bool maskSensitiveValues = true)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var trace = new ResultHistoryRepository(uow.Connection).GetTestRunTrace(testRunId, maskSensitiveValues);
        if (trace is null)
        {
            return null;
        }

        ConfigurationSnapshotSummary? snapshot = null;
        if (trace.ConfigurationSnapshot is not null)
        {
            snapshot = new ConfigurationSnapshotSummary(
                trace.ConfigurationSnapshot.ApplicationName,
                trace.ConfigurationSnapshot.ApplicationVersion,
                trace.ConfigurationSnapshot.TargetSnapshot,
                trace.ConfigurationSnapshot.AdapterType,
                trace.ConfigurationSnapshot.AdapterVersion,
                trace.ConfigurationSnapshot.Modules
                    .Select(m => new ModuleTraceItem(m.ModuleName, m.ModuleVersion, m.Role))
                    .ToList());
        }

        var attempts = trace.Attempts
            .Select(a => new AttemptTraceItem(
                a.AttemptId,
                a.AtcKey,
                a.AtcTitle,
                a.DatasetKey,
                a.IsDefaultPlaceholder,
                a.DatasetSnapshot,
                a.AttemptNumber,
                a.Status,
                a.StartedAt,
                a.CompletedAt,
                a.FailureSummary,
                a.Steps.Select(s => new StepTraceItem(
                    s.Id,
                    s.AttemptId,
                    s.StepSequence,
                    s.ActionType,
                    s.TargetReference,
                    s.ExpectedResult,
                    s.ActualResult,
                    s.ResultState,
                    s.ErrorCode,
                    s.ErrorMessage)).ToList(),
                a.Failures.Select(f => new FailureTraceItem(
                    f.Id,
                    f.AttemptId ?? a.AttemptId,
                    f.StepResultId,
                    f.Category,
                    f.Code,
                    f.Message,
                    f.TechnicalDetails)).ToList(),
                a.Evidence.Select(e => new EvidenceTraceItem(
                    e.Id,
                    e.TestRunId,
                    e.AttemptId,
                    e.StepResultId,
                    e.EvidenceType,
                    e.FilePath,
                    e.FileHash,
                    e.CapturedAt,
                    e.Description)).ToList()))
            .ToList();

        return new TestRunTraceSummary(MapTestRun(trace.TestRun), snapshot, attempts);
    }

    public Tcs.Core.Persistence.ResolvedStepMapping EnsureStrongObjectMapping(
        string projectId,
        string atcKey,
        string logicalObjectKey,
        AdapterType adapterType,
        string targetLocator,
        string identificationMethod)
    {
        var adapterSql = adapterType switch
        {
            AdapterType.Windows => "WINDOWS",
            AdapterType.EmbeddedLinuxQt => "EMBEDDED_LINUX_QT",
            AdapterType.Web => "WEB",
            _ => throw new ArgumentOutOfRangeException(nameof(adapterType), adapterType, null)
        };

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var existingMappingId = uow.Connection.QuerySingleOrDefault<string>(
            """
            SELECT id
            FROM object_mappings
            WHERE project_id = @ProjectId
              AND atc_key = @AtcKey
              AND logical_object_key = @LogicalObjectKey
              AND adapter_type = @AdapterType;
            """,
            new
            {
                ProjectId = projectId,
                AtcKey = atcKey,
                LogicalObjectKey = logicalObjectKey,
                AdapterType = adapterSql
            },
            uow.Transaction);

        if (existingMappingId is null)
        {
            existingMappingId = Guid.NewGuid().ToString("N");
            uow.Connection.Execute(
                """
                INSERT INTO object_mappings (id, project_id, atc_key, logical_object_key, adapter_type)
                VALUES (@Id, @ProjectId, @AtcKey, @LogicalObjectKey, @AdapterType);
                """,
                new
                {
                    Id = existingMappingId,
                    ProjectId = projectId,
                    AtcKey = atcKey,
                    LogicalObjectKey = logicalObjectKey,
                    AdapterType = adapterSql
                },
                uow.Transaction);
        }

        var existingRev = uow.Connection.QuerySingleOrDefault<MappingRevisionRow>(
            """
            SELECT id AS Id,
                   target_locator AS TargetLocator,
                   identification_method AS IdentificationMethod
            FROM mapping_revisions
            WHERE mapping_id = @MappingId
              AND confidence_state = 'STRONG'
            ORDER BY revision_number DESC
            LIMIT 1;
            """,
            new { MappingId = existingMappingId },
            uow.Transaction);

        if (existingRev is not null)
        {
            uow.Commit();
            return new Tcs.Core.Persistence.ResolvedStepMapping(
                existingMappingId,
                existingRev.Id,
                existingRev.TargetLocator,
                existingRev.IdentificationMethod,
                MappingConfidenceState.Strong);
        }

        var nextRev = uow.Connection.QuerySingle<long>(
            """
            SELECT COALESCE(MAX(revision_number), 0) + 1
            FROM mapping_revisions
            WHERE mapping_id = @MappingId;
            """,
            new { MappingId = existingMappingId },
            uow.Transaction);

        var revId = Guid.NewGuid().ToString("N");
        uow.Connection.Execute(
            """
            INSERT INTO mapping_revisions (
                id, mapping_id, revision_number, target_locator, identification_method, confidence_state)
            VALUES (
                @Id, @MappingId, @RevisionNumber, @TargetLocator, @IdentificationMethod, 'STRONG');
            """,
            new
            {
                Id = revId,
                MappingId = existingMappingId,
                RevisionNumber = (int)nextRev,
                TargetLocator = targetLocator,
                IdentificationMethod = identificationMethod
            },
            uow.Transaction);

        uow.Commit();

        return new Tcs.Core.Persistence.ResolvedStepMapping(
            existingMappingId,
            revId,
            targetLocator,
            identificationMethod,
            MappingConfidenceState.Strong);
    }

    private static AtcRevisionOption MapAtcOption(AtcOptionRow row) =>
        new(
            row.Id,
            row.TcsRevisionId,
            row.AtcKey,
            (int)row.RevisionNumber,
            row.Title,
            (int)row.StepCount,
            (int)row.DatasetCount);

    private static TestRunSummary MapTestRun(TestRunRecord r) =>
        new(
            r.Id,
            r.ProjectId,
            r.RunName,
            r.RunNumber,
            ParseTestRunStatus(r.Status),
            r.Outcome is null ? null : ParseTestRunOutcome(r.Outcome),
            ParseAdapterType(r.AdapterType),
            string.Equals(r.FailureContinuationPolicy, "CONTINUE", StringComparison.OrdinalIgnoreCase)
                ? FailureContinuationPolicy.Continue
                : FailureContinuationPolicy.Stop,
            r.CreatedBy,
            r.StartedAt,
            r.CompletedAt);

    private static AdapterType ParseAdapterType(string value) =>
        value?.ToUpperInvariant() switch
        {
            "WINDOWS" => AdapterType.Windows,
            "EMBEDDED_LINUX_QT" => AdapterType.EmbeddedLinuxQt,
            "WEB" => AdapterType.Web,
            _ => throw new InvalidOperationException($"Unsupported adapter type '{value}'.")
        };

    private static TestRunStatus ParseTestRunStatus(string value) =>
        value?.ToUpperInvariant() switch
        {
            "DRAFT" => TestRunStatus.Draft,
            "READY_FOR_VALIDATION" => TestRunStatus.ReadyForValidation,
            "VALIDATION_FAILED" => TestRunStatus.ValidationFailed,
            "READY" => TestRunStatus.Ready,
            "RUNNING" => TestRunStatus.Running,
            "PAUSED" => TestRunStatus.Paused,
            "COMPLETED" => TestRunStatus.Completed,
            "STOPPED" => TestRunStatus.Stopped,
            "INTERRUPTED" => TestRunStatus.Interrupted,
            _ => throw new InvalidOperationException($"Unsupported test run status '{value}'.")
        };

    private static TestRunOutcome ParseTestRunOutcome(string value) =>
        value?.ToUpperInvariant() switch
        {
            "PASS" => TestRunOutcome.Pass,
            "FAIL" => TestRunOutcome.Fail,
            "BLOCKED" => TestRunOutcome.Blocked,
            "PARTIAL" => TestRunOutcome.Partial,
            "NOT_EVALUATED" => TestRunOutcome.NotEvaluated,
            _ => throw new InvalidOperationException($"Unsupported test run outcome '{value}'.")
        };

    private sealed class TemplateOptionRow
    {
        public string TemplateId { get; init; } = string.Empty;
        public string TemplateName { get; init; } = string.Empty;
        public string LatestRevisionId { get; init; } = string.Empty;
        public long LatestRevisionNumber { get; init; }
        public string DefinitionJson { get; init; } = string.Empty;
    }

    private sealed class AtcOptionRow
    {
        public string Id { get; init; } = string.Empty;
        public string TcsRevisionId { get; init; } = string.Empty;
        public string AtcKey { get; init; } = string.Empty;
        public long RevisionNumber { get; init; }
        public string Title { get; init; } = string.Empty;
        public long StepCount { get; init; }
        public long DatasetCount { get; init; }
    }

    private sealed class DatasetOptionRow
    {
        public string Id { get; init; } = string.Empty;
        public string AtcRevisionId { get; init; } = string.Empty;
        public string DatasetKey { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public long RevisionNumber { get; init; }
    }

    private sealed class ConfigSummaryRow
    {
        public string Id { get; init; } = string.Empty;
        public string ProjectId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string ApplicationName { get; init; } = string.Empty;
        public string ApplicationVersion { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public string AdapterType { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
    }

    private sealed class ValidationRow
    {
        public string Id { get; init; } = string.Empty;
        public string TestRunId { get; init; } = string.Empty;
        public string ValidatedAt { get; init; } = string.Empty;
        public string ValidatorVersion { get; init; } = string.Empty;
        public string Result { get; init; } = string.Empty;
        public string Findings { get; init; } = string.Empty;
        public long Superseded { get; init; }
    }

    private sealed class MappingRevisionRow
    {
        public string Id { get; init; } = string.Empty;
        public string TargetLocator { get; init; } = string.Empty;
        public string IdentificationMethod { get; init; } = string.Empty;
    }
}
