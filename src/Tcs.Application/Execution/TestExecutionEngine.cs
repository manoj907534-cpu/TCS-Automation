using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Core.Diagnostics;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;
using Tcs.Core.StateMachine;

namespace Tcs.Application.Execution;

public sealed record ExecutionAttemptSummary(
    string AttemptId,
    string TestRunDatasetId,
    int AttemptNumber,
    ExecutionAttemptStatus Status,
    FailureCategory? FailureCategory = null);

public sealed record TestRunExecutionSummary(
    string TestRunId,
    TestRunStatus FinalStatus,
    TestRunOutcome FinalOutcome,
    IReadOnlyList<ExecutionAttemptSummary> Attempts);

/// <summary>
/// Thread-safe control signal for pause/resume/stop requests during an active Test Run.
/// Stop always takes precedence over a pending or active Pause (State Machine Sec 3.2).
/// </summary>
public sealed class ExecutionControl
{
    private readonly object _sync = new();
    private bool _stopRequested;
    private bool _pauseRequested;
    private bool _isPaused;
    private TaskCompletionSource<bool> _resumeSignal = CreateCompletedSignal();

    public bool StopRequested
    {
        get { lock (_sync) return _stopRequested; }
    }

    public bool PauseRequested
    {
        get { lock (_sync) return _pauseRequested && !_stopRequested; }
    }

    public bool IsPaused
    {
        get { lock (_sync) return _isPaused; }
    }

    public void RequestStop(ITestTargetAdapter? adapter = null)
    {
        TaskCompletionSource<bool> signal;
        lock (_sync)
        {
            _stopRequested = true;
            _pauseRequested = false;
            _isPaused = false;
            signal = _resumeSignal;
        }

        signal.TrySetResult(true);
        adapter?.RequestCancel();
    }

    public void RequestPause()
    {
        lock (_sync)
        {
            if (!_stopRequested)
            {
                _pauseRequested = true;
            }
        }
    }

    public void Resume()
    {
        TaskCompletionSource<bool> signal;
        lock (_sync)
        {
            _pauseRequested = false;
            _isPaused = false;
            signal = _resumeSignal;
        }

        signal.TrySetResult(true);
    }

    public void ClearPause() => Resume();

    internal Task BeginPauseAndGetWaitTask(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_stopRequested || cancellationToken.IsCancellationRequested)
            {
                _pauseRequested = false;
                _isPaused = false;
                return Task.CompletedTask;
            }

            _isPaused = true;
            _resumeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _resumeSignal.Task.WaitAsync(cancellationToken);
        }
    }

    private static TaskCompletionSource<bool> CreateCompletedSignal()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(true);
        return tcs;
    }
}

/// <summary>
/// Orchestrates Test Run preparation, validation, snapshot freezing, mapping resolution,
/// step execution through <see cref="ITestTargetAdapter"/>, and atomic persistence through
/// <see cref="IExecutionStore"/> without depending on SQLite, Dapper, or WPF.
/// </summary>
public sealed class TestExecutionEngine
{
    private readonly IExecutionStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly IEvidenceStore? _evidenceStore;
    private readonly IEvidenceMetadataStore? _evidenceMetadataStore;
    private readonly IExecutionLogger _logger;

    public TestExecutionEngine(
        IExecutionStore store,
        TimeProvider? timeProvider = null,
        IEvidenceStore? evidenceStore = null,
        IEvidenceMetadataStore? evidenceMetadataStore = null,
        IExecutionLogger? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _evidenceStore = evidenceStore;
        _evidenceMetadataStore = evidenceMetadataStore;
        _logger = logger ?? NullExecutionLogger.Instance;
    }

    public void CreateDraft(TestRunPreparationData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _store.CreateDraftRun(data);
    }

    public ValidationResult ValidateRun(
        TestRunStatus currentStatus,
        string testRunId,
        bool hasBlockingFindings,
        string findingsJson,
        string validatorVersion = "1.0")
    {
        if (!_store.TryTransitionTestRunStatus(testRunId, currentStatus, TestRunStatus.ReadyForValidation))
        {
            throw new StateTransitionException(
                $"Failed to transition Test Run '{testRunId}' from {currentStatus} to READY_FOR_VALIDATION.",
                nameof(TestRun));
        }

        var result = hasBlockingFindings ? ValidationResult.Failed : ValidationResult.Passed;
        var nextStatus = hasBlockingFindings ? TestRunStatus.ValidationFailed : TestRunStatus.Ready;

        _store.RecordValidation(new TestRunValidation(
            Guid.NewGuid().ToString("N"),
            testRunId,
            _timeProvider.GetUtcNow(),
            validatorVersion,
            result,
            findingsJson));

        if (!_store.TryTransitionTestRunStatus(testRunId, TestRunStatus.ReadyForValidation, nextStatus))
        {
            throw new StateTransitionException(
                $"Failed to transition Test Run '{testRunId}' from READY_FOR_VALIDATION to {nextStatus}.",
                nameof(TestRun));
        }

        return result;
    }

    public async Task<TestRunExecutionSummary> ExecuteAsync(
        TestRunPreparationData data,
        ITestTargetAdapter adapter,
        ConnectionInfo connectionInfo,
        ApplicationInfo applicationInfo,
        PreparationMode preparationMode,
        Func<ExecutionStepDefinition, ExecutionAtcSelection, ResolvedStepMapping?> mappingLookup,
        Func<ResolvedStepMapping, Task<RunMappingResolutionDecision>>? confirmCandidateAsync = null,
        ExecutionControl? control = null,
        CancellationToken cancellationToken = default,
        Action<TestRunStatus>? onStatusChanged = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(connectionInfo);
        ArgumentNullException.ThrowIfNull(applicationInfo);
        ArgumentNullException.ThrowIfNull(mappingLookup);

        control ??= new ExecutionControl();
        var executionMode = preparationMode == PreparationMode.Manual
            ? ExecutionMode.Manual
            : ExecutionMode.Automatic;

        var connectResult = await adapter.ConnectAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
        if (!connectResult.Connected)
        {
            throw new InvalidOperationException(
                $"Failed to connect adapter: {connectResult.Failure?.Message ?? "Unknown connection error."}");
        }

        try
        {
            var capabilities = await adapter.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var atc in data.AtcSelections)
            {
                foreach (var step in atc.Steps)
                {
                    if (!Enum.TryParse<ActionType>(step.ActionType, ignoreCase: true, out var actionType))
                    {
                        throw new InvalidOperationException($"Unknown action type '{step.ActionType}'.");
                    }

                    StepOutcomeMapper.EnsureActionSupported(capabilities, actionType);
                }
            }

            var prepareResult = await adapter.PrepareApplicationAsync(preparationMode, applicationInfo, cancellationToken)
                .ConfigureAwait(false);
            if (!prepareResult.Ready)
            {
                throw new InvalidOperationException(
                    $"Target application preparation failed: {prepareResult.Failure?.Message ?? "Unknown error."}");
            }

            var frozenData = data with
            {
                ConfigurationSnapshot = data.ConfigurationSnapshot with
                {
                    AdapterVersion = connectResult.AdapterVersion
                }
            };

            var runStartedAt = _timeProvider.GetUtcNow();
            var attempts = _store.FreezeSnapshotAndCreateAttempts(frozenData, runStartedAt);
            var currentRunStatus = TestRunStatus.Running;
            onStatusChanged?.Invoke(currentRunStatus);

            SafeLog(LogEventLevel.Information, "Test Run started", new Dictionary<string, string?>
            {
                ["ProjectId"] = frozenData.ProjectId,
                ["TestRunId"] = frozenData.TestRunId,
                ["AttemptCount"] = attempts.Count.ToString()
            });

            var runScopedResolutions = new Dictionary<string, RunMappingResolutionDecision>(StringComparer.Ordinal);
            var attemptSummaries = new List<ExecutionAttemptSummary>(attempts.Count);
            var activeTracker = new ActiveAttemptTracker();
            var pauseRequestedRecorded = false;
            var interrupted = false;
            string? interruptionMessage = null;

            try
            {
                var haltRemaining = false;

                for (var index = 0; index < attempts.Count; index++)
                {
                    var attempt = attempts[index];

                    if (cancellationToken.IsCancellationRequested && !control.StopRequested)
                    {
                        throw new OperationCanceledException("Test Run execution was canceled.", cancellationToken);
                    }

                    if (haltRemaining || control.StopRequested)
                    {
                        attemptSummaries.Add(new ExecutionAttemptSummary(
                            attempt.AttemptId,
                            attempt.TestRunDatasetId,
                            attempt.AttemptNumber,
                            ExecutionAttemptStatus.NotExecuted));
                        continue;
                    }

                    if (control.PauseRequested)
                    {
                        var pausedResult = await HandlePauseBetweenAttemptsAsync(
                            frozenData.TestRunId,
                            control,
                            pauseRequestedRecorded,
                            onStatusChanged,
                            cancellationToken).ConfigureAwait(false);

                        pauseRequestedRecorded = false;
                        currentRunStatus = pausedResult.RunStatus;

                        if (cancellationToken.IsCancellationRequested && !control.StopRequested)
                        {
                            throw new OperationCanceledException("Test Run execution was canceled while paused.", cancellationToken);
                        }

                        if (pausedResult.ShouldStop)
                        {
                            haltRemaining = true;
                            attemptSummaries.Add(new ExecutionAttemptSummary(
                                attempt.AttemptId,
                                attempt.TestRunDatasetId,
                                attempt.AttemptNumber,
                                ExecutionAttemptStatus.NotExecuted));
                            continue;
                        }
                    }

                    activeTracker.Reset(attempt);

                    var summary = await ExecuteSingleAttemptAsync(
                        frozenData.ProjectId,
                        frozenData.TestRunId,
                        frozenData.CreatedBy,
                        executionMode,
                        attempt,
                        adapter,
                        capabilities.SupportsScreenshotEvidence,
                        mappingLookup,
                        confirmCandidateAsync,
                        runScopedResolutions,
                        control,
                        activeTracker,
                        () =>
                        {
                            if (!pauseRequestedRecorded)
                            {
                                pauseRequestedRecorded = true;
                                _store.TryTransitionTestRunStatus(
                                    frozenData.TestRunId,
                                    TestRunStatus.Running,
                                    TestRunStatus.Running,
                                    pauseRequestedAt: _timeProvider.GetUtcNow());
                            }
                        },
                        cancellationToken).ConfigureAwait(false);

                    activeTracker.MarkFinalized();
                    attemptSummaries.Add(summary);

                    if (cancellationToken.IsCancellationRequested && !control.StopRequested)
                    {
                        throw new OperationCanceledException("Test Run execution was canceled.", cancellationToken);
                    }

                    if (summary.Status == ExecutionAttemptStatus.Fail
                        && frozenData.FailureContinuationPolicy == FailureContinuationPolicy.Stop)
                    {
                        haltRemaining = true;
                    }
                    else if (summary.Status == ExecutionAttemptStatus.Stopped || control.StopRequested)
                    {
                        haltRemaining = true;
                    }
                }
            }
            catch (Exception ex)
            {
                interrupted = true;
                interruptionMessage = ex.Message;
                SafeLog(LogEventLevel.Error, "Test Run interrupted due to unhandled error", new Dictionary<string, string?>
                {
                    ["TestRunId"] = frozenData.TestRunId,
                    ["Error"] = ex.Message
                });
                throw;
            }
            finally
            {
                if (interrupted)
                {
                    var interruptedAt = _timeProvider.GetUtcNow();
                    var remainingSteps = activeTracker.BuildRemainingUnstartedSteps();
                    var outcomeStatuses = attemptSummaries.Select(a => a.Status).ToList();

                    if (currentRunStatus == TestRunStatus.Running && activeTracker.IsExecuting)
                    {
                        outcomeStatuses.Add(ExecutionAttemptStatus.Interrupted);
                    }

                    while (outcomeStatuses.Count < attempts.Count)
                    {
                        outcomeStatuses.Add(ExecutionAttemptStatus.NotExecuted);
                    }

                    var outcome = TestRunStateRules.ComputeTestRunOutcome(
                        TestRunStatus.Interrupted,
                        outcomeStatuses);

                    _store.InterruptRun(
                        frozenData.TestRunId,
                        currentRunStatus,
                        outcome,
                        interruptedAt,
                        currentRunStatus == TestRunStatus.Running && activeTracker.IsExecuting
                            ? activeTracker.AttemptId
                            : null,
                        interruptionMessage,
                        remainingSteps);

                    onStatusChanged?.Invoke(TestRunStatus.Interrupted);
                }
            }

            var hasUnprocessed = attemptSummaries.Any(a => a.Status == ExecutionAttemptStatus.NotExecuted);
            var hasStopped = attemptSummaries.Any(a => a.Status == ExecutionAttemptStatus.Stopped);
            var finalStatus = hasUnprocessed || hasStopped
                ? TestRunStatus.Stopped
                : TestRunStatus.Completed;

            var finalOutcome = TestRunStateRules.ComputeTestRunOutcome(
                finalStatus,
                attemptSummaries.Select(a => a.Status).ToList());

            var completedAt = _timeProvider.GetUtcNow();
            _store.TryTransitionTestRunStatus(
                frozenData.TestRunId,
                currentRunStatus,
                finalStatus,
                finalOutcome,
                completedAt: completedAt,
                clearPauseTimestamps: true);
            onStatusChanged?.Invoke(finalStatus);

            SafeLog(LogEventLevel.Information, "Test Run completed", new Dictionary<string, string?>
            {
                ["ProjectId"] = frozenData.ProjectId,
                ["TestRunId"] = frozenData.TestRunId,
                ["Status"] = finalStatus.ToString(),
                ["Outcome"] = finalOutcome.ToString()
            });

            return new TestRunExecutionSummary(frozenData.TestRunId, finalStatus, finalOutcome, attemptSummaries);
        }
        finally
        {
            await adapter.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<ExecutionAttemptSummary> ReexecuteDatasetAttemptAsync(
        string testRunId,
        string executedBy,
        ExecutionAtcSelection atc,
        ExecutionDatasetSelection dataset,
        string testRunDatasetId,
        ITestTargetAdapter adapter,
        ExecutionMode executionMode,
        Func<ExecutionStepDefinition, ExecutionAtcSelection, ResolvedStepMapping?> mappingLookup,
        Func<ResolvedStepMapping, Task<RunMappingResolutionDecision>>? confirmCandidateAsync = null,
        ExecutionControl? control = null,
        CancellationToken cancellationToken = default,
        string? projectId = null,
        bool supportsScreenshotEvidence = false)
    {
        ArgumentNullException.ThrowIfNull(atc);
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(mappingLookup);

        control ??= new ExecutionControl();
        var nextAttemptNumber = _store.GetNextAttemptNumber(testRunDatasetId);
        var attemptId = _store.CreateNextAttemptForDataset(testRunDatasetId, nextAttemptNumber);
        var prepared = new PreparedAttemptData(attemptId, testRunDatasetId, nextAttemptNumber, atc, dataset);
        var tracker = new ActiveAttemptTracker();
        tracker.Reset(prepared);

        try
        {
            var summary = await ExecuteSingleAttemptAsync(
                projectId,
                testRunId,
                executedBy,
                executionMode,
                prepared,
                adapter,
                supportsScreenshotEvidence,
                mappingLookup,
                confirmCandidateAsync,
                new Dictionary<string, RunMappingResolutionDecision>(StringComparer.Ordinal),
                control,
                tracker,
                onPauseObserved: null,
                cancellationToken).ConfigureAwait(false);
            tracker.MarkFinalized();
            return summary;
        }
        catch (Exception ex)
        {
            if (tracker.IsExecuting)
            {
                _store.TryFinalizeAttempt(
                    tracker.AttemptId!,
                    ExecutionAttemptStatus.Executing,
                    ExecutionAttemptStatus.Interrupted,
                    _timeProvider.GetUtcNow(),
                    ex.Message,
                    tracker.BuildRemainingUnstartedSteps());
            }

            throw;
        }
    }

    private async Task<(TestRunStatus RunStatus, bool ShouldStop)> HandlePauseBetweenAttemptsAsync(
        string testRunId,
        ExecutionControl control,
        bool pauseAlreadyRequested,
        Action<TestRunStatus>? onStatusChanged,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryTransitionTestRunStatus(
                testRunId,
                TestRunStatus.Running,
                TestRunStatus.Paused,
                pauseRequestedAt: pauseAlreadyRequested ? null : now,
                pauseEffectiveAt: now))
        {
            return (TestRunStatus.Running, control.StopRequested || cancellationToken.IsCancellationRequested);
        }

        onStatusChanged?.Invoke(TestRunStatus.Paused);
        SafeLog(LogEventLevel.Information, "Test Run paused", new Dictionary<string, string?>
        {
            ["TestRunId"] = testRunId
        });

        try
        {
            await control.BeginPauseAndGetWaitTask(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!control.StopRequested)
        {
            // Keep RunStatus = PAUSED so the caller transitions PAUSED -> INTERRUPTED
            // directly without marking any Attempt INTERRUPTED (State Machine I-12).
            return (TestRunStatus.Paused, false);
        }

        if (control.StopRequested)
        {
            // Keep status as PAUSED so the caller transitions PAUSED -> STOPPED directly.
            return (TestRunStatus.Paused, true);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return (TestRunStatus.Paused, false);
        }

        _store.TryTransitionTestRunStatus(
            testRunId,
            TestRunStatus.Paused,
            TestRunStatus.Running,
            clearPauseTimestamps: true);
        onStatusChanged?.Invoke(TestRunStatus.Running);
        SafeLog(LogEventLevel.Information, "Test Run resumed", new Dictionary<string, string?>
        {
            ["TestRunId"] = testRunId
        });

        return (TestRunStatus.Running, false);
    }

    private async Task<ExecutionAttemptSummary> ExecuteSingleAttemptAsync(
        string? projectId,
        string testRunId,
        string executedBy,
        ExecutionMode executionMode,
        PreparedAttemptData attempt,
        ITestTargetAdapter adapter,
        bool supportsScreenshotEvidence,
        Func<ExecutionStepDefinition, ExecutionAtcSelection, ResolvedStepMapping?> mappingLookup,
        Func<ResolvedStepMapping, Task<RunMappingResolutionDecision>>? confirmCandidateAsync,
        Dictionary<string, RunMappingResolutionDecision> runScopedResolutions,
        ExecutionControl control,
        ActiveAttemptTracker tracker,
        Action? onPauseObserved,
        CancellationToken cancellationToken)
    {
        var orderedSteps = attempt.Atc.Steps.OrderBy(s => s.StepSequence).ToList();
        tracker.SetOrderedSteps(orderedSteps);
        var resolvedMappings = new Dictionary<int, (ResolvedStepMapping Mapping, MappingConfidenceState EffectiveConfidence)>();

        // Pre-execution mapping resolution gate (State Machine Sec 5.2).
        foreach (var step in orderedSteps)
        {
            if (step.TargetReference is null)
            {
                continue;
            }

            var mapping = mappingLookup(step, attempt.Atc);
            if (mapping is null)
            {
                return BlockPreExecution(
                    attempt,
                    $"No mapping found for target '{step.TargetReference}' in ATC '{attempt.Atc.AtcKey}'.");
            }

            RunMappingResolutionDecision? decision = null;
            if (mapping.ConfidenceState == MappingConfidenceState.Candidate)
            {
                if (!runScopedResolutions.TryGetValue(mapping.MappingRevisionId, out var existingDecision))
                {
                    existingDecision = confirmCandidateAsync is null
                        ? RunMappingResolutionDecision.Rejected
                        : await confirmCandidateAsync(mapping).ConfigureAwait(false);

                    _store.RecordMappingResolution(new TestRunMappingResolution(
                        Guid.NewGuid().ToString("N"),
                        testRunId,
                        mapping.MappingId,
                        mapping.MappingRevisionId,
                        existingDecision,
                        executedBy,
                        _timeProvider.GetUtcNow()));

                    runScopedResolutions[mapping.MappingRevisionId] = existingDecision;
                }

                decision = existingDecision;
            }

            var gate = TestRunStateRules.EvaluateMappingGate(mapping.ConfidenceState, decision);
            if (gate != MappingGateAction.Proceed)
            {
                return BlockPreExecution(
                    attempt,
                    $"Mapping for target '{step.TargetReference}' ({mapping.ConfidenceState}) was not approved for execution.");
            }

            var effectiveConfidence = mapping.ConfidenceState == MappingConfidenceState.Candidate
                ? MappingConfidenceState.ManualConfirmed
                : mapping.ConfidenceState;

            resolvedMappings[step.StepSequence] = (mapping, effectiveConfidence);
        }

        // Enter EXECUTING
        var attemptStartedAt = _timeProvider.GetUtcNow();
        if (!_store.TryStartAttempt(attempt.AttemptId, executionMode, executedBy, attemptStartedAt))
        {
            throw new StateTransitionException(
                $"Failed to transition Attempt '{attempt.AttemptId}' from NOT_EXECUTED to EXECUTING.",
                nameof(ExecutionAttempt));
        }

        tracker.MarkExecuting(attemptStartedAt);

        var recordedStates = new List<StepResultState>(orderedSteps.Count);
        FailureCategory? attemptFailureCategory = null;
        string? attemptFailureSummary = null;
        var executedCount = 0;
        var stoppedMidAttempt = false;

        foreach (var step in orderedSteps)
        {
            if (cancellationToken.IsCancellationRequested && !control.StopRequested)
            {
                throw new OperationCanceledException("Execution canceled mid-attempt.", cancellationToken);
            }

            if (control.StopRequested)
            {
                stoppedMidAttempt = true;
                break;
            }

            if (control.PauseRequested)
            {
                onPauseObserved?.Invoke();
            }

            var stepStartedAt = _timeProvider.GetUtcNow();
            var stepResultId = Guid.NewGuid().ToString("N");
            ObjectRef? objectRef = null;
            string? mappingRevisionId = null;
            MappingConfidenceState? effectiveConfidence = null;

            if (step.TargetReference is not null)
            {
                var resolved = resolvedMappings[step.StepSequence];
                mappingRevisionId = resolved.Mapping.MappingRevisionId;
                effectiveConfidence = resolved.EffectiveConfidence;

                IdentificationResult identified;
                try
                {
                    identified = await adapter.IdentifyObjectAsync(
                        resolved.Mapping.TargetLocator,
                        resolved.Mapping.IdentificationMethod,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    identified = new IdentificationResult(
                        IdentificationOutcome.NotFound,
                        Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, ex.Message, TechnicalDetails: ex.ToString()));
                }

                // SRS FR-023 / Adapter Contract Sec 5.1: never silently execute a CANDIDATE match.
                if (identified.Outcome == IdentificationOutcome.Candidate)
                {
                    var candidatePrompt = resolved.Mapping with
                    {
                        ConfidenceState = MappingConfidenceState.Candidate,
                        CandidateDetails = identified.CandidateDetails
                    };

                    var decision = confirmCandidateAsync is null
                        ? RunMappingResolutionDecision.Rejected
                        : await confirmCandidateAsync(candidatePrompt).ConfigureAwait(false);

                    if (!runScopedResolutions.ContainsKey(resolved.Mapping.MappingRevisionId))
                    {
                        _store.RecordMappingResolution(new TestRunMappingResolution(
                            Guid.NewGuid().ToString("N"),
                            testRunId,
                            resolved.Mapping.MappingId,
                            resolved.Mapping.MappingRevisionId,
                            decision,
                            executedBy,
                            _timeProvider.GetUtcNow(),
                            identified.CandidateDetails));
                        runScopedResolutions[resolved.Mapping.MappingRevisionId] = decision;
                    }

                    if (decision != RunMappingResolutionDecision.ManualConfirmed || identified.MatchedObjectRef is null)
                    {
                        var message = decision == RunMappingResolutionDecision.Rejected
                            ? $"Candidate identification rejected for target '{step.TargetReference}' ({identified.CandidateDetails ?? "ambiguous match"})."
                            : $"Candidate identification confirmed without an object reference for target '{step.TargetReference}'.";

                        var completedStepAt = _timeProvider.GetUtcNow();
                        _store.RecordStepOutcome(
                            new AttemptStepPersistence(
                                stepResultId,
                                attempt.AttemptId,
                                step.StepSequence,
                                step.ActionType,
                                step.TargetReference,
                                mappingRevisionId,
                                effectiveConfidence,
                                step.ExpectedResult,
                                ActualResult: null,
                                StepResultState.Blocked,
                                stepStartedAt,
                                completedStepAt,
                                "CANDIDATE_MAPPING_UNCONFIRMED",
                                message),
                            new AttemptFailurePersistence(
                                Guid.NewGuid().ToString("N"),
                                AttemptId: null,
                                StepResultId: stepResultId,
                                FailureCategory.MappingException,
                                "CANDIDATE_MAPPING_UNCONFIRMED",
                                message,
                                identified.CandidateDetails));

                        await TryCaptureFailureEvidenceAsync(
                            projectId,
                            testRunId,
                            attempt.AttemptId,
                            stepResultId,
                            adapter,
                            supportsScreenshotEvidence,
                            $"Candidate identification blocked on step {step.StepSequence}",
                            cancellationToken).ConfigureAwait(false);

                        recordedStates.Add(StepResultState.Blocked);
                        attemptFailureCategory = FailureCategory.MappingException;
                        attemptFailureSummary = message;
                        executedCount++;
                        tracker.ExecutedCount = executedCount;
                        break;
                    }

                    effectiveConfidence = MappingConfidenceState.ManualConfirmed;
                }
                else if (identified.Outcome == IdentificationOutcome.NotFound || identified.MatchedObjectRef is null)
                {
                    if (cancellationToken.IsCancellationRequested && !control.StopRequested)
                    {
                        throw new OperationCanceledException("Object identification canceled.", cancellationToken);
                    }

                    if (control.StopRequested && string.Equals(identified.Failure?.Code, "WEB_CANCELED", StringComparison.Ordinal))
                    {
                        stoppedMidAttempt = true;
                        break;
                    }

                    var failCategory = identified.Failure?.CategoryHint == FailureCategoryHint.AutomationFailure
                        ? FailureCategory.AutomationFailure
                        : FailureCategory.MappingException;
                    var message = identified.Failure?.Message ?? $"Target object '{step.TargetReference}' was not found.";

                    var completedStepAt = _timeProvider.GetUtcNow();
                    _store.RecordStepOutcome(
                        new AttemptStepPersistence(
                            stepResultId,
                            attempt.AttemptId,
                            step.StepSequence,
                            step.ActionType,
                            step.TargetReference,
                            mappingRevisionId,
                            effectiveConfidence,
                            step.ExpectedResult,
                            ActualResult: null,
                            StepResultState.Blocked,
                            stepStartedAt,
                            completedStepAt,
                            identified.Failure?.Code,
                            message),
                        new AttemptFailurePersistence(
                            Guid.NewGuid().ToString("N"),
                            AttemptId: null,
                            StepResultId: stepResultId,
                            failCategory,
                            identified.Failure?.Code,
                            message,
                            identified.Failure?.TechnicalDetails));

                    await TryCaptureFailureEvidenceAsync(
                        projectId,
                        testRunId,
                        attempt.AttemptId,
                        stepResultId,
                        adapter,
                        supportsScreenshotEvidence,
                        $"Object identification failed on step {step.StepSequence}",
                        cancellationToken).ConfigureAwait(false);

                    recordedStates.Add(StepResultState.Blocked);
                    attemptFailureCategory = failCategory;
                    attemptFailureSummary = message;
                    executedCount++;
                    tracker.ExecutedCount = executedCount;
                    break;
                }

                objectRef = identified.MatchedObjectRef;
            }

            var actionType = Enum.Parse<ActionType>(step.ActionType, ignoreCase: true);
            var timeout = TimeSpan.FromMilliseconds(step.TimeoutMs ?? 5000);

            StepExecutionResult execResult;
            try
            {
                execResult = await adapter.ExecuteStepAsync(
                    actionType,
                    objectRef,
                    step.Parameters,
                    step.ExpectedResult,
                    timeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!control.StopRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                execResult = new StepExecutionResult(
                    StepOutcome.AdapterError,
                    VerificationPerformed: false,
                    DurationMs: (long)(_timeProvider.GetUtcNow() - stepStartedAt).TotalMilliseconds,
                    Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, ex.Message, TechnicalDetails: ex.ToString()));
            }

            if (cancellationToken.IsCancellationRequested && !control.StopRequested &&
                string.Equals(execResult.Failure?.Code, "WEB_CANCELED", StringComparison.Ordinal))
            {
                throw new OperationCanceledException("Step execution canceled.", cancellationToken);
            }

            if (control.StopRequested && string.Equals(execResult.Failure?.Code, "WEB_CANCELED", StringComparison.Ordinal))
            {
                stoppedMidAttempt = true;
                break;
            }

            var mapped = StepOutcomeMapper.Map(execResult);
            var stepCompletedAt = _timeProvider.GetUtcNow();

            AttemptFailurePersistence? stepFailure = mapped.FailureCategory is null
                ? null
                : new AttemptFailurePersistence(
                    Guid.NewGuid().ToString("N"),
                    AttemptId: null,
                    StepResultId: stepResultId,
                    mapped.FailureCategory.Value,
                    mapped.ErrorCode,
                    mapped.ErrorMessage ?? "Step failed.",
                    execResult.Failure?.TechnicalDetails);

            _store.RecordStepOutcome(
                new AttemptStepPersistence(
                    stepResultId,
                    attempt.AttemptId,
                    step.StepSequence,
                    step.ActionType,
                    step.TargetReference,
                    mappingRevisionId,
                    effectiveConfidence,
                    step.ExpectedResult,
                    execResult.ActualResult,
                    mapped.ResultState,
                    stepStartedAt,
                    stepCompletedAt,
                    mapped.ErrorCode,
                    mapped.ErrorMessage),
                stepFailure);

            SafeLog(
                mapped.ResultState == StepResultState.Pass ? LogEventLevel.Information : LogEventLevel.Warning,
                "Step completed",
                new Dictionary<string, string?>
                {
                    ["TestRunId"] = testRunId,
                    ["AttemptId"] = attempt.AttemptId,
                    ["StepSequence"] = step.StepSequence.ToString(),
                    ["ActionType"] = step.ActionType,
                    ["ResultState"] = mapped.ResultState.ToString(),
                    ["FailureCategory"] = mapped.FailureCategory?.ToString()
                });

            recordedStates.Add(mapped.ResultState);
            executedCount++;
            tracker.ExecutedCount = executedCount;

            if (mapped.ResultState is StepResultState.Fail or StepResultState.Blocked)
            {
                await TryCaptureFailureEvidenceAsync(
                    projectId,
                    testRunId,
                    attempt.AttemptId,
                    stepResultId,
                    adapter,
                    supportsScreenshotEvidence,
                    $"Failure screenshot for step {step.StepSequence} ({mapped.ResultState})",
                    cancellationToken).ConfigureAwait(false);

                attemptFailureCategory = mapped.FailureCategory;
                attemptFailureSummary = mapped.ErrorMessage;
                break;
            }
        }

        var remaining = orderedSteps
            .Skip(executedCount)
            .Select(s => new AttemptStepPersistence(
                Guid.NewGuid().ToString("N"),
                attempt.AttemptId,
                s.StepSequence,
                s.ActionType,
                s.TargetReference,
                MappingRevisionId: null,
                ResolvedConfidence: null,
                s.ExpectedResult,
                ActualResult: null,
                StepResultState.NotExecuted,
                attemptStartedAt,
                attemptStartedAt,
                ErrorCode: null,
                ErrorMessage: null))
            .ToList();

        var terminalAttemptStatus = stoppedMidAttempt
            ? ExecutionAttemptStatus.Stopped
            : TestRunStateRules.AggregateAttemptStatus(enteredExecuting: true, recordedStates);

        var attemptCompletedAt = _timeProvider.GetUtcNow();
        _store.TryFinalizeAttempt(
            attempt.AttemptId,
            ExecutionAttemptStatus.Executing,
            terminalAttemptStatus,
            attemptCompletedAt,
            attemptFailureSummary,
            remaining);

        SafeLog(LogEventLevel.Information, "Attempt completed", new Dictionary<string, string?>
        {
            ["TestRunId"] = testRunId,
            ["AttemptId"] = attempt.AttemptId,
            ["AttemptNumber"] = attempt.AttemptNumber.ToString(),
            ["Status"] = terminalAttemptStatus.ToString(),
            ["FailureCategory"] = attemptFailureCategory?.ToString()
        });

        return new ExecutionAttemptSummary(
            attempt.AttemptId,
            attempt.TestRunDatasetId,
            attempt.AttemptNumber,
            terminalAttemptStatus,
            attemptFailureCategory);
    }

    private ExecutionAttemptSummary BlockPreExecution(PreparedAttemptData attempt, string reason)
    {
        var completedAt = _timeProvider.GetUtcNow();
        _store.RecordPreExecutionBlocked(
            attempt.AttemptId,
            new AttemptFailurePersistence(
                Guid.NewGuid().ToString("N"),
                AttemptId: attempt.AttemptId,
                StepResultId: null,
                FailureCategory.MappingException,
                Code: "MAPPING_EXCEPTION",
                Message: reason),
            completedAt);

        SafeLog(LogEventLevel.Warning, "Attempt blocked before execution", new Dictionary<string, string?>
        {
            ["AttemptId"] = attempt.AttemptId,
            ["FailureCategory"] = nameof(FailureCategory.MappingException)
        });

        return new ExecutionAttemptSummary(
            attempt.AttemptId,
            attempt.TestRunDatasetId,
            attempt.AttemptNumber,
            ExecutionAttemptStatus.Blocked,
            FailureCategory.MappingException);
    }

    private async Task TryCaptureFailureEvidenceAsync(
        string? projectId,
        string testRunId,
        string attemptId,
        string stepResultId,
        ITestTargetAdapter adapter,
        bool supportsScreenshotEvidence,
        string description,
        CancellationToken cancellationToken)
    {
        if (_evidenceStore is null
            || _evidenceMetadataStore is null
            || string.IsNullOrWhiteSpace(projectId)
            || !supportsScreenshotEvidence)
        {
            return;
        }

        // Evidence capture failing must NEVER alter the step or attempt outcome (Contract Sec 8.1).
        try
        {
            var capture = await adapter.CaptureEvidenceAsync(EvidenceType.Screenshot, cancellationToken)
                .ConfigureAwait(false);
            if (!capture.Captured || capture.FileBytes is null || capture.FileBytes.Length == 0)
            {
                SafeLog(LogEventLevel.Warning, "Evidence capture returned no data", new Dictionary<string, string?>
                {
                    ["TestRunId"] = testRunId,
                    ["AttemptId"] = attemptId,
                    ["StepResultId"] = stepResultId,
                    ["Reason"] = capture.Failure?.Message
                });
                return;
            }

            var stored = _evidenceStore.Save(new EvidenceSaveRequest(
                projectId,
                testRunId,
                attemptId,
                stepResultId,
                EvidenceKind.Screenshot,
                capture.FileBytes,
                ".png",
                description));

            _evidenceMetadataStore.RecordEvidence(stored);
        }
        catch (Exception ex)
        {
            SafeLog(LogEventLevel.Warning, "Evidence capture failed safely", new Dictionary<string, string?>
            {
                ["TestRunId"] = testRunId,
                ["AttemptId"] = attemptId,
                ["StepResultId"] = stepResultId,
                ["Error"] = ex.Message
            });
        }
    }

    private void SafeLog(
        LogEventLevel level,
        string messageTemplate,
        IReadOnlyDictionary<string, string?> properties)
    {
        // Logging failures must never corrupt execution state (M6 Checklist).
        try
        {
            _logger.Log(level, messageTemplate, properties);
        }
        catch
        {
            // Intentionally swallowed to keep execution state deterministic.
        }
    }

    private sealed class ActiveAttemptTracker
    {
        public string? AttemptId { get; private set; }
        public bool IsExecuting { get; private set; }
        public DateTimeOffset AttemptStartedAt { get; private set; }
        public IReadOnlyList<ExecutionStepDefinition> OrderedSteps { get; private set; } = [];
        public int ExecutedCount { get; set; }

        public void Reset(PreparedAttemptData attempt)
        {
            AttemptId = attempt.AttemptId;
            IsExecuting = false;
            AttemptStartedAt = default;
            OrderedSteps = [];
            ExecutedCount = 0;
        }

        public void SetOrderedSteps(IReadOnlyList<ExecutionStepDefinition> steps)
        {
            OrderedSteps = steps;
        }

        public void MarkExecuting(DateTimeOffset startedAt)
        {
            IsExecuting = true;
            AttemptStartedAt = startedAt;
        }

        public void MarkFinalized()
        {
            IsExecuting = false;
        }

        public IReadOnlyList<AttemptStepPersistence> BuildRemainingUnstartedSteps()
        {
            if (!IsExecuting || AttemptId is null)
            {
                return [];
            }

            return OrderedSteps
                .Skip(ExecutedCount)
                .Select(s => new AttemptStepPersistence(
                    Guid.NewGuid().ToString("N"),
                    AttemptId,
                    s.StepSequence,
                    s.ActionType,
                    s.TargetReference,
                    MappingRevisionId: null,
                    ResolvedConfidence: null,
                    s.ExpectedResult,
                    ActualResult: null,
                    StepResultState.NotExecuted,
                    AttemptStartedAt,
                    AttemptStartedAt,
                    ErrorCode: null,
                    ErrorMessage: null))
                .ToList();
        }
    }
}
