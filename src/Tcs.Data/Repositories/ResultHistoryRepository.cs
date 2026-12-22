using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using Tcs.Core.Security;
using Tcs.Data.Models;

namespace Tcs.Data.Repositories;

public sealed record ModuleSnapshotTrace(
    string ModuleName,
    string ModuleVersion,
    string? Role);

public sealed record ConfigurationSnapshotTrace(
    string ApplicationName,
    string ApplicationVersion,
    string TargetSnapshot,
    string AdapterType,
    string? AdapterVersion,
    IReadOnlyList<ModuleSnapshotTrace> Modules);

public sealed record AttemptTrace(
    string AttemptId,
    string AtcKey,
    string AtcTitle,
    string? DatasetKey,
    bool IsDefaultPlaceholder,
    string? DatasetSnapshot,
    int AttemptNumber,
    string Status,
    string? StartedAt,
    string? CompletedAt,
    string? FailureSummary,
    IReadOnlyList<StepResultRecord> Steps,
    IReadOnlyList<FailureRecord> Failures,
    IReadOnlyList<EvidenceRecord> Evidence);

public sealed record TestRunTrace(
    TestRunRecord TestRun,
    ConfigurationSnapshotTrace? ConfigurationSnapshot,
    IReadOnlyList<AttemptTrace> Attempts);

/// <summary>
/// Read-side traceability query repository for M6 Results & History views and future reports.
/// Masks sensitive dataset values by default via <see cref="SensitiveValueMasker"/>.
/// </summary>
public sealed class ResultHistoryRepository
{
    private readonly IDbConnection _connection;
    private readonly IDbTransaction? _transaction;

    public ResultHistoryRepository(IDbConnection connection, IDbTransaction? transaction = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _transaction = transaction;
    }

    public TestRunTrace? GetTestRunTrace(string testRunId, bool maskSensitiveValues = true)
    {
        var runRepo = new TestRunRepository(_connection, _transaction);
        var evidenceRepo = new EvidenceRepository(_connection, _transaction);

        var run = runRepo.GetTestRunById(testRunId);
        if (run is null)
        {
            return null;
        }

        var snapshotRow = _connection.QuerySingleOrDefault<SnapshotRow>(
            """
            SELECT id AS Id,
                   application_name AS ApplicationName,
                   application_version AS ApplicationVersion,
                   target_snapshot AS TargetSnapshot,
                   adapter_type AS AdapterType,
                   adapter_version AS AdapterVersion
            FROM test_run_configuration_snapshots
            WHERE test_run_id = @TestRunId;
            """,
            new { TestRunId = testRunId },
            _transaction);

        ConfigurationSnapshotTrace? snapshot = null;
        if (snapshotRow is not null)
        {
            var modules = _connection.Query<ModuleSnapshotTrace>(
                """
                SELECT module_name AS ModuleName,
                       module_version AS ModuleVersion,
                       role AS Role
                FROM test_run_module_snapshots
                WHERE snapshot_id = @SnapshotId
                ORDER BY module_name;
                """,
                new { SnapshotId = snapshotRow.Id },
                _transaction).ToList();

            snapshot = new ConfigurationSnapshotTrace(
                snapshotRow.ApplicationName,
                snapshotRow.ApplicationVersion,
                maskSensitiveValues ? SensitiveValueMasker.MaskJson(snapshotRow.TargetSnapshot) : snapshotRow.TargetSnapshot,
                snapshotRow.AdapterType,
                snapshotRow.AdapterVersion,
                modules);
        }

        var attemptRows = _connection.Query<AttemptRow>(
            """
            SELECT ea.id AS AttemptId,
                   ar.atc_key AS AtcKey,
                   ar.title AS AtcTitle,
                   ad.dataset_key AS DatasetKey,
                   trd.is_default_placeholder AS IsDefaultPlaceholder,
                   trd.dataset_snapshot AS DatasetSnapshot,
                   ea.attempt_number AS AttemptNumber,
                   ea.status AS Status,
                   ea.started_at AS StartedAt,
                   ea.completed_at AS CompletedAt,
                   ea.failure_summary AS FailureSummary
            FROM execution_attempts ea
            JOIN test_run_datasets trd ON trd.id = ea.test_run_dataset_id
            JOIN test_run_atcs tra ON tra.id = trd.test_run_atc_id
            JOIN atc_revisions ar ON ar.id = tra.atc_revision_id
            LEFT JOIN atc_datasets ad ON ad.id = trd.dataset_id
            WHERE tra.test_run_id = @TestRunId
            ORDER BY tra.sequence_no ASC, trd.sequence_no ASC, ea.attempt_number ASC;
            """,
            new { TestRunId = testRunId },
            _transaction).ToList();

        var attempts = new List<AttemptTrace>(attemptRows.Count);
        foreach (var row in attemptRows)
        {
            var steps = runRepo.ListStepResultsByAttempt(row.AttemptId);
            var failures = new List<FailureRecord>(runRepo.ListFailuresByAttempt(row.AttemptId));
            foreach (var step in steps)
            {
                failures.AddRange(runRepo.ListFailuresByStepResult(step.Id));
            }

            var evidence = evidenceRepo.ListByAttempt(row.AttemptId);
            var datasetSnapshot = row.DatasetSnapshot is null
                ? null
                : (maskSensitiveValues ? SensitiveValueMasker.MaskJson(row.DatasetSnapshot) : row.DatasetSnapshot);

            attempts.Add(new AttemptTrace(
                row.AttemptId,
                row.AtcKey,
                row.AtcTitle,
                row.DatasetKey,
                row.IsDefaultPlaceholder == 1,
                datasetSnapshot,
                row.AttemptNumber,
                row.Status,
                row.StartedAt,
                row.CompletedAt,
                row.FailureSummary,
                steps,
                failures,
                evidence));
        }

        return new TestRunTrace(run, snapshot, attempts);
    }

    private sealed record SnapshotRow
    {
        public string Id { get; init; } = string.Empty;
        public string ApplicationName { get; init; } = string.Empty;
        public string ApplicationVersion { get; init; } = string.Empty;
        public string TargetSnapshot { get; init; } = string.Empty;
        public string AdapterType { get; init; } = string.Empty;
        public string? AdapterVersion { get; init; }
    }

    private sealed record AttemptRow
    {
        public string AttemptId { get; init; } = string.Empty;
        public string AtcKey { get; init; } = string.Empty;
        public string AtcTitle { get; init; } = string.Empty;
        public string? DatasetKey { get; init; }
        public int IsDefaultPlaceholder { get; init; }
        public string? DatasetSnapshot { get; init; }
        public int AttemptNumber { get; init; }
        public string Status { get; init; } = string.Empty;
        public string? StartedAt { get; init; }
        public string? CompletedAt { get; init; }
        public string? FailureSummary { get; init; }
    }
}
