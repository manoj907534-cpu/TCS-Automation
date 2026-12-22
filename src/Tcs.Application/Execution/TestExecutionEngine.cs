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
/// Thread-safe control signal for pause/stop requests during an active Test Run.
/// Stop always takes precedence over a pending Pause (State Machine Sec 3.2).
/// </summary>
public sealed class ExecutionControl
{
    private volatile bool _stopRequested;
    private volatile bool _pauseRequested;

    public bool StopRequested => _stopRequested;
    public bool PauseRequested => _pauseRequested && !_stopRequested;

    public void RequestStop(ITestTargetAdapter? adapter = null)
    {
        _stopRequested = true;
        _pauseRequested = false;
        adapter?.RequestCancel();
    }

    public void RequestPause()
    {
        if (!_stopRequested)
        {
            _pauseRequested = true;
        }
    }

    public void ClearPause() => _pauseRequested = false;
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
        CancellationToken cancellationToken = default)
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
            SafeLog(LogEventLevel.Information, "Test Run started", new Dictionary<string, string?>
            {
                ["ProjectId"] = frozenData.ProjectId,
                ["TestRunId"] = frozenData.TestRunId,
                ["AttemptCount"] = attempts.Count.ToString()
            });

            var runScopedResolutions = new Dictionary<string, RunMappingResolutionDecision>(StringComparer.Ordinal);
            var attemptSummaries = new List<ExecutionAttemptSummary>(attempts.Count);
            var interrupted = false;

            try
            {
                var haltRemaining = false;

                foreach (var attempt in attempts)
                {
                    if (haltRemaining || control.StopRequested || cancellationToken.IsCancellationRequested)
                    {
                        attemptSummaries.Add(new ExecutionAttemptSummary(
                            attempt.AttemptId,
                            attempt.TestRunDatasetId,
                            attempt.AttemptNumber,
                            ExecutionAttemptStatus.NotExecuted));
                        continue;
                    }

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
                        cancellationToken).ConfigureAwait(false);

                    attemptSummaries.Add(summary);

                    if (summary.Status == ExecutionAttemptStatus.Fail
                        && frozenData.FailureContinuationPolicy == FailureContinuationPolicy.Stop)
                    {
                        haltRemaining = true;
                    }
                    else if (summary.Status == ExecutionAttemptStatus.Stopped
                        || control.StopRequested
                        || cancellationToken.IsCancellationRequested)
                    {
                        haltRemaining = true;
                    }
                }
            }
            catch (Exception ex)
            {
                interrupted = true;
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
                    var outcome = TestRunStateRules.ComputeTestRunOutcome(
                        TestRunStatus.Interrupted,
                        attemptSummaries.Select(a => a.Status).ToList());
                    _store.TryTransitionTestRunStatus(
                        frozenData.TestRunId,
                        TestRunStatus.Running,
                        TestRunStatus.Interrupted,
                        outcome,
                        completedAt: interruptedAt);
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
                TestRunStatus.Running,
                finalStatus,
                finalOutcome,
                completedAt: completedAt);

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

        return await ExecuteSingleAttemptAsync(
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
            cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
    {
        var orderedSteps = attempt.Atc.Steps.OrderBy(s => s.StepSequence).ToList();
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

        var recordedStates = new List<StepResultState>(orderedSteps.Count);
        FailureCategory? attemptFailureCategory = null;
        string? attemptFailureSummary = null;
        var executedCount = 0;
        var stoppedMidAttempt = false;

        foreach (var step in orderedSteps)
        {
            if (control.StopRequested || cancellationToken.IsCancellationRequested)
            {
                stoppedMidAttempt = true;
                break;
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

                if (identified.Outcome == IdentificationOutcome.NotFound || identified.MatchedObjectRef is null)
                {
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
            catch (Exception ex)
            {
                execResult = new StepExecutionResult(
                    StepOutcome.AdapterError,
                    VerificationPerformed: false,
                    DurationMs: (long)(_timeProvider.GetUtcNow() - stepStartedAt).TotalMilliseconds,
                    Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, ex.Message, TechnicalDetails: ex.ToString()));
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
}
