using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using Tcs.Data.Models;

namespace Tcs.Data.Repositories;

public sealed class EvidenceRepository
{
    private const string SelectColumns = """
        id AS Id,
        project_id AS ProjectId,
        test_run_id AS TestRunId,
        attempt_id AS AttemptId,
        step_result_id AS StepResultId,
        evidence_type AS EvidenceType,
        file_path AS FilePath,
        file_hash AS FileHash,
        captured_at AS CapturedAt,
        description AS Description
        """;

    private readonly IDbConnection _connection;
    private readonly IDbTransaction? _transaction;

    public EvidenceRepository(IDbConnection connection, IDbTransaction? transaction = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _transaction = transaction;
    }

    public void Insert(EvidenceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        _connection.Execute(
            """
            INSERT INTO evidence (
                id, project_id, test_run_id, attempt_id, step_result_id,
                evidence_type, file_path, file_hash, captured_at, description)
            VALUES (
                @Id, @ProjectId, @TestRunId, @AttemptId, @StepResultId,
                @EvidenceType, @FilePath, @FileHash, @CapturedAt, @Description);
            """,
            record,
            _transaction);
    }

    public EvidenceRecord? GetById(string id) =>
        _connection.QuerySingleOrDefault<EvidenceRecord>(
            $"SELECT {SelectColumns} FROM evidence WHERE id = @Id;",
            new { Id = id },
            _transaction);

    public IReadOnlyList<EvidenceRecord> ListByTestRun(string testRunId) =>
        _connection.Query<EvidenceRecord>(
            $"SELECT {SelectColumns} FROM evidence WHERE test_run_id = @TestRunId ORDER BY captured_at ASC;",
            new { TestRunId = testRunId },
            _transaction).ToList();

    public IReadOnlyList<EvidenceRecord> ListByAttempt(string attemptId) =>
        _connection.Query<EvidenceRecord>(
            $"SELECT {SelectColumns} FROM evidence WHERE attempt_id = @AttemptId ORDER BY captured_at ASC;",
            new { AttemptId = attemptId },
            _transaction).ToList();

    public IReadOnlyList<EvidenceRecord> ListByStepResult(string stepResultId) =>
        _connection.Query<EvidenceRecord>(
            $"SELECT {SelectColumns} FROM evidence WHERE step_result_id = @StepResultId ORDER BY captured_at ASC;",
            new { StepResultId = stepResultId },
            _transaction).ToList();
}
