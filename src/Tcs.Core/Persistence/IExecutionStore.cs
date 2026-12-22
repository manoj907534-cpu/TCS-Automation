using System;
using System.Collections.Generic;
using Tcs.Core.Domain;

namespace Tcs.Core.Persistence;

public sealed record ExecutionStepDefinition(
    int StepSequence,
    string ActionType,
    string? TargetReference,
    IReadOnlyDictionary<string, string>? Parameters,
    string? ExpectedResult,
    int? TimeoutMs);

public sealed record ExecutionDatasetSelection(
    string? DatasetId,
    bool IsDefaultPlaceholder,
    string? DatasetSnapshotJson,
    int SequenceNo);

public sealed record ExecutionAtcSelection(
    string AtcRevisionId,
    string AtcKey,
    int SequenceNo,
    IReadOnlyList<ExecutionDatasetSelection> Datasets,
    IReadOnlyList<ExecutionStepDefinition> Steps);

public sealed record ModuleSnapshotData(
    string? ModuleId,
    string ModuleName,
    string ModuleVersion,
    string? Role);

public sealed record ConfigurationSnapshotData(
    string? SourceTestConfigurationId,
    string? SourceApplicationVersionId,
    string? SourceTargetId,
    string ApplicationName,
    string ApplicationVersion,
    string TargetSnapshotJson,
    AdapterType AdapterType,
    string? AdapterVersion,
    string? EnvironmentSnapshotJson,
    IReadOnlyList<ModuleSnapshotData> Modules);

public sealed record TestRunPreparationData(
    string TestRunId,
    string ProjectId,
    string RunName,
    int RunNumber,
    AdapterType AdapterType,
    FailureContinuationPolicy FailureContinuationPolicy,
    string CreatedBy,
    ConfigurationSnapshotData ConfigurationSnapshot,
    IReadOnlyList<ExecutionAtcSelection> AtcSelections,
    string? ParentTestRunId = null);

public sealed record PreparedAttemptData(
    string AttemptId,
    string TestRunDatasetId,
    int AttemptNumber,
    ExecutionAtcSelection Atc,
    ExecutionDatasetSelection Dataset);

public sealed record ResolvedStepMapping(
    string MappingId,
    string MappingRevisionId,
    string TargetLocator,
    string IdentificationMethod,
    MappingConfidenceState ConfidenceState,
    string? CandidateDetails = null);

public sealed record AttemptStepPersistence(
    string StepResultId,
    string AttemptId,
    int StepSequence,
    string ActionType,
    string? TargetReference,
    string? MappingRevisionId,
    MappingConfidenceState? ResolvedConfidence,
    string? ExpectedResult,
    string? ActualResult,
    StepResultState ResultState,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record AttemptFailurePersistence(
    string FailureId,
    string? AttemptId,
    string? StepResultId,
    FailureCategory Category,
    string? Code,
    string Message,
    string? TechnicalDetails = null);

/// <summary>
/// Technology-independent persistence port used by the M4 execution engine.
/// Implemented by <c>Tcs.Data</c> over SQLite + Dapper without leaking DB types into Core/Application.
/// </summary>
public interface IExecutionStore
{
    void CreateDraftRun(TestRunPreparationData data);

    bool TryTransitionTestRunStatus(
        string testRunId,
        TestRunStatus expectedStatus,
        TestRunStatus newStatus,
        TestRunOutcome? outcome = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null,
        DateTimeOffset? pauseRequestedAt = null,
        DateTimeOffset? pauseEffectiveAt = null,
        bool clearPauseTimestamps = false);

    void RecordValidation(TestRunValidation validation);

    void InvalidateReadyRun(string testRunId);

    IReadOnlyList<PreparedAttemptData> FreezeSnapshotAndCreateAttempts(
        TestRunPreparationData data,
        DateTimeOffset startedAt);

    void RecordMappingResolution(TestRunMappingResolution resolution);

    bool TryStartAttempt(
        string attemptId,
        ExecutionMode executionMode,
        string executedBy,
        DateTimeOffset startedAt);

    void RecordPreExecutionBlocked(
        string attemptId,
        AttemptFailurePersistence failure,
        DateTimeOffset completedAt);

    void RecordStepOutcome(
        AttemptStepPersistence step,
        AttemptFailurePersistence? failure);

    bool TryFinalizeAttempt(
        string attemptId,
        ExecutionAttemptStatus expectedStatus,
        ExecutionAttemptStatus terminalStatus,
        DateTimeOffset completedAt,
        string? failureSummary,
        IReadOnlyList<AttemptStepPersistence> remainingUnstartedSteps);

    /// <summary>
    /// Atomically finalizes an active EXECUTING Attempt (if any), persists remaining
    /// unstarted steps as NOT_EXECUTED, and transitions the Test Run from RUNNING or PAUSED
    /// to INTERRUPTED with its frozen outcome (State Machine Sec 3.1 / I-11 / I-12).
    /// </summary>
    bool InterruptRun(
        string testRunId,
        TestRunStatus expectedRunStatus,
        TestRunOutcome outcome,
        DateTimeOffset completedAt,
        string? activeAttemptId,
        string? failureSummary,
        IReadOnlyList<AttemptStepPersistence> remainingUnstartedSteps);

    string CreateNextAttemptForDataset(
        string testRunDatasetId,
        int attemptNumber);

    int GetNextAttemptNumber(string testRunDatasetId);
}
