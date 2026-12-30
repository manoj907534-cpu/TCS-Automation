using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;
using Tcs.Core.StateMachine;
using Tcs.Data.Models;
using Tcs.Data.Repositories;

namespace Tcs.Data.Sqlite;

/// <summary>
/// SQLite + Dapper implementation of <see cref="IExecutionStore"/>.
/// Wraps multi-row state transitions in explicit transactions and uses atomic CAS updates.
/// </summary>
public sealed class SqliteExecutionStore : IExecutionStore
{
    private readonly SqliteDatabase _database;

    public SqliteExecutionStore(SqliteDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void CreateDraftRun(TestRunPreparationData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        using var uow = new SqliteUnitOfWork(_database);
        var repo = new TestRunRepository(uow.Connection);
        repo.InsertTestRun(new TestRunRecord
        {
            Id = data.TestRunId,
            ProjectId = data.ProjectId,
            ParentTestRunId = data.ParentTestRunId,
            RunName = data.RunName,
            RunNumber = data.RunNumber,
            Status = ToSql(TestRunStatus.Draft),
            Outcome = null,
            AdapterType = ToSql(data.AdapterType),
            FailureContinuationPolicy = ToSql(data.FailureContinuationPolicy),
            CreatedBy = data.CreatedBy
        });
    }

    public bool TryTransitionTestRunStatus(
        string testRunId,
        TestRunStatus expectedStatus,
        TestRunStatus newStatus,
        TestRunOutcome? outcome = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null,
        DateTimeOffset? pauseRequestedAt = null,
        DateTimeOffset? pauseEffectiveAt = null,
        bool clearPauseTimestamps = false)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var affected = uow.Connection.Execute(
            """
            UPDATE test_runs
            SET status = @NewStatus,
                outcome = COALESCE(@Outcome, outcome),
                started_at = COALESCE(@StartedAt, started_at),
                completed_at = COALESCE(@CompletedAt, completed_at),
                pause_requested_at = CASE WHEN @ClearPause = 1 THEN NULL ELSE COALESCE(@PauseRequestedAt, pause_requested_at) END,
                pause_effective_at = CASE WHEN @ClearPause = 1 THEN NULL ELSE COALESCE(@PauseEffectiveAt, pause_effective_at) END
            WHERE id = @Id
              AND status = @ExpectedStatus;
            """,
            new
            {
                Id = testRunId,
                ExpectedStatus = ToSql(expectedStatus),
                NewStatus = ToSql(newStatus),
                Outcome = outcome.HasValue ? ToSql(outcome.Value) : null,
                StartedAt = FormatTimestamp(startedAt),
                CompletedAt = FormatTimestamp(completedAt),
                PauseRequestedAt = FormatTimestamp(pauseRequestedAt),
                PauseEffectiveAt = FormatTimestamp(pauseEffectiveAt),
                ClearPause = clearPauseTimestamps ? 1 : 0
            });

        return affected == 1;
    }

    public void RecordValidation(TestRunValidation validation)
    {
        ArgumentNullException.ThrowIfNull(validation);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO test_run_validations (
                id, test_run_id, validated_at, validator_version, result, findings, superseded)
            VALUES (
                @Id, @TestRunId, @ValidatedAt, @ValidatorVersion, @Result, @Findings, @Superseded);
            """,
            new
            {
                validation.Id,
                validation.TestRunId,
                ValidatedAt = FormatTimestamp(validation.ValidatedAt),
                validation.ValidatorVersion,
                Result = ToSql(validation.Result),
                validation.Findings,
                Superseded = validation.Superseded ? 1 : 0
            });
    }

    public void InvalidateReadyRun(string testRunId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var updated = uow.Connection.Execute(
            """
            UPDATE test_runs
            SET status = 'DRAFT'
            WHERE id = @TestRunId
              AND status = 'READY';
            """,
            new { TestRunId = testRunId },
            uow.Transaction);

        if (updated != 1)
        {
            throw new StateTransitionException(
                $"Test Run '{testRunId}' is not in READY state and cannot be invalidated back to DRAFT.",
                nameof(TestRun));
        }

        uow.Connection.Execute(
            """
            UPDATE test_run_validations
            SET superseded = 1
            WHERE test_run_id = @TestRunId
              AND superseded = 0;
            """,
            new { TestRunId = testRunId },
            uow.Transaction);

        uow.Commit();
    }

    public IReadOnlyList<PreparedAttemptData> FreezeSnapshotAndCreateAttempts(
        TestRunPreparationData data,
        DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(data);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var runs = new TestRunRepository(uow.Connection, uow.Transaction);
        var startedText = FormatTimestamp(startedAt)!;
        if (!runs.TryUpdateTestRunStatus(
                data.TestRunId,
                ToSql(TestRunStatus.Ready),
                ToSql(TestRunStatus.Running),
                startedAt: startedText))
        {
            throw new StateTransitionException(
                $"Test Run '{data.TestRunId}' must be in READY state before freezing snapshot and starting.",
                nameof(TestRun));
        }

        var snapshotId = Guid.NewGuid().ToString("N");
        var snap = data.ConfigurationSnapshot;

        uow.Connection.Execute(
            """
            INSERT INTO test_run_configuration_snapshots (
                id, test_run_id, source_test_configuration_id,
                source_application_version_id, source_target_id,
                application_name, application_version, target_snapshot,
                adapter_type, adapter_version, environment_snapshot, created_at)
            VALUES (
                @Id, @TestRunId, @SourceTestConfigurationId,
                @SourceApplicationVersionId, @SourceTargetId,
                @ApplicationName, @ApplicationVersion, @TargetSnapshot,
                @AdapterType, @AdapterVersion, @EnvironmentSnapshot, @CreatedAt);
            """,
            new
            {
                Id = snapshotId,
                data.TestRunId,
                snap.SourceTestConfigurationId,
                snap.SourceApplicationVersionId,
                snap.SourceTargetId,
                snap.ApplicationName,
                snap.ApplicationVersion,
                TargetSnapshot = snap.TargetSnapshotJson,
                AdapterType = ToSql(snap.AdapterType),
                snap.AdapterVersion,
                EnvironmentSnapshot = snap.EnvironmentSnapshotJson,
                CreatedAt = startedText
            },
            uow.Transaction);

        foreach (var module in snap.Modules)
        {
            uow.Connection.Execute(
                """
                INSERT INTO test_run_module_snapshots (
                    id, snapshot_id, module_id, module_name, module_version, role)
                VALUES (
                    @Id, @SnapshotId, @ModuleId, @ModuleName, @ModuleVersion, @Role);
                """,
                new
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SnapshotId = snapshotId,
                    module.ModuleId,
                    module.ModuleName,
                    module.ModuleVersion,
                    module.Role
                },
                uow.Transaction);
        }

        var preparedAttempts = new List<PreparedAttemptData>();

        foreach (var atc in data.AtcSelections)
        {
            var testRunAtcId = Guid.NewGuid().ToString("N");
            uow.Connection.Execute(
                """
                INSERT INTO test_run_atcs (id, test_run_id, atc_revision_id, sequence_no, selection_status)
                VALUES (@Id, @TestRunId, @AtcRevisionId, @SequenceNo, 'SELECTED');
                """,
                new
                {
                    Id = testRunAtcId,
                    data.TestRunId,
                    atc.AtcRevisionId,
                    atc.SequenceNo
                },
                uow.Transaction);

            var datasets = atc.Datasets.Count > 0
                ? atc.Datasets
                : [new ExecutionDatasetSelection(null, IsDefaultPlaceholder: true, DatasetSnapshotJson: null, SequenceNo: 1)];

            foreach (var dataset in datasets)
            {
                var testRunDatasetId = Guid.NewGuid().ToString("N");
                var snapshotHash = dataset.IsDefaultPlaceholder || dataset.DatasetSnapshotJson is null
                    ? null
                    : ComputeSha256Hex(dataset.DatasetSnapshotJson);

                uow.Connection.Execute(
                    """
                    INSERT INTO test_run_datasets (
                        id, test_run_atc_id, dataset_id, is_default_placeholder,
                        dataset_snapshot, dataset_snapshot_hash, sequence_no, selection_status)
                    VALUES (
                        @Id, @TestRunAtcId, @DatasetId, @IsDefaultPlaceholder,
                        @DatasetSnapshot, @DatasetSnapshotHash, @SequenceNo, 'SELECTED');
                    """,
                    new
                    {
                        Id = testRunDatasetId,
                        TestRunAtcId = testRunAtcId,
                        DatasetId = dataset.IsDefaultPlaceholder ? null : dataset.DatasetId,
                        IsDefaultPlaceholder = dataset.IsDefaultPlaceholder ? 1 : 0,
                        DatasetSnapshot = dataset.IsDefaultPlaceholder ? null : dataset.DatasetSnapshotJson,
                        DatasetSnapshotHash = snapshotHash,
                        dataset.SequenceNo
                    },
                    uow.Transaction);

                var attemptId = Guid.NewGuid().ToString("N");
                runs.InsertAttempt(new ExecutionAttemptRecord
                {
                    Id = attemptId,
                    TestRunDatasetId = testRunDatasetId,
                    AttemptNumber = 1,
                    Status = ToSql(ExecutionAttemptStatus.NotExecuted)
                });

                preparedAttempts.Add(new PreparedAttemptData(attemptId, testRunDatasetId, 1, atc, dataset));
            }
        }

        uow.Commit();
        return preparedAttempts;
    }

    public void RecordMappingResolution(TestRunMappingResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO test_run_mapping_resolutions (
                id, test_run_id, mapping_id, mapping_revision_id,
                resolved_confidence, resolved_by, resolved_at, resolution_reason)
            VALUES (
                @Id, @TestRunId, @MappingId, @MappingRevisionId,
                @ResolvedConfidence, @ResolvedBy, @ResolvedAt, @ResolutionReason);
            """,
            new
            {
                resolution.Id,
                resolution.TestRunId,
                resolution.MappingId,
                resolution.MappingRevisionId,
                ResolvedConfidence = ToSql(resolution.ResolvedConfidence),
                resolution.ResolvedBy,
                ResolvedAt = FormatTimestamp(resolution.ResolvedAt),
                resolution.ResolutionReason
            });
    }

    public bool TryStartAttempt(
        string attemptId,
        ExecutionMode executionMode,
        string executedBy,
        DateTimeOffset startedAt)
    {
        using var uow = new SqliteUnitOfWork(_database);
        return uow.Connection.Execute(
            """
            UPDATE execution_attempts
            SET status = 'EXECUTING',
                execution_mode = @ExecutionMode,
                executed_by = @ExecutedBy,
                started_at = @StartedAt
            WHERE id = @Id
              AND status = 'NOT_EXECUTED';
            """,
            new
            {
                Id = attemptId,
                ExecutionMode = ToSql(executionMode),
                ExecutedBy = executedBy,
                StartedAt = FormatTimestamp(startedAt)
            }) == 1;
    }

    public void RecordPreExecutionBlocked(
        string attemptId,
        AttemptFailurePersistence failure,
        DateTimeOffset completedAt)
    {
        ArgumentNullException.ThrowIfNull(failure);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var runs = new TestRunRepository(uow.Connection, uow.Transaction);
        // Trigger 2 requires the MAPPING_EXCEPTION failure row to exist BEFORE transitioning to BLOCKED.
        runs.InsertFailure(new FailureRecord
        {
            Id = failure.FailureId,
            AttemptId = attemptId,
            StepResultId = null,
            Category = ToSql(failure.Category),
            Code = failure.Code,
            Message = failure.Message,
            TechnicalDetails = failure.TechnicalDetails
        });

        var transitioned = runs.TryUpdateAttemptStatus(
            attemptId,
            ToSql(ExecutionAttemptStatus.NotExecuted),
            ToSql(ExecutionAttemptStatus.Blocked),
            completedAt: FormatTimestamp(completedAt),
            failureSummary: failure.Message);

        if (!transitioned)
        {
            throw new StateTransitionException(
                $"Failed to transition Attempt '{attemptId}' from NOT_EXECUTED to pre-execution BLOCKED.",
                nameof(ExecutionAttempt));
        }

        uow.Commit();
    }

    public void RecordStepOutcome(
        AttemptStepPersistence step,
        AttemptFailurePersistence? failure)
    {
        ArgumentNullException.ThrowIfNull(step);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var runs = new TestRunRepository(uow.Connection, uow.Transaction);
        runs.InsertStepResult(new StepResultRecord
        {
            Id = step.StepResultId,
            AttemptId = step.AttemptId,
            StepSequence = step.StepSequence,
            ActionType = step.ActionType,
            TargetReference = step.TargetReference,
            MappingRevisionId = step.MappingRevisionId,
            ResolvedConfidence = step.ResolvedConfidence.HasValue ? ToSql(step.ResolvedConfidence.Value) : null,
            ExpectedResult = step.ExpectedResult,
            ActualResult = step.ActualResult,
            ResultState = ToSql(step.ResultState),
            StartedAt = FormatTimestamp(step.StartedAt),
            CompletedAt = FormatTimestamp(step.CompletedAt),
            ErrorCode = step.ErrorCode,
            ErrorMessage = step.ErrorMessage
        });

        if (failure is not null)
        {
            runs.InsertFailure(new FailureRecord
            {
                Id = failure.FailureId,
                AttemptId = null,
                StepResultId = step.StepResultId,
                Category = ToSql(failure.Category),
                Code = failure.Code,
                Message = failure.Message,
                TechnicalDetails = failure.TechnicalDetails
            });
        }

        uow.Commit();
    }

    public bool TryFinalizeAttempt(
        string attemptId,
        ExecutionAttemptStatus expectedStatus,
        ExecutionAttemptStatus terminalStatus,
        DateTimeOffset completedAt,
        string? failureSummary,
        IReadOnlyList<AttemptStepPersistence> remainingUnstartedSteps)
    {
        ArgumentNullException.ThrowIfNull(remainingUnstartedSteps);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var runs = new TestRunRepository(uow.Connection, uow.Transaction);
        foreach (var step in remainingUnstartedSteps)
        {
            runs.InsertStepResult(new StepResultRecord
            {
                Id = step.StepResultId,
                AttemptId = step.AttemptId,
                StepSequence = step.StepSequence,
                ActionType = step.ActionType,
                TargetReference = step.TargetReference,
                MappingRevisionId = null,
                ResolvedConfidence = null,
                ExpectedResult = step.ExpectedResult,
                ActualResult = null,
                ResultState = ToSql(StepResultState.NotExecuted),
                StartedAt = null,
                CompletedAt = null,
                ErrorCode = null,
                ErrorMessage = null
            });
        }

        var updated = runs.TryUpdateAttemptStatus(
            attemptId,
            ToSql(expectedStatus),
            ToSql(terminalStatus),
            completedAt: FormatTimestamp(completedAt),
            failureSummary: failureSummary);

        if (updated)
        {
            uow.Commit();
        }
        else
        {
            uow.Rollback();
        }

        return updated;
    }

    public bool InterruptRun(
        string testRunId,
        TestRunStatus expectedRunStatus,
        TestRunOutcome outcome,
        DateTimeOffset completedAt,
        string? activeAttemptId,
        string? failureSummary,
        IReadOnlyList<AttemptStepPersistence> remainingUnstartedSteps)
    {
        ArgumentNullException.ThrowIfNull(remainingUnstartedSteps);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var runs = new TestRunRepository(uow.Connection, uow.Transaction);
        var completedText = FormatTimestamp(completedAt)!;

        // Per State Machine I-12, PAUSED has zero EXECUTING Attempts, so only finalize
        // an active Attempt when interrupting from RUNNING.
        if (expectedRunStatus == TestRunStatus.Running && !string.IsNullOrEmpty(activeAttemptId))
        {
            foreach (var step in remainingUnstartedSteps)
            {
                runs.InsertStepResult(new StepResultRecord
                {
                    Id = step.StepResultId,
                    AttemptId = step.AttemptId,
                    StepSequence = step.StepSequence,
                    ActionType = step.ActionType,
                    TargetReference = step.TargetReference,
                    MappingRevisionId = null,
                    ResolvedConfidence = null,
                    ExpectedResult = step.ExpectedResult,
                    ActualResult = null,
                    ResultState = ToSql(StepResultState.NotExecuted),
                    StartedAt = null,
                    CompletedAt = null,
                    ErrorCode = null,
                    ErrorMessage = null
                });
            }

            runs.TryUpdateAttemptStatus(
                activeAttemptId,
                ToSql(ExecutionAttemptStatus.Executing),
                ToSql(ExecutionAttemptStatus.Interrupted),
                completedAt: completedText,
                failureSummary: failureSummary);
        }

        var updated = uow.Connection.Execute(
            """
            UPDATE test_runs
            SET status = 'INTERRUPTED',
                outcome = @Outcome,
                completed_at = @CompletedAt,
                pause_requested_at = NULL,
                pause_effective_at = NULL
            WHERE id = @Id
              AND status = @ExpectedStatus;
            """,
            new
            {
                Id = testRunId,
                ExpectedStatus = ToSql(expectedRunStatus),
                Outcome = ToSql(outcome),
                CompletedAt = completedText
            },
            uow.Transaction) == 1;

        if (updated)
        {
            uow.Commit();
        }
        else
        {
            uow.Rollback();
        }

        return updated;
    }

    public string CreateNextAttemptForDataset(string testRunDatasetId, int attemptNumber)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var attemptId = Guid.NewGuid().ToString("N");
        new TestRunRepository(uow.Connection).InsertAttempt(new ExecutionAttemptRecord
        {
            Id = attemptId,
            TestRunDatasetId = testRunDatasetId,
            AttemptNumber = attemptNumber,
            Status = ToSql(ExecutionAttemptStatus.NotExecuted)
        });
        return attemptId;
    }

    public int GetNextAttemptNumber(string testRunDatasetId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        return uow.Connection.QuerySingle<int>(
            """
            SELECT COALESCE(MAX(attempt_number), 0) + 1
            FROM execution_attempts
            WHERE test_run_dataset_id = @TestRunDatasetId;
            """,
            new { TestRunDatasetId = testRunDatasetId });
    }

    private static string ComputeSha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string? FormatTimestamp(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("O");

    private static string ToSql(AdapterType value) => value switch
    {
        AdapterType.Windows => "WINDOWS",
        AdapterType.EmbeddedLinuxQt => "EMBEDDED_LINUX_QT",
        AdapterType.Web => "WEB",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(FailureContinuationPolicy value) => value switch
    {
        FailureContinuationPolicy.Continue => "CONTINUE",
        FailureContinuationPolicy.Stop => "STOP",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(TestRunStatus value) => value switch
    {
        TestRunStatus.Draft => "DRAFT",
        TestRunStatus.ReadyForValidation => "READY_FOR_VALIDATION",
        TestRunStatus.ValidationFailed => "VALIDATION_FAILED",
        TestRunStatus.Ready => "READY",
        TestRunStatus.Running => "RUNNING",
        TestRunStatus.Paused => "PAUSED",
        TestRunStatus.Completed => "COMPLETED",
        TestRunStatus.Stopped => "STOPPED",
        TestRunStatus.Interrupted => "INTERRUPTED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(TestRunOutcome value) => value switch
    {
        TestRunOutcome.Pass => "PASS",
        TestRunOutcome.Fail => "FAIL",
        TestRunOutcome.Blocked => "BLOCKED",
        TestRunOutcome.Partial => "PARTIAL",
        TestRunOutcome.NotEvaluated => "NOT_EVALUATED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(ExecutionAttemptStatus value) => value switch
    {
        ExecutionAttemptStatus.NotExecuted => "NOT_EXECUTED",
        ExecutionAttemptStatus.Executing => "EXECUTING",
        ExecutionAttemptStatus.Pass => "PASS",
        ExecutionAttemptStatus.Fail => "FAIL",
        ExecutionAttemptStatus.Blocked => "BLOCKED",
        ExecutionAttemptStatus.Stopped => "STOPPED",
        ExecutionAttemptStatus.Interrupted => "INTERRUPTED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(StepResultState value) => value switch
    {
        StepResultState.NotExecuted => "NOT_EXECUTED",
        StepResultState.Pass => "PASS",
        StepResultState.Fail => "FAIL",
        StepResultState.Blocked => "BLOCKED",
        StepResultState.Stopped => "STOPPED",
        StepResultState.Interrupted => "INTERRUPTED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(FailureCategory value) => value switch
    {
        FailureCategory.TestFailure => "TEST_FAILURE",
        FailureCategory.AutomationFailure => "AUTOMATION_FAILURE",
        FailureCategory.MappingException => "MAPPING_EXCEPTION",
        FailureCategory.CommunicationFailure => "COMMUNICATION_FAILURE",
        FailureCategory.ConfigurationFailure => "CONFIGURATION_FAILURE",
        FailureCategory.EnvironmentFailure => "ENVIRONMENT_FAILURE",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(ExecutionMode value) => value switch
    {
        ExecutionMode.Automatic => "AUTOMATIC",
        ExecutionMode.Manual => "MANUAL",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(MappingConfidenceState value) => value switch
    {
        MappingConfidenceState.Strong => "STRONG",
        MappingConfidenceState.ManualConfirmed => "MANUAL_CONFIRMED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Only STRONG or MANUAL_CONFIRMED may be recorded on step_results.")
    };

    private static string ToSql(RunMappingResolutionDecision value) => value switch
    {
        RunMappingResolutionDecision.ManualConfirmed => "MANUAL_CONFIRMED",
        RunMappingResolutionDecision.Rejected => "REJECTED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    private static string ToSql(ValidationResult value) => value switch
    {
        ValidationResult.Passed => "PASSED",
        ValidationResult.Failed => "FAILED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };
}
