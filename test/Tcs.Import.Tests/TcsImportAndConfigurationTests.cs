using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ClosedXML.Excel;
using Dapper;
using Microsoft.Data.Sqlite;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Abstractions.Testing;
using Tcs.Application.Execution;
using Tcs.Application.Import;
using Tcs.Core.Configuration;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Core.Persistence;
using Tcs.Data.Models;
using Tcs.Data.Repositories;
using Tcs.Data.Sqlite;
using Tcs.Infrastructure.Import;
using Xunit;

namespace Tcs.Import.Tests;

public class TcsImportAndConfigurationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SqliteDatabase _db;
    private readonly SqliteTcsImportStore _importStore;
    private readonly SqliteTestConfigurationStore _configStore;
    private readonly ClosedXmlTcsWorkbookParser _parser;
    private readonly TcsImportService _service;
    private readonly TcsTemplateDefinition _defaultTemplate;
    private readonly string _templateRevisionId;

    public TcsImportAndConfigurationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tcs_m7_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "tcs.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
        _db = new SqliteDatabase(connStr);
        new SqliteSchemaMigrator(_db).Migrate();

        using (var uow = new SqliteUnitOfWork(_db))
        {
            new ProjectRepository(uow.Connection).Insert(new ProjectRecord
            {
                Id = "proj-1",
                ProjectCode = "SM1",
                Name = "SM1 Verification",
                CreatedBy = "tester"
            });
        }

        _importStore = new SqliteTcsImportStore(_db);
        _configStore = new SqliteTestConfigurationStore(_db);
        _parser = new ClosedXmlTcsWorkbookParser();
        _service = new TcsImportService(_parser, _importStore, _configStore);

        _defaultTemplate = TcsTemplateDefinition.CreateDefault("TCS");
        _importStore.CreateTemplate(new TcsTemplateEntity("tpl-1", "proj-1", "Standard TCS Template"));
        _templateRevisionId = _importStore.CreateTemplateRevision(
            "tpl-1",
            JsonSerializer.Serialize(_defaultTemplate),
            "tester",
            "Initial baseline template").Id;

        _importStore.CreateDocument(new TcsDocument("doc-a", "proj-1", "TCS-UI", "UI Spec", "tester"));
        _importStore.CreateDocument(new TcsDocument("doc-b", "proj-1", "TCS-HW", "Hardware Spec", "tester"));
    }

    [Fact]
    public void ImportWorkbook_ValidWorkbook_PersistsRowsHashAndRawJson()
    {
        using var stream = BuildWorkbookStream(ws =>
        {
            WriteDefaultHeader(ws, extraColumn: "Reviewer Note");
            ws.Cell(2, 1).Value = "TC-001";
            ws.Cell(2, 2).Value = "REQ-10";
            ws.Cell(2, 3).Value = "Verify login";
            ws.Cell(2, 4).Value = "Check valid login";
            ws.Cell(2, 5).Value = "Nominal";
            ws.Cell(2, 6).Value = "user=alice";
            ws.Cell(2, 7).Value = "Dashboard shown";
            ws.Cell(2, 8).Value = "";
            ws.Cell(2, 9).Value = "Keep custom column";
            // Row 3 intentionally blank -> skipped
            ws.Cell(4, 1).Value = "TC-002";
            ws.Cell(4, 2).Value = "REQ-11";
            ws.Cell(4, 3).Value = "Verify logout";
            ws.Cell(4, 7).Value = "Login screen shown";
        });

        var result = _service.ImportWorkbook("doc-a", _templateRevisionId, stream, "ui_v1.xlsx", "tester");

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.ImportedRowCount);
        Assert.Equal(1, result.CreatedRevision!.RevisionNumber);
        Assert.Equal(64, result.CreatedRevision.SourceFileHash.Length);
        Assert.Equal(_templateRevisionId, result.CreatedRevision.TemplateRevisionId);

        var items = _importStore.ListItemsByRevision(result.CreatedRevision.Id);
        Assert.Equal(2, items.Count);
        Assert.Equal("TC-001", items[0].TcsKey);
        Assert.Equal(2, items[0].SourceRowNumber);
        Assert.Equal("REQ-10", items[0].RequirementRefs);
        Assert.Contains("Keep custom column", items[0].RawRowJson);
        Assert.Equal(4, items[1].SourceRowNumber);
    }

    [Fact]
    public void ImportWorkbook_InvalidFormatAndCorruptFile_RejectedWithActionableDiagnostics()
    {
        using var csvStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("a,b,c"));
        var csvResult = _service.ImportWorkbook("doc-a", _templateRevisionId, csvStream, "legacy.csv", "tester");
        Assert.False(csvResult.Succeeded);
        Assert.Contains(csvResult.Diagnostics, d => d.Code == "UNSUPPORTED_FORMAT");

        using var corruptStream = new MemoryStream([0x01, 0x02, 0x03, 0x04]);
        var corruptResult = _service.ImportWorkbook("doc-a", _templateRevisionId, corruptStream, "broken.xlsx", "tester");
        Assert.False(corruptResult.Succeeded);
        Assert.Contains(corruptResult.Diagnostics, d => d.Code == "INVALID_WORKBOOK");
        Assert.Empty(_importStore.ListRevisionsByDocument("doc-a"));
    }

    [Fact]
    public void ImportWorkbook_MissingWorksheetOrColumn_RejectedWithoutPersistingRevision()
    {
        using var missingSheet = BuildWorkbookStream(ws => ws.Cell(1, 1).Value = "Test Case ID", sheetName: "WrongSheet");
        var wsResult = _service.ImportWorkbook("doc-a", _templateRevisionId, missingSheet, "bad_ws.xlsx", "tester");
        Assert.False(wsResult.Succeeded);
        Assert.Contains(wsResult.Diagnostics, d => d.Code == "MISSING_WORKSHEET" && d.SheetName == "TCS");

        using var missingCol = BuildWorkbookStream(ws =>
        {
            ws.Cell(1, 1).Value = "Test Case ID";
            ws.Cell(1, 2).Value = "Description";
            ws.Cell(2, 1).Value = "TC-001";
            ws.Cell(2, 2).Value = "No title column";
        });
        var colResult = _service.ImportWorkbook("doc-a", _templateRevisionId, missingCol, "bad_col.xlsx", "tester");
        Assert.False(colResult.Succeeded);
        Assert.Contains(colResult.Diagnostics, d => d.Code == "MISSING_COLUMN" && d.ColumnName == "Title");
        Assert.Empty(_importStore.ListRevisionsByDocument("doc-a"));
    }

    [Fact]
    public void ImportWorkbook_MissingValuesAndDuplicateKeys_ReportsExactRowsAndAbortsAtomically()
    {
        using var stream = BuildWorkbookStream(ws =>
        {
            WriteDefaultHeader(ws);
            ws.Cell(2, 1).Value = "TC-001";
            ws.Cell(2, 3).Value = "First valid row";

            // Row 3: missing Title
            ws.Cell(3, 1).Value = "TC-002";
            ws.Cell(3, 3).Value = "";

            // Row 4: duplicate TC-001 (case-insensitive)
            ws.Cell(4, 1).Value = "tc-001";
            ws.Cell(4, 3).Value = "Duplicate key";
        });

        var result = _service.ImportWorkbook("doc-a", _templateRevisionId, stream, "bad_rows.xlsx", "tester");

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == "MISSING_REQUIRED_VALUE" && d.RowNumber == 3 && d.ColumnName == "Title");
        Assert.Contains(result.Diagnostics, d => d.Code == "DUPLICATE_TCS_KEY" && d.RowNumber == 4);
        Assert.Empty(_importStore.ListRevisionsByDocument("doc-a"));
    }

    [Fact]
    public void ImportWorkbook_IndependentDocuments_MaintainSeparateSequentialRevisions()
    {
        using var a1 = BuildSingleRowWorkbook("TC-A1", "UI v1");
        using var a2 = BuildSingleRowWorkbook("TC-A1", "UI v2 updated");
        using var b1 = BuildSingleRowWorkbook("TC-B1", "HW v1");

        var revA1 = _service.ImportWorkbook("doc-a", _templateRevisionId, a1, "ui_v1.xlsx", "tester");
        var revA2 = _service.ImportWorkbook("doc-a", _templateRevisionId, a2, "ui_v2.xlsx", "tester");
        var revB1 = _service.ImportWorkbook("doc-b", _templateRevisionId, b1, "hw_v1.xlsx", "tester");

        Assert.True(revA1.Succeeded && revA2.Succeeded && revB1.Succeeded);
        Assert.Equal(1, revA1.CreatedRevision!.RevisionNumber);
        Assert.Equal(2, revA2.CreatedRevision!.RevisionNumber);
        Assert.Equal(1, revB1.CreatedRevision!.RevisionNumber);

        // Historical revision #1 stays intact and unchanged
        var a1Items = _importStore.ListItemsByRevision(revA1.CreatedRevision.Id);
        var a2Items = _importStore.ListItemsByRevision(revA2.CreatedRevision.Id);
        Assert.Equal("UI v1", Assert.Single(a1Items).Title);
        Assert.Equal("UI v2 updated", Assert.Single(a2Items).Title);

        // Template revision series remains independent (only 1 template revision created)
        var latestTpl = _importStore.GetLatestTemplateRevision("tpl-1")!;
        Assert.Equal(1, latestTpl.RevisionNumber);
    }

    [Fact]
    public async Task RepresentativeWorkbook_ToAtcAndConfiguration_ExecutesEndToEnd()
    {
        // Import a representative 25-row V&V workbook
        using var wb = BuildWorkbookStream(ws =>
        {
            WriteDefaultHeader(ws, extraColumn: "Subsystem");
            for (var i = 1; i <= 25; i++)
            {
                var r = i + 1;
                ws.Cell(r, 1).Value = $"TCS-SM1-{i:000}";
                ws.Cell(r, 2).Value = $"ASRS-{i:000}";
                ws.Cell(r, 3).Value = $"Verify subsystem function {i}";
                ws.Cell(r, 4).Value = $"Functional verification case {i}";
                ws.Cell(r, 5).Value = i % 2 == 0 ? "Boundary" : "Nominal";
                ws.Cell(r, 6).Value = $"mode={i}";
                ws.Cell(r, 7).Value = "Ready";
                ws.Cell(r, 8).Value = "";
                ws.Cell(r, 9).Value = i <= 12 ? "UI" : "Controller";
            }
        });

        var importResult = _service.ImportWorkbook("doc-a", _templateRevisionId, wb, "sm1_vv_spec.xlsx", "tester");
        Assert.True(importResult.Succeeded);
        Assert.Equal(25, importResult.ImportedRowCount);

        var importedItem = _importStore.ListItemsByRevision(importResult.CreatedRevision!.Id).First();

        // Create ATC linked back to the imported TCS revision and item, with steps & 2 datasets
        _importStore.CreateAtcRevision(new AtcCreateRequest(
            "atc-1",
            importResult.CreatedRevision.Id,
            importedItem.Id,
            "ATC-SM1-001",
            importedItem.Title,
            "tester",
            [
                new AtcStepDefinition("s-1", 1, "VerifyText", "lbl_status", null, "Ready", 5000, "Verify status text")
            ],
            [
                new AtcDatasetDefinition("ds-1", "DS-01", "Nominal A", "{\"expected\":\"Ready\"}"),
                new AtcDatasetDefinition("ds-2", "DS-02", "Nominal B", "{\"expected\":\"Ready\"}")
            ],
            Objective: importedItem.Description,
            ExpectedResult: importedItem.ExpectedResult));

        // Create reusable Test Configuration with application, hierarchical modules, and target
        _configStore.CreateApplication(new ApplicationEntity("app-1", "proj-1", "SM1", "SM1.exe"));
        _configStore.CreateApplicationVersion(new ApplicationVersionEntity("av-1", "app-1", "2.4.1", "b102"));
        _configStore.CreateModule(new ModuleEntity("mod-ctrl", "proj-1", "Controller", "CTRL", ModuleType.Hardware));
        _configStore.CreateModule(new ModuleEntity("mod-fw", "proj-1", "Bootloader", "BOOT", ModuleType.Firmware, ParentModuleId: "mod-ctrl"));
        _configStore.CreateModuleVersion(new ModuleVersionEntity("mv-ctrl", "mod-ctrl", "1.10"));
        _configStore.CreateModuleVersion(new ModuleVersionEntity("mv-fw", "mod-fw", "3.04"));
        _configStore.CreateTarget(new TargetEntity("tgt-1", "proj-1", "Bench-1", "WINDOWS_PC", HostIdentifier: "localhost"));

        _configStore.CreateTestConfiguration(new TestConfigurationEntity(
            "cfg-1",
            "proj-1",
            "SM1-Bench-Config",
            "app-1",
            "av-1",
            "tgt-1",
            AdapterType.Windows,
            [
                new TestConfigurationModuleSelection("mod-ctrl", "mv-ctrl", "MAIN"),
                new TestConfigurationModuleSelection("mod-fw", "mv-fw", "FIRMWARE")
            ]));

        // Feed prepared configuration + ATC/datasets straight into TestExecutionEngine
        var prep = _service.PrepareTestRunFromConfiguration(
            "run-m7",
            "cfg-1",
            "Round-M7",
            1,
            FailureContinuationPolicy.Stop,
            "tester",
            [("atc-1", null)]);

        var execStore = new SqliteExecutionStore(_db);
        var engine = new TestExecutionEngine(execStore);
        engine.CreateDraft(prep);
        engine.ValidateRun(TestRunStatus.Draft, prep.TestRunId, false, "[]");

        var adapter = new MockTestTargetAdapter(AdapterKind.Windows, "mock-win-1.0");
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));
        adapter.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 5, "Ready"));

        using (var seedUow = new SqliteUnitOfWork(_db))
        {
            seedUow.Connection.Execute("""
                INSERT INTO object_mappings (id, project_id, atc_key, logical_object_key, adapter_type)
                VALUES ('map-1', 'proj-1', 'ATC-SM1-001', 'lbl_status', 'WINDOWS');
                INSERT INTO mapping_revisions (id, mapping_id, revision_number, target_locator, identification_method, confidence_state)
                VALUES ('map-rev-1', 'map-1', 1, '{}', 'UIA3', 'STRONG');
                """);
        }

        var summary = await engine.ExecuteAsync(
            prep,
            adapter,
            new ConnectionInfo(HostIdentifier: "localhost"),
            new ApplicationInfo("SM1.exe"),
            PreparationMode.AlreadyRunning,
            (_, _) => new ResolvedStepMapping("map-1", "map-rev-1", "{}", "UIA3", MappingConfidenceState.Strong));

        Assert.Equal(TestRunStatus.Completed, summary.FinalStatus);
        Assert.Equal(TestRunOutcome.Pass, summary.FinalOutcome);
        Assert.Equal(2, summary.Attempts.Count);
        Assert.All(summary.Attempts, a => Assert.Equal(ExecutionAttemptStatus.Pass, a.Status));

        // Verify frozen configuration snapshot + module snapshots + ATC-to-TCS traceability
        using var uow = new SqliteUnitOfWork(_db);
        var trace = new ResultHistoryRepository(uow.Connection).GetTestRunTrace("run-m7");
        Assert.NotNull(trace);
        Assert.Equal("SM1", trace!.ConfigurationSnapshot!.ApplicationName);
        Assert.Equal("2.4.1", trace.ConfigurationSnapshot.ApplicationVersion);
        Assert.Equal(2, trace.ConfigurationSnapshot.Modules.Count);

        var tcsDocId = uow.Connection.QuerySingle<string>("""
            SELECT r.tcs_document_id
            FROM atc_revisions a
            JOIN tcs_revisions r ON r.id = a.tcs_revision_id
            WHERE a.id = 'atc-1';
            """);
        Assert.Equal("doc-a", tcsDocId);
    }

    private static MemoryStream BuildSingleRowWorkbook(string key, string title) =>
        BuildWorkbookStream(ws =>
        {
            WriteDefaultHeader(ws);
            ws.Cell(2, 1).Value = key;
            ws.Cell(2, 3).Value = title;
        });

    private static MemoryStream BuildWorkbookStream(Action<IXLWorksheet> populate, string sheetName = "TCS")
    {
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(sheetName);
        populate(worksheet);

        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }

    private static void WriteDefaultHeader(IXLWorksheet ws, string? extraColumn = null)
    {
        ws.Cell(1, 1).Value = "Test Case ID";
        ws.Cell(1, 2).Value = "Requirement ID";
        ws.Cell(1, 3).Value = "Title";
        ws.Cell(1, 4).Value = "Description";
        ws.Cell(1, 5).Value = "Scenario";
        ws.Cell(1, 6).Value = "Inputs";
        ws.Cell(1, 7).Value = "Expected Result";
        ws.Cell(1, 8).Value = "Observed Result";
        if (extraColumn is not null)
        {
            ws.Cell(1, 9).Value = extraColumn;
        }
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
