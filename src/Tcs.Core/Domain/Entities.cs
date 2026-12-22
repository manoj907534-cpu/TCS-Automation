using System;
using System.Collections.Generic;
using System.Linq;
using Tcs.Core.StateMachine;

namespace Tcs.Core.Domain;

public sealed record Project(
    string Id,
    string ProjectCode,
    string Name,
    string CreatedBy,
    ProjectStatus Status = ProjectStatus.Active,
    string? Description = null);

public sealed record TcsDocument(
    string Id,
    string ProjectId,
    string DocumentCode,
    string Name,
    string CreatedBy,
    TcsDocumentStatus Status = TcsDocumentStatus.Active,
    string? Description = null);

public sealed record TcsRevision(
    string Id,
    string TcsDocumentId,
    string TemplateRevisionId,
    string SourceFileName,
    string SourceFileHash,
    int RevisionNumber,
    string ImportedBy,
    DateTimeOffset ImportedAt,
    RevisionStatus Status = RevisionStatus.Active);

public sealed record AtcRevision(
    string Id,
    string TcsRevisionId,
    string AtcKey,
    int RevisionNumber,
    string Title,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? SourceTcsItemId = null,
    string? Objective = null,
    string? Preconditions = null,
    string? ExpectedResult = null,
    RevisionStatus Status = RevisionStatus.Active);

public sealed record MappingRevision(
    string Id,
    string MappingId,
    int RevisionNumber,
    string TargetLocator,
    string IdentificationMethod,
    MappingConfidenceState ConfidenceState,
    string? ApplicationVersionId = null,
    string? ValidationNotes = null,
    string? ValidatedBy = null,
    DateTimeOffset? ValidatedAt = null);

public sealed record TestRunMappingResolution(
    string Id,
    string TestRunId,
    string MappingId,
    string MappingRevisionId,
    RunMappingResolutionDecision ResolvedConfidence,
    string ResolvedBy,
    DateTimeOffset ResolvedAt,
    string? ResolutionReason = null);

public sealed class TestRunValidation
{
    public TestRunValidation(
        string id,
        string testRunId,
        DateTimeOffset validatedAt,
        string validatorVersion,
        ValidationResult result,
        string findings)
    {
        Id = id;
        TestRunId = testRunId;
        ValidatedAt = validatedAt;
        ValidatorVersion = validatorVersion;
        Result = result;
        Findings = findings;
    }

    public string Id { get; }
    public string TestRunId { get; }
    public DateTimeOffset ValidatedAt { get; }
    public string ValidatorVersion { get; }
    public ValidationResult Result { get; }
    public string Findings { get; }
    public bool Superseded { get; private set; }

    public void MarkSuperseded() => Superseded = true;
}

public sealed class StepResult
{
    public StepResult(
        string id,
        string attemptId,
        int stepSequence,
        string actionType,
        string? targetReference = null,
        string? expectedResult = null)
    {
        Id = id;
        AttemptId = attemptId;
        StepSequence = stepSequence;
        ActionType = actionType;
        TargetReference = targetReference;
        ExpectedResult = expectedResult;
        State = StepResultState.NotExecuted;
    }

    public string Id { get; }
    public string AttemptId { get; }
    public int StepSequence { get; }
    public string ActionType { get; }
    public string? TargetReference { get; }
    public string? MappingRevisionId { get; private set; }
    public MappingConfidenceState? ResolvedConfidence { get; private set; }
    public string? ExpectedResult { get; }
    public string? ActualResult { get; private set; }
    public StepResultState State { get; private set; }
    public bool IsFinalized { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public string? ErrorCode { get; private set; }
    public string? ErrorMessage { get; private set; }

    public void RecordOutcome(
        StepResultState state,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        string? actualResult = null,
        string? mappingRevisionId = null,
        MappingConfidenceState? resolvedConfidence = null,
        string? errorCode = null,
        string? errorMessage = null)
    {
        EnsureMutable();
        if (state == StepResultState.NotExecuted)
        {
            throw new StateTransitionException(
                "RecordOutcome requires an executed StepResultState.",
                nameof(StepResult));
        }

        State = state;
        StartedAt = startedAt;
        CompletedAt = completedAt;
        ActualResult = actualResult;
        MappingRevisionId = mappingRevisionId;
        ResolvedConfidence = resolvedConfidence;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        IsFinalized = true;
    }

    internal void MarkTerminalNotExecuted()
    {
        if (State == StepResultState.NotExecuted)
        {
            IsFinalized = true;
        }
    }

    internal void MarkTerminatedMidStep(StepResultState terminalState, DateTimeOffset completedAt)
    {
        if (terminalState is not (StepResultState.Stopped or StepResultState.Interrupted))
        {
            throw new ArgumentOutOfRangeException(nameof(terminalState));
        }

        EnsureMutable();
        State = terminalState;
        CompletedAt = completedAt;
        IsFinalized = true;
    }

    private void EnsureMutable()
    {
        if (IsFinalized)
        {
            throw new StateTransitionException(
                $"Step Result '{Id}' is already terminal ({State}) and cannot be modified.",
                nameof(StepResult),
                "I-01");
        }
    }
}

public sealed class ExecutionAttempt
{
    private readonly List<StepResult> _steps = [];

    public ExecutionAttempt(string id, string testRunDatasetId, int attemptNumber)
    {
        Id = id;
        TestRunDatasetId = testRunDatasetId;
        AttemptNumber = attemptNumber;
        Status = ExecutionAttemptStatus.NotExecuted;
    }

    public string Id { get; }
    public string TestRunDatasetId { get; }
    public int AttemptNumber { get; }
    public ExecutionAttemptStatus Status { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public FailureCategory? FailureCategory { get; private set; }
    public string? FailureSummary { get; private set; }
    public IReadOnlyList<StepResult> Steps => _steps;

    public void AddStep(StepResult step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (TestRunStateRules.IsTerminal(Status))
        {
            throw new StateTransitionException(
                $"Cannot add Step Result to terminal Attempt '{Id}' ({Status}).",
                nameof(ExecutionAttempt),
                "I-02");
        }

        _steps.Add(step);
    }

    public void Start(
        MappingConfidenceState canonicalState,
        RunMappingResolutionDecision? runScopedResolution,
        DateTimeOffset startedAt)
    {
        TestRunStateRules.EnsureCanTransition(Status, ExecutionAttemptStatus.Executing);

        var gate = TestRunStateRules.EvaluateMappingGate(canonicalState, runScopedResolution);
        if (gate != MappingGateAction.Proceed)
        {
            throw new StateTransitionException(
                $"Attempt '{Id}' cannot enter EXECUTING because mapping gate returned {gate}.",
                nameof(ExecutionAttempt),
                "I-03");
        }

        Status = ExecutionAttemptStatus.Executing;
        StartedAt = startedAt;
    }

    public void BlockPreExecution(DateTimeOffset completedAt, string reason)
    {
        TestRunStateRules.EnsureCanTransition(Status, ExecutionAttemptStatus.Blocked);

        if (_steps.Count > 0)
        {
            throw new StateTransitionException(
                $"Attempt '{Id}' cannot be pre-execution BLOCKED because Step Results already exist.",
                nameof(ExecutionAttempt),
                "I-03");
        }

        Status = ExecutionAttemptStatus.Blocked;
        CompletedAt = completedAt;
        FailureCategory = Domain.FailureCategory.MappingException;
        FailureSummary = reason;
    }

    public void CompleteFromSteps(DateTimeOffset completedAt, FailureCategory? failureCategory = null, string? failureSummary = null)
    {
        if (Status != ExecutionAttemptStatus.Executing)
        {
            throw new StateTransitionException(
                $"Cannot complete Attempt '{Id}' from steps while in state {Status}.",
                nameof(ExecutionAttempt),
                "I-03");
        }

        var aggregated = TestRunStateRules.AggregateAttemptStatus(
            enteredExecuting: true,
            _steps.Select(s => s.State).ToList());

        if (aggregated == ExecutionAttemptStatus.Fail && failureCategory != Domain.FailureCategory.TestFailure)
        {
            throw new StateTransitionException(
                "FAIL Attempt requires FailureCategory.TestFailure.",
                nameof(ExecutionAttempt),
                "I-04");
        }

        if (aggregated == ExecutionAttemptStatus.Blocked && failureCategory == Domain.FailureCategory.TestFailure)
        {
            throw new StateTransitionException(
                "BLOCKED Attempt must not use FailureCategory.TestFailure.",
                nameof(ExecutionAttempt),
                "I-05");
        }

        TestRunStateRules.EnsureCanTransition(Status, aggregated);
        Status = aggregated;
        CompletedAt = completedAt;
        FailureCategory = failureCategory;
        FailureSummary = failureSummary;
        FreezeRemainingSteps();
    }

    internal void StopMidExecution(DateTimeOffset completedAt, int? activeStepSequence = null)
    {
        TestRunStateRules.EnsureCanTransition(Status, ExecutionAttemptStatus.Stopped);
        TerminateMidExecution(ExecutionAttemptStatus.Stopped, StepResultState.Stopped, completedAt, activeStepSequence);
    }

    internal void InterruptMidExecution(DateTimeOffset completedAt, int? activeStepSequence = null)
    {
        TestRunStateRules.EnsureCanTransition(Status, ExecutionAttemptStatus.Interrupted);
        TerminateMidExecution(ExecutionAttemptStatus.Interrupted, StepResultState.Interrupted, completedAt, activeStepSequence);
    }

    private void TerminateMidExecution(
        ExecutionAttemptStatus attemptState,
        StepResultState stepState,
        DateTimeOffset completedAt,
        int? activeStepSequence)
    {
        if (activeStepSequence is not null)
        {
            var activeStep = _steps.SingleOrDefault(s => s.StepSequence == activeStepSequence.Value);
            if (activeStep is not null && activeStep.State == StepResultState.NotExecuted && !activeStep.IsFinalized)
            {
                activeStep.MarkTerminatedMidStep(stepState, completedAt);
            }
        }

        Status = attemptState;
        CompletedAt = completedAt;
        FreezeRemainingSteps();
    }

    private void FreezeRemainingSteps()
    {
        foreach (var step in _steps)
        {
            step.MarkTerminalNotExecuted();
        }
    }
}

public sealed class TestRun
{
    private readonly List<TestRunValidation> _validations = [];
    private readonly List<TestRunMappingResolution> _mappingResolutions = [];
    private readonly List<ExecutionAttempt> _attempts = [];

    public TestRun(
        string id,
        string projectId,
        string runName,
        int runNumber,
        AdapterType adapterType,
        string createdBy,
        FailureContinuationPolicy failureContinuationPolicy = FailureContinuationPolicy.Stop,
        string? parentTestRunId = null)
    {
        Id = id;
        ProjectId = projectId;
        RunName = runName;
        RunNumber = runNumber;
        AdapterType = adapterType;
        CreatedBy = createdBy;
        FailureContinuationPolicy = failureContinuationPolicy;
        ParentTestRunId = parentTestRunId;
        Status = TestRunStatus.Draft;
    }

    public string Id { get; }
    public string ProjectId { get; }
    public string? ParentTestRunId { get; }
    public string RunName { get; }
    public int RunNumber { get; }
    public AdapterType AdapterType { get; }
    public FailureContinuationPolicy FailureContinuationPolicy { get; }
    public string CreatedBy { get; }
    public TestRunStatus Status { get; private set; }
    public TestRunOutcome? Outcome { get; private set; }
    public bool SnapshotFrozen { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? PauseRequestedAt { get; private set; }
    public DateTimeOffset? PauseEffectiveAt { get; private set; }
    public bool IsPausePending => PauseRequestedAt is not null && Status == TestRunStatus.Running;
    public IReadOnlyList<TestRunValidation> Validations => _validations;
    public IReadOnlyList<TestRunMappingResolution> MappingResolutions => _mappingResolutions;
    public IReadOnlyList<ExecutionAttempt> Attempts => _attempts;

    public void AddAttempt(ExecutionAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (TestRunStateRules.IsTerminal(Status))
        {
            throw new StateTransitionException(
                $"Cannot add Attempt to terminal Test Run '{Id}' ({Status}).",
                nameof(TestRun),
                "I-06");
        }

        _attempts.Add(attempt);
    }

    public void RequestValidation()
    {
        if (_attempts.Count == 0)
        {
            throw new StateTransitionException(
                "Test Run must have at least one selected ATC/Attempt before validation.",
                nameof(TestRun));
        }

        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.ReadyForValidation);
        Status = TestRunStatus.ReadyForValidation;
    }

    public void RecordValidationResult(TestRunValidation validation)
    {
        ArgumentNullException.ThrowIfNull(validation);
        var targetStatus = validation.Result == ValidationResult.Passed
            ? TestRunStatus.Ready
            : TestRunStatus.ValidationFailed;

        TestRunStateRules.EnsureCanTransition(Status, targetStatus);
        _validations.Add(validation);
        Status = targetStatus;
    }

    public void MarkEditedAndInvalidateReady()
    {
        if (SnapshotFrozen)
        {
            throw new StateTransitionException(
                "Cannot edit a Test Run after its configuration snapshot is frozen.",
                nameof(TestRun),
                "I-09");
        }

        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.Draft);
        foreach (var validation in _validations.Where(v => !v.Superseded))
        {
            validation.MarkSuperseded();
        }

        Status = TestRunStatus.Draft;
    }

    public void Start(DateTimeOffset startedAt)
    {
        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.Running);
        Status = TestRunStatus.Running;
        SnapshotFrozen = true;
        StartedAt = startedAt;
    }

    public void RecordMappingResolution(TestRunMappingResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (Status != TestRunStatus.Running)
        {
            throw new StateTransitionException(
                $"Mapping resolutions can only be recorded while RUNNING (current: {Status}).",
                nameof(TestRun));
        }

        if (_mappingResolutions.Any(r => r.MappingRevisionId == resolution.MappingRevisionId))
        {
            throw new StateTransitionException(
                $"Mapping revision '{resolution.MappingRevisionId}' already has a resolution in Test Run '{Id}'.",
                nameof(TestRun));
        }

        _mappingResolutions.Add(resolution);
    }

    public void StartAttempt(
        string attemptId,
        MappingConfidenceState canonicalState,
        DateTimeOffset startedAt)
    {
        if (Status != TestRunStatus.Running)
        {
            throw new StateTransitionException(
                $"Cannot start an Attempt unless Test Run is RUNNING (current: {Status}).",
                nameof(TestRun),
                "I-11");
        }

        if (_attempts.Any(a => a.Status == ExecutionAttemptStatus.Executing))
        {
            throw new StateTransitionException(
                $"Test Run '{Id}' already has an EXECUTING Attempt.",
                nameof(TestRun),
                "I-07");
        }

        var attempt = GetRequiredAttempt(attemptId);
        attempt.Start(canonicalState, runScopedResolution: null, startedAt);
    }

    public void StartAttemptWithMapping(
        string attemptId,
        MappingRevision mappingRevision,
        DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(mappingRevision);
        if (Status != TestRunStatus.Running)
        {
            throw new StateTransitionException(
                $"Cannot start an Attempt unless Test Run is RUNNING (current: {Status}).",
                nameof(TestRun),
                "I-11");
        }

        if (_attempts.Any(a => a.Status == ExecutionAttemptStatus.Executing))
        {
            throw new StateTransitionException(
                $"Test Run '{Id}' already has an EXECUTING Attempt.",
                nameof(TestRun),
                "I-07");
        }

        var resolution = _mappingResolutions
            .SingleOrDefault(r => r.MappingRevisionId == mappingRevision.Id)
            ?.ResolvedConfidence;

        var attempt = GetRequiredAttempt(attemptId);
        attempt.Start(mappingRevision.ConfidenceState, resolution, startedAt);
    }

    public void RequestPause(DateTimeOffset requestedAt)
    {
        if (Status != TestRunStatus.Running)
        {
            throw new StateTransitionException(
                $"Cannot request Pause when Test Run is {Status}.",
                nameof(TestRun));
        }

        PauseRequestedAt = requestedAt;
    }

    public void CompletePause(DateTimeOffset effectiveAt)
    {
        if (_attempts.Any(a => a.Status == ExecutionAttemptStatus.Executing))
        {
            throw new StateTransitionException(
                "Cannot enter PAUSED while an Attempt is still EXECUTING.",
                nameof(TestRun),
                "I-12");
        }

        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.Paused);
        PauseEffectiveAt = effectiveAt;
        Status = TestRunStatus.Paused;
    }

    public void Resume()
    {
        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.Running);
        PauseRequestedAt = null;
        PauseEffectiveAt = null;
        Status = TestRunStatus.Running;
    }

    public void Complete(DateTimeOffset completedAt)
    {
        if (_attempts.Any(a => a.Status is ExecutionAttemptStatus.NotExecuted or ExecutionAttemptStatus.Executing))
        {
            throw new StateTransitionException(
                "Test Run cannot enter COMPLETED while any Attempt is NOT_EXECUTED or EXECUTING.",
                nameof(TestRun));
        }

        TransitionToTerminal(TestRunStatus.Completed, completedAt);
    }

    public void Stop(DateTimeOffset completedAt, int? activeStepSequence = null)
    {
        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.Stopped);

        // Stop always takes precedence over a pending Pause (State Machine Sec 3.2).
        PauseRequestedAt = null;
        PauseEffectiveAt = null;

        if (Status == TestRunStatus.Running)
        {
            var executing = _attempts.SingleOrDefault(a => a.Status == ExecutionAttemptStatus.Executing);
            executing?.StopMidExecution(completedAt, activeStepSequence);
        }

        TransitionToTerminal(TestRunStatus.Stopped, completedAt);
    }

    public void Interrupt(DateTimeOffset completedAt, int? activeStepSequence = null)
    {
        TestRunStateRules.EnsureCanTransition(Status, TestRunStatus.Interrupted);

        // Per State Machine I-12, PAUSED has zero EXECUTING Attempts, so PAUSED -> INTERRUPTED
        // must never mark any Attempt INTERRUPTED.
        if (Status == TestRunStatus.Running)
        {
            var executing = _attempts.SingleOrDefault(a => a.Status == ExecutionAttemptStatus.Executing);
            executing?.InterruptMidExecution(completedAt, activeStepSequence);
        }

        PauseRequestedAt = null;
        PauseEffectiveAt = null;
        TransitionToTerminal(TestRunStatus.Interrupted, completedAt);
    }

    public TestRun CreateRecoveryDraft(string newRunId, string newRunName, int newRunNumber, string createdBy)
    {
        if (Status != TestRunStatus.Interrupted)
        {
            throw new StateTransitionException(
                $"Recovery draft can only be created from an INTERRUPTED Test Run (current: {Status}).",
                nameof(TestRun));
        }

        var draft = new TestRun(
            newRunId,
            ProjectId,
            newRunName,
            newRunNumber,
            AdapterType,
            createdBy,
            FailureContinuationPolicy,
            parentTestRunId: Id);

        foreach (var candidate in TestRunStateRules.SelectAttemptsForInterruptionRecovery(_attempts))
        {
            draft.AddAttempt(new ExecutionAttempt(
                $"{newRunId}-{candidate.AttemptNumber}",
                candidate.TestRunDatasetId,
                candidate.AttemptNumber));
        }

        return draft;
    }

    private void TransitionToTerminal(TestRunStatus terminalStatus, DateTimeOffset completedAt)
    {
        if (Outcome is not null)
        {
            throw new StateTransitionException(
                $"Test Run '{Id}' already has frozen Outcome '{Outcome}'.",
                nameof(TestRun),
                "I-06");
        }

        TestRunStateRules.EnsureCanTransition(Status, terminalStatus);
        Status = terminalStatus;
        CompletedAt = completedAt;
        Outcome = TestRunStateRules.ComputeTestRunOutcome(
            terminalStatus,
            _attempts.Select(a => a.Status).ToList());
    }

    private ExecutionAttempt GetRequiredAttempt(string attemptId) =>
        _attempts.SingleOrDefault(a => a.Id == attemptId)
        ?? throw new InvalidOperationException($"Attempt '{attemptId}' does not belong to Test Run '{Id}'.");
}
