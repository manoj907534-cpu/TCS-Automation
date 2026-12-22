using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using Tcs.Data.Models;

namespace Tcs.Data.Repositories;

public sealed class TestRunRepository
{
    private const string TestRunColumns = """
        id AS Id,
        project_id AS ProjectId,
        parent_test_run_id AS ParentTestRunId,
        run_name AS RunName,
        run_number AS RunNumber,
        status AS Status,
        outcome AS Outcome,
        adapter_type AS AdapterType,
        failure_continuation_policy AS FailureContinuationPolicy,
        created_by AS CreatedBy,
        started_at AS StartedAt,
        completed_at AS CompletedAt,
        pause_requested_at AS PauseRequestedAt,
        pause_effective_at AS PauseEffectiveAt,
        archived_at AS ArchivedAt,
        created_at AS CreatedAt
        """;

    private const string AttemptColumns = """
        id AS Id,
        test_run_dataset_id AS TestRunDatasetId,
        attempt_number AS AttemptNumber,
        status AS Status,
        started_at AS StartedAt,
        completed_at AS CompletedAt,
        executed_by AS ExecutedBy,
        execution_mode AS ExecutionMode,
        failure_summary AS FailureSummary
        """;

    private const string StepResultColumns = """
        id AS Id,
        attempt_id AS AttemptId,
        step_sequence AS StepSequence,
        action_type AS ActionType,
        target_reference AS TargetReference,
        mapping_revision_id AS MappingRevisionId,
        resolved_confidence AS ResolvedConfidence,
        expected_result AS ExpectedResult,
        actual_result AS ActualResult,
        result_state AS ResultState,
        started_at AS StartedAt,
        completed_at AS CompletedAt,
        error_code AS ErrorCode,
        error_message AS ErrorMessage
        """;

    private const string FailureColumns = """
        id AS Id,
        attempt_id AS AttemptId,
        step_result_id AS StepResultId,
        category AS Category,
        code AS Code,
        message AS Message,
        technical_details AS TechnicalDetails,
        external_defect_ref AS ExternalDefectRef,
        resolved AS Resolved,
        resolution_notes AS ResolutionNotes
        """;

    private readonly IDbConnection _connection;
    private readonly IDbTransaction? _transaction;

    public TestRunRepository(IDbConnection connection, IDbTransaction? transaction = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _transaction = transaction;
    }

    public void InsertTestRun(TestRunRecord testRun)
    {
        ArgumentNullException.ThrowIfNull(testRun);

        _connection.Execute(
            """
            INSERT INTO test_runs (
                id, project_id, parent_test_run_id, run_name, run_number,
                status, outcome, adapter_type, failure_continuation_policy,
                created_by, started_at, completed_at,
                pause_requested_at, pause_effective_at, archived_at)
            VALUES (
                @Id, @ProjectId, @ParentTestRunId, @RunName, @RunNumber,
                @Status, @Outcome, @AdapterType, @FailureContinuationPolicy,
                @CreatedBy, @StartedAt, @CompletedAt,
                @PauseRequestedAt, @PauseEffectiveAt, @ArchivedAt);
            """,
            testRun,
            _transaction);
    }

    public TestRunRecord? GetTestRunById(string id) =>
        _connection.QuerySingleOrDefault<TestRunRecord>(
            $"SELECT {TestRunColumns} FROM test_runs WHERE id = @Id;",
            new { Id = id },
            _transaction);

    public IReadOnlyList<TestRunRecord> ListTestRunsByProject(string projectId) =>
        _connection.Query<TestRunRecord>(
            $"SELECT {TestRunColumns} FROM test_runs WHERE project_id = @ProjectId ORDER BY run_number DESC;",
            new { ProjectId = projectId },
            _transaction).ToList();

    /// <summary>
    /// Atomic compare-and-swap status update (State Machine Sec 12).
    /// Returns false if the row no longer matches <paramref name="expectedStatus"/>.
    /// </summary>
    public bool TryUpdateTestRunStatus(
        string id,
        string expectedStatus,
        string newStatus,
        string? outcome = null,
        string? startedAt = null,
        string? completedAt = null) =>
        _connection.Execute(
            """
            UPDATE test_runs
            SET status = @NewStatus,
                outcome = COALESCE(@Outcome, outcome),
                started_at = COALESCE(@StartedAt, started_at),
                completed_at = COALESCE(@CompletedAt, completed_at)
            WHERE id = @Id
              AND status = @ExpectedStatus;
            """,
            new
            {
                Id = id,
                ExpectedStatus = expectedStatus,
                NewStatus = newStatus,
                Outcome = outcome,
                StartedAt = startedAt,
                CompletedAt = completedAt
            },
            _transaction) == 1;

    public void InsertAttempt(ExecutionAttemptRecord attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        _connection.Execute(
            """
            INSERT INTO execution_attempts (
                id, test_run_dataset_id, attempt_number, status,
                started_at, completed_at, executed_by, execution_mode, failure_summary)
            VALUES (
                @Id, @TestRunDatasetId, @AttemptNumber, @Status,
                @StartedAt, @CompletedAt, @ExecutedBy, @ExecutionMode, @FailureSummary);
            """,
            attempt,
            _transaction);
    }

    public ExecutionAttemptRecord? GetAttemptById(string id) =>
        _connection.QuerySingleOrDefault<ExecutionAttemptRecord>(
            $"SELECT {AttemptColumns} FROM execution_attempts WHERE id = @Id;",
            new { Id = id },
            _transaction);

    public IReadOnlyList<ExecutionAttemptRecord> ListAttemptsByTestRun(string testRunId) =>
        _connection.Query<ExecutionAttemptRecord>(
            $"""
            SELECT a.id AS Id,
                   a.test_run_dataset_id AS TestRunDatasetId,
                   a.attempt_number AS AttemptNumber,
                   a.status AS Status,
                   a.started_at AS StartedAt,
                   a.completed_at AS CompletedAt,
                   a.executed_by AS ExecutedBy,
                   a.execution_mode AS ExecutionMode,
                   a.failure_summary AS FailureSummary
            FROM execution_attempts a
            JOIN test_run_datasets d ON d.id = a.test_run_dataset_id
            JOIN test_run_atcs t ON t.id = d.test_run_atc_id
            WHERE t.test_run_id = @TestRunId
            ORDER BY t.sequence_no ASC, d.sequence_no ASC, a.attempt_number ASC;
            """,
            new { TestRunId = testRunId },
            _transaction).ToList();

    /// <summary>
    /// Atomic compare-and-swap status update for an execution attempt (State Machine Sec 12).
    /// Returns false if the row no longer matches <paramref name="expectedStatus"/>.
    /// </summary>
    public bool TryUpdateAttemptStatus(
        string id,
        string expectedStatus,
        string newStatus,
        string? startedAt = null,
        string? completedAt = null,
        string? failureSummary = null) =>
        _connection.Execute(
            """
            UPDATE execution_attempts
            SET status = @NewStatus,
                started_at = COALESCE(@StartedAt, started_at),
                completed_at = COALESCE(@CompletedAt, completed_at),
                failure_summary = COALESCE(@FailureSummary, failure_summary)
            WHERE id = @Id
              AND status = @ExpectedStatus;
            """,
            new
            {
                Id = id,
                ExpectedStatus = expectedStatus,
                NewStatus = newStatus,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                FailureSummary = failureSummary
            },
            _transaction) == 1;

    public void InsertStepResult(StepResultRecord stepResult)
    {
        ArgumentNullException.ThrowIfNull(stepResult);

        _connection.Execute(
            """
            INSERT INTO step_results (
                id, attempt_id, step_sequence, action_type, target_reference,
                mapping_revision_id, resolved_confidence, expected_result, actual_result,
                result_state, started_at, completed_at, error_code, error_message)
            VALUES (
                @Id, @AttemptId, @StepSequence, @ActionType, @TargetReference,
                @MappingRevisionId, @ResolvedConfidence, @ExpectedResult, @ActualResult,
                @ResultState, @StartedAt, @CompletedAt, @ErrorCode, @ErrorMessage);
            """,
            stepResult,
            _transaction);
    }

    public IReadOnlyList<StepResultRecord> ListStepResultsByAttempt(string attemptId) =>
        _connection.Query<StepResultRecord>(
            $"SELECT {StepResultColumns} FROM step_results WHERE attempt_id = @AttemptId ORDER BY step_sequence ASC;",
            new { AttemptId = attemptId },
            _transaction).ToList();

    public void InsertFailure(FailureRecord failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        _connection.Execute(
            """
            INSERT INTO failures (
                id, attempt_id, step_result_id, category, code,
                message, technical_details, external_defect_ref, resolved, resolution_notes)
            VALUES (
                @Id, @AttemptId, @StepResultId, @Category, @Code,
                @Message, @TechnicalDetails, @ExternalDefectRef, @Resolved, @ResolutionNotes);
            """,
            new
            {
                failure.Id,
                failure.AttemptId,
                failure.StepResultId,
                failure.Category,
                failure.Code,
                failure.Message,
                failure.TechnicalDetails,
                failure.ExternalDefectRef,
                Resolved = failure.Resolved ? 1 : 0,
                failure.ResolutionNotes
            },
            _transaction);
    }

    public IReadOnlyList<FailureRecord> ListFailuresByAttempt(string attemptId) =>
        _connection.Query<FailureRecord>(
            $"SELECT {FailureColumns} FROM failures WHERE attempt_id = @AttemptId;",
            new { AttemptId = attemptId },
            _transaction).ToList();

    public IReadOnlyList<FailureRecord> ListFailuresByStepResult(string stepResultId) =>
        _connection.Query<FailureRecord>(
            $"SELECT {FailureColumns} FROM failures WHERE step_result_id = @StepResultId;",
            new { StepResultId = stepResultId },
            _transaction).ToList();
}
