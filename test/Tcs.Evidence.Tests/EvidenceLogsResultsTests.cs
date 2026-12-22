using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Serilog;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Abstractions.Testing;
using Tcs.Application.Execution;
using Tcs.Core.Diagnostics;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;
using Tcs.Core.Security;
using Tcs.Data.Repositories;
using Tcs.Data.Sqlite;
using Tcs.Evidence;
using Tcs.Infrastructure.Logging;
using Xunit;

namespace Tcs.Evidence.Tests;

public class EvidenceLogsResultsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dbPath;
    private readonly string _evidenceDir;
    private readonly string _logDir;
    private readonly SqliteDatabase _db;

    public EvidenceLogsResultsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tcs_m6_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Combine(_tempRoot, "tcs.db");
        _evidenceDir = Path.Combine(_tempRoot, "evidence");
        _logDir = Path.Combine(_tempRoot, "logs");

        var connStr = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
        _db = new SqliteDatabase(connStr);
        new SqliteSchemaMigrator(_db).Migrate();
        SeedBaseEntities();
    }

    [Fact]
    public void LocalFileEvidenceStore_SavesRelativePathHash_VerifiesIntegrity_AndBlocksTraversal()
    {
        var store = new LocalFileEvidenceStore(_evidenceDir);
        byte[] content = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02];

        var stored = store.Save(new EvidenceSaveRequest(
            "proj-1", "run-1", "att-1", "sr-1", EvidenceKind.Screenshot, content, "png", "Failure shot"));

        Assert.StartsWith("proj-1/run-1/att-1/", stored.RelativeFilePath);
        Assert.EndsWith(".png", stored.RelativeFilePath);
        Assert.Equal(64, stored.FileHashSha256.Length);
        Assert.True(store.Exists(stored.RelativeFilePath));
        Assert.Equal(content, store.Read(stored.RelativeFilePath));
        Assert.True(store.VerifyIntegrity(stored.RelativeFilePath, stored.FileHashSha256));

        // Tampering fails integrity verification
        var fullPath = Path.Combine(_evidenceDir, stored.RelativeFilePath.Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllBytes(fullPath, [0xFF, 0xFE]);
        Assert.False(store.VerifyIntegrity(stored.RelativeFilePath, stored.FileHashSha256));

        // Path traversal is rejected
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("../outside.txt"));
        Assert.Throws<ArgumentException>(() => store.Save(new EvidenceSaveRequest(
            "../bad", "run-1", "att-1", null, EvidenceKind.Attachment, content, ".txt")));
    }

    [Fact]
    public void SensitiveValueMasker_RedactsDictionaryJsonAndTextWithoutMutatingSource()
    {
        var source = new Dictionary<string, string?>
        {
            ["username"] = "alice",
            ["password"] = "S3cr3t!",
            ["api_key"] = "key-123",
            ["expected"] = "Ready"
        };

        var masked = SensitiveValueMasker.MaskDictionary(source);
        Assert.Equal("alice", masked["username"]);
        Assert.Equal("***", masked["password"]);
        Assert.Equal("***", masked["api_key"]);
        Assert.Equal("Ready", masked["expected"]);
        Assert.Equal("S3cr3t!", source["password"]);

        var maskedJson = SensitiveValueMasker.MaskJson("{\"user\":\"bob\",\"nested\":{\"Password\":\"pw99\",\"authToken\":\"tok-1\"},\"note\":\"ok\"}");
        Assert.DoesNotContain("pw99", maskedJson);
        Assert.DoesNotContain("tok-1", maskedJson);
        Assert.Contains("bob", maskedJson);

        var maskedText = SensitiveValueMasker.MaskText("login failed password=MySecretValue user=bob");
        Assert.DoesNotContain("MySecretValue", maskedText);
        Assert.Contains("password=***", maskedText);
        Assert.Contains("user=bob", maskedText);
    }

    [Fact]
    public async Task ExecutionEngine_CapturesFailureEvidence_WritesMaskedSerilogLogs_AndReturnsFullTrace()
    {
        var evidenceStore = new LocalFileEvidenceStore(_evidenceDir);
        var evidenceMetaStore = new SqliteEvidenceMetadataStore(_db);
        var serilogLogger = SerilogExecutionLogger.CreateFileLogger(_logDir);
        var execLogger = new SerilogExecutionLogger(serilogLogger);

        var engine = new TestExecutionEngine(
            new SqliteExecutionStore(_db),
            TimeProvider.System,
            evidenceStore,
            evidenceMetaStore,
            execLogger);

        var prep = BuildPreparationData("run-trace", 1, "{\"username\":\"alice\",\"password\":\"TopSecret123\"}");
        engine.CreateDraft(prep);
        engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        byte[] screenshotBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var adapter = new MockTestTargetAdapter(AdapterKind.Windows, "win-1.0");
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Mismatch, true, 15, "ActualErr"));
        adapter.NextEvidenceResult = new EvidenceCaptureResult(true, screenshotBytes);

        var summary = await engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(HostIdentifier: "local"),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        // Direct sensitive-value log test
        execLogger.Log(LogEventLevel.Information, "Dataset loaded password=InlineSecret", new Dictionary<string, string?>
        {
            ["TestRunId"] = prep.TestRunId,
            ["password"] = "FieldSecret"
        });
        (serilogLogger as IDisposable)?.Dispose();

        Assert.Equal(TestRunStatus.Completed, summary.FinalStatus);
        Assert.Equal(TestRunOutcome.Fail, summary.FinalOutcome);

        // Verify complete traceability + masked dataset snapshot in ResultHistoryRepository
        using var uow = new SqliteUnitOfWork(_db);
        var trace = new ResultHistoryRepository(uow.Connection).GetTestRunTrace("run-trace");
        Assert.NotNull(trace);
        Assert.Equal("SM1.exe", trace!.ConfigurationSnapshot!.ApplicationName);
        Assert.Equal("2.4.1", trace.ConfigurationSnapshot.ApplicationVersion);
        Assert.Equal("win-1.0", trace.ConfigurationSnapshot.AdapterVersion);
        Assert.Single(trace.ConfigurationSnapshot.Modules);

        var attempt = Assert.Single(trace.Attempts);
        Assert.Equal("ATC-001", attempt.AtcKey);
        Assert.Equal("DS-01", attempt.DatasetKey);
        Assert.DoesNotContain("TopSecret123", attempt.DatasetSnapshot);
        Assert.Contains("alice", attempt.DatasetSnapshot);
        Assert.Single(attempt.Steps);
        Assert.Equal("FAIL", attempt.Steps[0].ResultState);
        Assert.Single(attempt.Failures);
        Assert.Equal("TEST_FAILURE", attempt.Failures[0].Category);

        var evidence = Assert.Single(attempt.Evidence);
        Assert.Equal(attempt.Steps[0].Id, evidence.StepResultId);
        Assert.True(evidenceStore.VerifyIntegrity(evidence.FilePath, evidence.FileHash));

        // Verify log file was written and contains zero secrets
        var logFile = Assert.Single(Directory.GetFiles(_logDir, "tcs-automation-*.log"));
        var logText = File.ReadAllText(logFile);
        Assert.Contains("run-trace", logText);
        Assert.DoesNotContain("InlineSecret", logText);
        Assert.DoesNotContain("FieldSecret", logText);
    }

    [Fact]
    public async Task ExecutionEngine_EvidenceFailureAndLoggerFailure_NeverAlterStepOutcome()
    {
        var engine = new TestExecutionEngine(
            new SqliteExecutionStore(_db),
            TimeProvider.System,
            new LocalFileEvidenceStore(_evidenceDir),
            new SqliteEvidenceMetadataStore(_db),
            new ThrowingExecutionLogger());

        var prep = BuildPreparationData("run-ev-fail", 2, "{\"username\":\"bob\"}");
        engine.CreateDraft(prep);
        engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows, "win-1.0");
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));
        adapter.NextEvidenceResult = new EvidenceCaptureResult(false, null, new FailureInfo(FailureCategoryHint.AutomationFailure, "No screen"));

        var summary = await engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunOutcome.Pass, summary.FinalOutcome);
        Assert.Equal(ExecutionAttemptStatus.Pass, summary.Attempts[0].Status);

        // Even when screenshot capture fails on a FAIL step, the FAIL outcome is preserved
        var failPrep = BuildPreparationData("run-ev-fail-2", 3, "{\"username\":\"bob\"}");
        engine.CreateDraft(failPrep);
        engine.ValidateRun(TestRunStatus.Draft, failPrep.TestRunId, false, "[]");
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Mismatch, true, 5, "Bad"));

        var failSummary = await engine.ExecuteAsync(
            failPrep,
            adapter,
            new ConnectionInfo(),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-strong", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunOutcome.Fail, failSummary.FinalOutcome);
        Assert.Equal(ExecutionAttemptStatus.Fail, failSummary.Attempts[0].Status);

        using var uow = new SqliteUnitOfWork(_db);
        Assert.Empty(new EvidenceRepository(uow.Connection).ListByTestRun("run-ev-fail-2"));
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
            VALUES ('atc-1', 'tcs-rev-1', 'ATC-001', 1, 'Verify Login', 'tester');
            INSERT INTO atc_datasets (id, atc_revision_id, dataset_key, name, parameters, revision_number)
            VALUES ('ds-1', 'atc-1', 'DS-01', 'Login Data', '{"username":"alice"}', 1);
            INSERT INTO object_mappings (id, project_id, atc_key, logical_object_key, adapter_type)
            VALUES ('map-1', 'proj-1', 'ATC-001', 'lbl_status', 'WINDOWS');
            INSERT INTO mapping_revisions (id, mapping_id, revision_number, target_locator, identification_method, confidence_state)
            VALUES ('map-rev-strong', 'map-1', 1, '{"id":"txtStatus"}', 'UIA3', 'STRONG');
            """);
    }

    private static TestRunPreparationData BuildPreparationData(string runId, int runNumber, string datasetJson) =>
        new(
            runId,
            "proj-1",
            $"Run-{runId}",
            runNumber,
            AdapterType.Windows,
            FailureContinuationPolicy.Stop,
            "tester",
            new ConfigurationSnapshotData(
                null, null, null, "SM1.exe", "2.4.1", "{\"host\":\"local\"}",
                AdapterType.Windows, null, null,
                [new ModuleSnapshotData(null, "Card-1", "1.10", "HARDWARE")]),
            [
                new ExecutionAtcSelection(
                    "atc-1", "ATC-001", 1,
                    [new ExecutionDatasetSelection("ds-1", false, datasetJson, 1)],
                    [new ExecutionStepDefinition(1, "VerifyText", "lbl_status", null, "Ready", 5000)])
            ]);

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    private sealed class ThrowingExecutionLogger : IExecutionLogger
    {
        public void Log(Tcs.Core.Diagnostics.LogEventLevel level, string messageTemplate, IReadOnlyDictionary<string, string?>? properties = null)
            => throw new IOException("Simulated log sink failure");
    }
}
