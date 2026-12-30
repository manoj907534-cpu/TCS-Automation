using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Abstractions.Testing;
using Tcs.Application.Execution;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;
using Tcs.Data.Repositories;
using Tcs.Data.Sqlite;
using Xunit;

namespace Tcs.Execution.Tests;

public class TestExecutionEngineTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteDatabase _db;
    private readonly SqliteExecutionStore _store;
    private readonly TestExecutionEngine _engine;

    public TestExecutionEngineTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tcs_exec_test_{Guid.NewGuid():N}.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
        _db = new SqliteDatabase(connStr);
        new SqliteSchemaMigrator(_db).Migrate();
        _store = new SqliteExecutionStore(_db);
        _engine = new TestExecutionEngine(_store);
        SeedBaseEntities();
    }

    [Fact]
    public async Task ExecuteAsync_FullPass_FreezesSnapshotsAndRecordsStepTraceability()
    {
        var prep = BuildPreparationData("run-pass", 1, FailureContinuationPolicy.Stop, includeRealDataset: true);
        _engine.CreateDraft(prep);
        Assert.Equal(ValidationResult.Passed, _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]"));

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows, "mock-win-2.0");
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 12, "Ready"));

        var summary = await _engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(HostIdentifier: "local"),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{\"id\":\"txtStatus\"}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunStatus.Completed, summary.FinalStatus);
        Assert.Equal(TestRunOutcome.Pass, summary.FinalOutcome);
        Assert.Single(summary.Attempts);
        Assert.Equal(ExecutionAttemptStatus.Pass, summary.Attempts[0].Status);

        using var uow = new SqliteUnitOfWork(_db);
        var adapterVersion = uow.Connection.QuerySingle<string>(
            "SELECT adapter_version FROM test_run_configuration_snapshots WHERE test_run_id = 'run-pass';");
        Assert.Equal("mock-win-2.0", adapterVersion);

        var moduleCount = uow.Connection.QuerySingle<int>(
            """
            SELECT COUNT(*) FROM test_run_module_snapshots ms
            JOIN test_run_configuration_snapshots cs ON cs.id = ms.snapshot_id
            WHERE cs.test_run_id = 'run-pass';
            """);
        Assert.Equal(1, moduleCount);

        var dsHash = uow.Connection.QuerySingle<string>(
            """
            SELECT d.dataset_snapshot_hash FROM test_run_datasets d
            JOIN test_run_atcs a ON a.id = d.test_run_atc_id
            WHERE a.test_run_id = 'run-pass';
            """);
        Assert.Equal(64, dsHash.Length);

        var step = Assert.Single(new TestRunRepository(uow.Connection).ListStepResultsByAttempt(summary.Attempts[0].AttemptId));
        Assert.Equal("map-rev-strong", step.MappingRevisionId);
        Assert.Equal("STRONG", step.ResolvedConfidence);
        Assert.Equal("PASS", step.ResultState);
    }

    [Fact]
    public async Task ExecuteAsync_ZeroDatasets_CreatesDefaultPlaceholder()
    {
        var prep = BuildPreparationData("run-zero-ds", 1, FailureContinuationPolicy.Stop, includeRealDataset: false);
        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        var summary = await _engine.ExecuteAsync(
            prep, adapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunOutcome.Pass, summary.FinalOutcome);

        using var uow = new SqliteUnitOfWork(_db);
        var isPlaceholder = uow.Connection.QuerySingle<int>(
            """
            SELECT d.is_default_placeholder FROM test_run_datasets d
            JOIN test_run_atcs a ON a.id = d.test_run_atc_id
            WHERE a.test_run_id = 'run-zero-ds';
            """);
        Assert.Equal(1, isPlaceholder);
    }

    [Fact]
    public async Task ExecuteAsync_FailurePolicy_StopVsContinue()
    {
        // STOP policy halts before second ATC
        var stopPrep = BuildTwoAtcPreparationData("run-stop-pol", 1, FailureContinuationPolicy.Stop);
        _engine.CreateDraft(stopPrep);
        _engine.ValidateRun(TestRunStatus.Draft, stopPrep.TestRunId, false, "[]");

        var stopAdapter = new MockTestTargetAdapter(AdapterKind.Windows);
        stopAdapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Mismatch, true, 10, "Wrong"));
        stopAdapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 10, "OK"));

        var stopSummary = await _engine.ExecuteAsync(
            stopPrep, stopAdapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunStatus.Stopped, stopSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Fail, stopSummary.FinalOutcome);
        Assert.Equal(ExecutionAttemptStatus.Fail, stopSummary.Attempts[0].Status);
        Assert.Equal(ExecutionAttemptStatus.NotExecuted, stopSummary.Attempts[1].Status);

        // CONTINUE policy executes second ATC too
        var contPrep = BuildTwoAtcPreparationData("run-cont-pol", 2, FailureContinuationPolicy.Continue);
        _engine.CreateDraft(contPrep);
        _engine.ValidateRun(TestRunStatus.Draft, contPrep.TestRunId, false, "[]");

        var contAdapter = new MockTestTargetAdapter(AdapterKind.Windows);
        contAdapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Mismatch, true, 10, "Wrong"));
        contAdapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 10, "OK"));

        var contSummary = await _engine.ExecuteAsync(
            contPrep, contAdapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunStatus.Completed, contSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Fail, contSummary.FinalOutcome);
        Assert.Equal(ExecutionAttemptStatus.Fail, contSummary.Attempts[0].Status);
        Assert.Equal(ExecutionAttemptStatus.Pass, contSummary.Attempts[1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_CandidateMappingConfirmedRunScoped_DoesNotMutateCanonicalRevision()
    {
        var prep = BuildPreparationData("run-cand", 1, FailureContinuationPolicy.Stop, includeRealDataset: false);
        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        var summary = await _engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-cand", "{}", "UIA3", MappingConfidenceState.Candidate),
            confirmCandidateAsync: _ => Task.FromResult(RunMappingResolutionDecision.ManualConfirmed));

        Assert.Equal(TestRunOutcome.Pass, summary.FinalOutcome);

        using var uow = new SqliteUnitOfWork(_db);
        var canonicalState = uow.Connection.QuerySingle<string>(
            "SELECT confidence_state FROM mapping_revisions WHERE id = 'map-rev-cand';");
        Assert.Equal("CANDIDATE", canonicalState);

        var runRes = uow.Connection.QuerySingle<string>(
            "SELECT resolved_confidence FROM test_run_mapping_resolutions WHERE test_run_id = 'run-cand';");
        Assert.Equal("MANUAL_CONFIRMED", runRes);
    }

    [Fact]
    public async Task ExecuteAsync_UnresolvedMapping_BlocksPreExecutionWithNullStartedAt()
    {
        var prep = BuildPreparationData("run-unres", 1, FailureContinuationPolicy.Stop, includeRealDataset: false);
        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        var summary = await _engine.ExecuteAsync(
            prep, adapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-unres", "{}", "UIA3", MappingConfidenceState.Unresolved));

        Assert.Equal(TestRunStatus.Completed, summary.FinalStatus);
        Assert.Equal(TestRunOutcome.Blocked, summary.FinalOutcome);
        Assert.Equal(ExecutionAttemptStatus.Blocked, summary.Attempts[0].Status);

        using var uow = new SqliteUnitOfWork(_db);
        var runs = new TestRunRepository(uow.Connection);
        var att = runs.GetAttemptById(summary.Attempts[0].AttemptId)!;
        Assert.Null(att.StartedAt);
        Assert.Empty(runs.ListStepResultsByAttempt(att.Id));
        var failure = Assert.Single(runs.ListFailuresByAttempt(att.Id));
        Assert.Equal("MAPPING_EXCEPTION", failure.Category);
    }

    [Fact]
    public async Task ReexecuteDatasetAttempt_PreservesPreviousAttemptHistory()
    {
        var prep = BuildPreparationData("run-rerun", 1, FailureContinuationPolicy.Stop, includeRealDataset: true);
        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Mismatch, true, 10, "Bad"));

        var firstSummary = await _engine.ExecuteAsync(
            prep, adapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));
        Assert.Equal(ExecutionAttemptStatus.Fail, firstSummary.Attempts[0].Status);

        // Re-execute the same dataset with a passing outcome
        await adapter.ConnectAsync(new ConnectionInfo());
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 8, "Ready"));
        var secondAttempt = await _engine.ReexecuteDatasetAttemptAsync(
            prep.TestRunId,
            "tester",
            prep.AtcSelections[0],
            prep.AtcSelections[0].Datasets[0],
            firstSummary.Attempts[0].TestRunDatasetId,
            adapter,
            ExecutionMode.Automatic,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(2, secondAttempt.AttemptNumber);
        Assert.Equal(ExecutionAttemptStatus.Pass, secondAttempt.Status);

        using var uow = new SqliteUnitOfWork(_db);
        var attempts = new TestRunRepository(uow.Connection).ListAttemptsByTestRun("run-rerun");
        Assert.Equal(2, attempts.Count);
        Assert.Equal("FAIL", attempts[0].Status);
        Assert.Equal("PASS", attempts[1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_MidExecutionTimeoutAndCommLoss_MapToBlockedAndPreserveRemainingSteps()
    {
        var prep = new TestRunPreparationData(
            "run-blk-mid",
            "proj-1",
            "MidBlock",
            1,
            AdapterType.Windows,
            FailureContinuationPolicy.Stop,
            "tester",
            new ConfigurationSnapshotData(null, null, null, "SM1.exe", "2.4.1", "{}", AdapterType.Windows, null, null, []),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1,
                    [],
                    [
                        new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 1000),
                        new ExecutionStepDefinition(2, "Click", "btn_next", null, null, 1000)
                    ])
            ]);
        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        adapter.EnqueueStepResult(new StepExecutionResult(
            StepOutcome.TimedOutUnverified,
            false,
            1000,
            Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Target unresponsive")));

        var summary = await _engine.ExecuteAsync(
            prep, adapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(ExecutionAttemptStatus.Blocked, summary.Attempts[0].Status);
        Assert.Equal(FailureCategory.CommunicationFailure, summary.Attempts[0].FailureCategory);

        using var uow = new SqliteUnitOfWork(_db);
        var steps = new TestRunRepository(uow.Connection).ListStepResultsByAttempt(summary.Attempts[0].AttemptId);
        Assert.Equal(2, steps.Count);
        Assert.Equal("BLOCKED", steps[0].ResultState);
        Assert.Equal("NOT_EXECUTED", steps[1].ResultState);
    }

    [Fact]
    public async Task ExecuteAsync_CandidateIdentification_RequiresConfirmationBeforeExecuting()
    {
        // Rejected candidate must NOT execute the step (Issue #3)
        var rejectPrep = BuildPreparationData("run-cand-rej", 10, FailureContinuationPolicy.Stop, includeRealDataset: false);
        _engine.CreateDraft(rejectPrep);
        _engine.ValidateRun(TestRunStatus.Draft, rejectPrep.TestRunId, false, "[]");

        var rejectAdapter = new MockTestTargetAdapter(AdapterKind.Windows);
        rejectAdapter.EnqueueIdentificationResult(new IdentificationResult(
            IdentificationOutcome.Candidate,
            new ObjectRef("cand:1"),
            CandidateDetails: "2 matching OK buttons found"));

        var rejectSummary = await _engine.ExecuteAsync(
            rejectPrep, rejectAdapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong),
            confirmCandidateAsync: _ => Task.FromResult(RunMappingResolutionDecision.Rejected));

        Assert.Equal(0, rejectAdapter.ExecutedStepCount);
        Assert.Equal(ExecutionAttemptStatus.Blocked, rejectSummary.Attempts[0].Status);
        Assert.Equal(FailureCategory.MappingException, rejectSummary.Attempts[0].FailureCategory);

        // Confirmed candidate surfaces CandidateDetails, executes, and records MANUAL_CONFIRMED
        var okPrep = BuildPreparationData("run-cand-ok", 11, FailureContinuationPolicy.Stop, includeRealDataset: false);
        _engine.CreateDraft(okPrep);
        _engine.ValidateRun(TestRunStatus.Draft, okPrep.TestRunId, false, "[]");

        var okAdapter = new MockTestTargetAdapter(AdapterKind.Windows);
        okAdapter.EnqueueIdentificationResult(new IdentificationResult(
            IdentificationOutcome.Candidate,
            new ObjectRef("cand:2"),
            CandidateDetails: "2 matching labels; index=0 selected"));
        okAdapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));

        string? seenDetails = null;
        var okSummary = await _engine.ExecuteAsync(
            okPrep, okAdapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong),
            confirmCandidateAsync: mapping =>
            {
                seenDetails = mapping.CandidateDetails;
                return Task.FromResult(RunMappingResolutionDecision.ManualConfirmed);
            });

        Assert.Equal("2 matching labels; index=0 selected", seenDetails);
        Assert.Equal(1, okAdapter.ExecutedStepCount);
        Assert.Equal(ExecutionAttemptStatus.Pass, okSummary.Attempts[0].Status);

        using var uow = new SqliteUnitOfWork(_db);
        var step = Assert.Single(new TestRunRepository(uow.Connection).ListStepResultsByAttempt(okSummary.Attempts[0].AttemptId));
        Assert.Equal("MANUAL_CONFIRMED", step.ResolvedConfidence);
        Assert.Equal("STRONG", uow.Connection.QuerySingle<string>("SELECT confidence_state FROM mapping_revisions WHERE id = 'map-rev-strong';"));
    }

    [Fact]
    public async Task ExecuteAsync_PauseAndResume_AndStopDuringPause_RespectStateMachine()
    {
        // Pause & Resume between attempts (Issue #2)
        var resumePrep = BuildTwoAtcPreparationData("run-pause-res", 12, FailureContinuationPolicy.Continue);
        _engine.CreateDraft(resumePrep);
        _engine.ValidateRun(TestRunStatus.Draft, resumePrep.TestRunId, false, "[]");

        var control = new ExecutionControl();
        var observedStatuses = new List<TestRunStatus>();
        var pausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);

        var runTask = _engine.ExecuteAsync(
            resumePrep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) =>
            {
                if (!control.PauseRequested && observedStatuses.Count == 1)
                {
                    control.RequestPause();
                }

                return new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong);
            },
            control: control,
            onStatusChanged: status =>
            {
                observedStatuses.Add(status);
                if (status == TestRunStatus.Paused)
                {
                    pausedTcs.TrySetResult(true);
                }
            });

        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var uow = new SqliteUnitOfWork(_db))
        {
            var pausedRun = new TestRunRepository(uow.Connection).GetTestRunById("run-pause-res")!;
            Assert.Equal("PAUSED", pausedRun.Status);
            Assert.NotNull(pausedRun.PauseRequestedAt);
            Assert.NotNull(pausedRun.PauseEffectiveAt);
            // I-12: zero EXECUTING attempts while PAUSED
            Assert.Equal(0, uow.Connection.QuerySingle<int>(
                "SELECT COUNT(*) FROM execution_attempts WHERE status = 'EXECUTING';"));
        }

        control.Resume();
        var resumeSummary = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TestRunStatus.Completed, resumeSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Pass, resumeSummary.FinalOutcome);
        Assert.Contains(TestRunStatus.Paused, observedStatuses);

        using (var uow = new SqliteUnitOfWork(_db))
        {
            var completed = new TestRunRepository(uow.Connection).GetTestRunById("run-pause-res")!;
            Assert.Null(completed.PauseRequestedAt);
            Assert.Null(completed.PauseEffectiveAt);
        }

        // Stop during PAUSED transitions PAUSED -> STOPPED (Issue #2)
        var stopPrep = BuildTwoAtcPreparationData("run-pause-stop", 13, FailureContinuationPolicy.Continue);
        _engine.CreateDraft(stopPrep);
        _engine.ValidateRun(TestRunStatus.Draft, stopPrep.TestRunId, false, "[]");

        var stopControl = new ExecutionControl();
        var stopPausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopRunTask = _engine.ExecuteAsync(
            stopPrep,
            new MockTestTargetAdapter(AdapterKind.Windows),
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) =>
            {
                if (!stopControl.PauseRequested)
                {
                    stopControl.RequestPause();
                }

                return new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong);
            },
            control: stopControl,
            onStatusChanged: status =>
            {
                if (status == TestRunStatus.Paused)
                {
                    stopPausedTcs.TrySetResult(true);
                }
            });

        await stopPausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stopControl.RequestStop();
        var stopSummary = await stopRunTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TestRunStatus.Stopped, stopSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Partial, stopSummary.FinalOutcome);
        Assert.Equal(ExecutionAttemptStatus.Pass, stopSummary.Attempts[0].Status);
        Assert.Equal(ExecutionAttemptStatus.NotExecuted, stopSummary.Attempts[1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_UnhandledExceptionWhileExecuting_AtomicallyInterruptsAttemptAndRun()
    {
        var faultStore = new FaultAfterFirstStepStore(_store);
        var faultEngine = new TestExecutionEngine(faultStore);

        var prep = new TestRunPreparationData(
            "run-int-crash",
            "proj-1",
            "CrashRun",
            14,
            AdapterType.Windows,
            FailureContinuationPolicy.Continue,
            "tester",
            new ConfigurationSnapshotData(null, null, null, "SM1.exe", "2.4.1", "{}", AdapterType.Windows, null, null, []),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1, [],
                    [
                        new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000),
                        new ExecutionStepDefinition(2, "Click", "btn_next", null, null, 5000)
                    ]),
                new ExecutionAtcSelection(
                    "atc-2", "ATC-002", 2, [],
                    [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)])
            ]);

        faultEngine.CreateDraft(prep);
        faultEngine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Clicked"));

        await Assert.ThrowsAsync<IOException>(() => faultEngine.ExecuteAsync(
            prep, adapter, new ConnectionInfo(), new ApplicationInfo("SM1.exe"), PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong)));

        using var uow = new SqliteUnitOfWork(_db);
        var runs = new TestRunRepository(uow.Connection);
        var run = runs.GetTestRunById("run-int-crash")!;
        Assert.Equal("INTERRUPTED", run.Status);
        Assert.Equal("PARTIAL", run.Outcome);

        var attempts = runs.ListAttemptsByTestRun("run-int-crash");
        Assert.Equal(2, attempts.Count);
        Assert.Equal("INTERRUPTED", attempts[0].Status);
        Assert.Equal("NOT_EXECUTED", attempts[1].Status);

        var steps = runs.ListStepResultsByAttempt(attempts[0].Id);
        Assert.Equal(2, steps.Count);
        Assert.Equal("PASS", steps[0].ResultState);
        Assert.Equal("NOT_EXECUTED", steps[1].ResultState);
    }

    [Fact]
    public async Task ExecuteAsync_ExternalCancellationMidAttempt_TransitionsRunAndActiveAttemptToInterrupted()
    {
        var prep = new TestRunPreparationData(
            "run-cancel-mid",
            "proj-1",
            "CancelMidAttempt",
            15,
            AdapterType.Windows,
            FailureContinuationPolicy.Continue,
            "tester",
            new ConfigurationSnapshotData(null, null, null, "SM1.exe", "2.4.1", "{}", AdapterType.Windows, null, null, []),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1, [],
                    [
                        new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000),
                        new ExecutionStepDefinition(2, "Click", "btn_next", null, null, 5000)
                    ]),
                new ExecutionAtcSelection(
                    "atc-2", "ATC-002", 2, [],
                    [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)])
            ]);

        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        using var cts = new CancellationTokenSource();
        var adapter = new CancelOnFirstStepAdapter(cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong),
            cancellationToken: cts.Token));

        using var uow = new SqliteUnitOfWork(_db);
        var runs = new TestRunRepository(uow.Connection);
        var run = runs.GetTestRunById("run-cancel-mid")!;
        Assert.Equal("INTERRUPTED", run.Status);
        Assert.Equal("PARTIAL", run.Outcome);

        var attempts = runs.ListAttemptsByTestRun("run-cancel-mid");
        Assert.Equal("INTERRUPTED", attempts[0].Status);
        Assert.Equal("NOT_EXECUTED", attempts[1].Status);

        var steps = runs.ListStepResultsByAttempt(attempts[0].Id);
        Assert.Equal("PASS", steps[0].ResultState);
        Assert.Equal("NOT_EXECUTED", steps[1].ResultState);
    }

    [Fact]
    public async Task ExecuteAsync_ExternalCancellationWhilePaused_TransitionsRunToInterruptedWithoutTouchingAttempts()
    {
        var prep = new TestRunPreparationData(
            "run-cancel-paused",
            "proj-1",
            "CancelWhilePaused",
            16,
            AdapterType.Windows,
            FailureContinuationPolicy.Continue,
            "tester",
            new ConfigurationSnapshotData(null, null, null, "SM1.exe", "2.4.1", "{}", AdapterType.Windows, null, null, []),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1, [],
                    [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)]),
                new ExecutionAtcSelection(
                    "atc-2", "ATC-002", 2, [],
                    [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)])
            ]);

        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var control = new ExecutionControl();
        using var cts = new CancellationTokenSource();
        var adapter = new PauseOnFirstStepAdapter(control);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong),
            control: control,
            cancellationToken: cts.Token,
            onStatusChanged: status =>
            {
                if (status == TestRunStatus.Paused)
                {
                    cts.Cancel();
                }
            }));

        using var uow = new SqliteUnitOfWork(_db);
        var runs = new TestRunRepository(uow.Connection);
        var run = runs.GetTestRunById("run-cancel-paused")!;
        Assert.Equal("INTERRUPTED", run.Status);
        Assert.Equal("PARTIAL", run.Outcome);

        var attempts = runs.ListAttemptsByTestRun("run-cancel-paused");
        Assert.Equal("PASS", attempts[0].Status);
        Assert.Equal("NOT_EXECUTED", attempts[1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_DeliberateStopWithWebCanceledCode_FinalizesAsStoppedNotBlocked()
    {
        var prep = new TestRunPreparationData(
            "run-stop-web-cancel",
            "proj-1",
            "StopWithWebCancel",
            17,
            AdapterType.Web,
            FailureContinuationPolicy.Continue,
            "tester",
            new ConfigurationSnapshotData(null, null, null, "https://example.local", "1.0", "{}", AdapterType.Web, null, null, []),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1, [],
                    [new ExecutionStepDefinition(1, "Click", "btn_ok", null, null, 5000)])
            ]);

        _engine.CreateDraft(prep);
        _engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var control = new ExecutionControl();
        var adapter = new WebCanceledOnIdentifyAdapter(control);

        var summary = await _engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("WebApp", "https://example.local"),
            PreparationMode.Automatic,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "css=#btn", "CSS", MappingConfidenceState.Strong),
            control: control);

        Assert.Equal(TestRunStatus.Stopped, summary.FinalStatus);
        Assert.Equal(ExecutionAttemptStatus.Stopped, summary.Attempts[0].Status);
        Assert.Null(summary.Attempts[0].FailureCategory);
    }

    private sealed class CancelOnFirstStepAdapter(CancellationTokenSource cts) : ITestTargetAdapter
    {
        public Task<ConnectResult> ConnectAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectResult(true, "mock-cancel"));
        public Task<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CapabilitySet(AdapterKind.Windows, new HashSet<ActionType>(Enum.GetValues<ActionType>()), false, true));
        public Task<PrepareResult> PrepareApplicationAsync(PreparationMode mode, ApplicationInfo applicationInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(new PrepareResult(true));
        public Task<IdentificationResult> IdentifyObjectAsync(string targetLocator, string identificationMethod, CancellationToken cancellationToken = default)
            => Task.FromResult(new IdentificationResult(IdentificationOutcome.Found, new ObjectRef("obj")));
        public Task<StepExecutionResult> ExecuteStepAsync(ActionType actionType, ObjectRef? objectRef, IReadOnlyDictionary<string, string>? parameters, string? expectedResult, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return Task.FromResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));
        }
        public Task<EvidenceCaptureResult> CaptureEvidenceAsync(EvidenceType evidenceType, CancellationToken cancellationToken = default)
            => Task.FromResult(new EvidenceCaptureResult(false));
        public Task<HealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new HealthStatus(true));
        public void RequestCancel() { }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class PauseOnFirstStepAdapter(ExecutionControl control) : ITestTargetAdapter
    {
        public Task<ConnectResult> ConnectAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectResult(true, "mock-pause"));
        public Task<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CapabilitySet(AdapterKind.Windows, new HashSet<ActionType>(Enum.GetValues<ActionType>()), false, true));
        public Task<PrepareResult> PrepareApplicationAsync(PreparationMode mode, ApplicationInfo applicationInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(new PrepareResult(true));
        public Task<IdentificationResult> IdentifyObjectAsync(string targetLocator, string identificationMethod, CancellationToken cancellationToken = default)
            => Task.FromResult(new IdentificationResult(IdentificationOutcome.Found, new ObjectRef("obj")));
        public Task<StepExecutionResult> ExecuteStepAsync(ActionType actionType, ObjectRef? objectRef, IReadOnlyDictionary<string, string>? parameters, string? expectedResult, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            control.RequestPause();
            return Task.FromResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));
        }
        public Task<EvidenceCaptureResult> CaptureEvidenceAsync(EvidenceType evidenceType, CancellationToken cancellationToken = default)
            => Task.FromResult(new EvidenceCaptureResult(false));
        public Task<HealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new HealthStatus(true));
        public void RequestCancel() { }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class WebCanceledOnIdentifyAdapter(ExecutionControl control) : ITestTargetAdapter
    {
        public Task<ConnectResult> ConnectAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectResult(true, "mock-web-cancel"));
        public Task<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CapabilitySet(AdapterKind.Web, new HashSet<ActionType>(Enum.GetValues<ActionType>()), false, true));
        public Task<PrepareResult> PrepareApplicationAsync(PreparationMode mode, ApplicationInfo applicationInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(new PrepareResult(true));
        public Task<IdentificationResult> IdentifyObjectAsync(string targetLocator, string identificationMethod, CancellationToken cancellationToken = default)
        {
            control.RequestStop(this);
            return Task.FromResult(new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, "Canceled", Code: "WEB_CANCELED")));
        }
        public Task<StepExecutionResult> ExecuteStepAsync(ActionType actionType, ObjectRef? objectRef, IReadOnlyDictionary<string, string>? parameters, string? expectedResult, TimeSpan timeout, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Step should not run after canceled identification.");
        public Task<EvidenceCaptureResult> CaptureEvidenceAsync(EvidenceType evidenceType, CancellationToken cancellationToken = default)
            => Task.FromResult(new EvidenceCaptureResult(false));
        public Task<HealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new HealthStatus(true));
        public void RequestCancel() { }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FaultAfterFirstStepStore(IExecutionStore inner) : IExecutionStore
    {
        private int _stepWrites;

        public void CreateDraftRun(TestRunPreparationData data) => inner.CreateDraftRun(data);
        public bool TryTransitionTestRunStatus(string testRunId, TestRunStatus expectedStatus, TestRunStatus newStatus, TestRunOutcome? outcome = null, DateTimeOffset? startedAt = null, DateTimeOffset? completedAt = null, DateTimeOffset? pauseRequestedAt = null, DateTimeOffset? pauseEffectiveAt = null, bool clearPauseTimestamps = false)
            => inner.TryTransitionTestRunStatus(testRunId, expectedStatus, newStatus, outcome, startedAt, completedAt, pauseRequestedAt, pauseEffectiveAt, clearPauseTimestamps);
        public void RecordValidation(TestRunValidation validation) => inner.RecordValidation(validation);
        public void InvalidateReadyRun(string testRunId) => inner.InvalidateReadyRun(testRunId);
        public IReadOnlyList<PreparedAttemptData> FreezeSnapshotAndCreateAttempts(TestRunPreparationData data, DateTimeOffset startedAt) => inner.FreezeSnapshotAndCreateAttempts(data, startedAt);
        public void RecordMappingResolution(TestRunMappingResolution resolution) => inner.RecordMappingResolution(resolution);
        public bool TryStartAttempt(string attemptId, ExecutionMode executionMode, string executedBy, DateTimeOffset startedAt) => inner.TryStartAttempt(attemptId, executionMode, executedBy, startedAt);
        public void RecordPreExecutionBlocked(string attemptId, AttemptFailurePersistence failure, DateTimeOffset completedAt) => inner.RecordPreExecutionBlocked(attemptId, failure, completedAt);
        public void RecordStepOutcome(AttemptStepPersistence step, AttemptFailurePersistence? failure)
        {
            _stepWrites++;
            if (_stepWrites == 2)
            {
                throw new IOException("Simulated crash persisting step 2");
            }

            inner.RecordStepOutcome(step, failure);
        }
        public bool TryFinalizeAttempt(string attemptId, ExecutionAttemptStatus expectedStatus, ExecutionAttemptStatus terminalStatus, DateTimeOffset completedAt, string? failureSummary, IReadOnlyList<AttemptStepPersistence> remainingUnstartedSteps)
            => inner.TryFinalizeAttempt(attemptId, expectedStatus, terminalStatus, completedAt, failureSummary, remainingUnstartedSteps);
        public bool InterruptRun(string testRunId, TestRunStatus expectedRunStatus, TestRunOutcome outcome, DateTimeOffset completedAt, string? activeAttemptId, string? failureSummary, IReadOnlyList<AttemptStepPersistence> remainingUnstartedSteps)
            => inner.InterruptRun(testRunId, expectedRunStatus, outcome, completedAt, activeAttemptId, failureSummary, remainingUnstartedSteps);
        public string CreateNextAttemptForDataset(string testRunDatasetId, int attemptNumber) => inner.CreateNextAttemptForDataset(testRunDatasetId, attemptNumber);
        public int GetNextAttemptNumber(string testRunDatasetId) => inner.GetNextAttemptNumber(testRunDatasetId);
    }

    private void SeedBaseEntities()
    {
        using var uow = new SqliteUnitOfWork(_db);
        uow.Connection.Execute("""
            INSERT INTO projects (id, project_code, name, created_by)
            VALUES ('proj-1', 'SM1', 'SM1 Verification', 'tester');
            INSERT INTO tcs_templates (id, project_id, name)
            VALUES ('tpl-1', 'proj-1', 'Default Template');
            INSERT INTO tcs_template_revisions (id, template_id, revision_number, definition, created_by)
            VALUES ('tpl-rev-1', 'tpl-1', 1, '{}', 'tester');
            INSERT INTO tcs_documents (id, project_id, document_code, name, created_by)
            VALUES ('doc-1', 'proj-1', 'TCS-1', 'Main TCS', 'tester');
            INSERT INTO tcs_revisions (id, tcs_document_id, template_revision_id, source_file_name, source_file_hash, revision_number, imported_by)
            VALUES ('tcs-rev-1', 'doc-1', 'tpl-rev-1', 'main.xlsx', 'hash', 1, 'tester');
            INSERT INTO atc_revisions (id, tcs_revision_id, atc_key, revision_number, title, created_by)
            VALUES ('atc-1', 'tcs-rev-1', 'ATC-001', 1, 'Sample ATC 1', 'tester'),
                   ('atc-2', 'tcs-rev-1', 'ATC-002', 1, 'Sample ATC 2', 'tester');
            INSERT INTO atc_datasets (id, atc_revision_id, dataset_key, name, parameters, revision_number)
            VALUES ('ds-1', 'atc-1', 'DS-01', 'Nominal', '{"expected":"Ready"}', 1);
            INSERT INTO object_mappings (id, project_id, atc_key, logical_object_key, adapter_type)
            VALUES ('map-1', 'proj-1', 'ATC-001', 'lbl_status', 'WINDOWS');
            INSERT INTO mapping_revisions (id, mapping_id, revision_number, target_locator, identification_method, confidence_state)
            VALUES ('map-rev-strong', 'map-1', 1, '{"id":"txtStatus"}', 'UIA3', 'STRONG'),
                   ('map-rev-cand', 'map-1', 2, '{"name":"Status"}', 'UIA3', 'CANDIDATE'),
                   ('map-rev-unres', 'map-1', 3, '{"id":"missing"}', 'UIA3', 'UNRESOLVED');
            """);
    }

    private static TestRunPreparationData BuildPreparationData(
        string runId, int runNumber, FailureContinuationPolicy policy, bool includeRealDataset) =>
        new(
            runId,
            "proj-1",
            $"Run-{runId}",
            runNumber,
            AdapterType.Windows,
            policy,
            "tester",
            new ConfigurationSnapshotData(
                null, null, null, "SM1.exe", "2.4.1", "{\"host\":\"local\"}",
                AdapterType.Windows, null, null,
                [new ModuleSnapshotData(null, "Card-1", "1.10", "HARDWARE")]),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1,
                    includeRealDataset
                        ? [new ExecutionDatasetSelection("ds-1", false, "{\"expected\":\"Ready\"}", 1)]
                        : [],
                    [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)])
            ]);

    private static TestRunPreparationData BuildTwoAtcPreparationData(
        string runId, int runNumber, FailureContinuationPolicy policy) =>
        new(
            runId,
            "proj-1",
            $"Run-{runId}",
            runNumber,
            AdapterType.Windows,
            policy,
            "tester",
            new ConfigurationSnapshotData(null, null, null, "SM1.exe", "2.4.1", "{}", AdapterType.Windows, null, null, []),
            [
                new ExecutionAtcSelection("atc-1", "ATC-001", 1, [], [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)]),
                new ExecutionAtcSelection("atc-2", "ATC-002", 2, [], [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)])
            ]);

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
            if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal");
            if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm");
        }
        catch { }
    }
}
