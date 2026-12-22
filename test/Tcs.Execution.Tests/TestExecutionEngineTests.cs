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
