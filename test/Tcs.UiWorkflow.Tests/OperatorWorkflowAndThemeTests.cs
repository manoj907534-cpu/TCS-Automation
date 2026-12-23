using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using ClosedXML.Excel;
using Tcs.Application.Execution;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Infrastructure.Composition;

namespace Tcs.UiWorkflow.Tests;

public sealed class OperatorWorkflowAndThemeTests : IDisposable
{
    private readonly string _tempDir;

    public OperatorWorkflowAndThemeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tcs-ui-workflow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races on Windows file handles.
        }
    }

    [Fact]
    public async Task PrimaryOperatorWorkflow_ImportValidateExecuteAndInspectEvidence_SucceedsEndToEnd()
    {
        using var context = TcsWorkspaceContext.Initialize(_tempDir);
        var wf = context.WorkflowService;

        var project = wf.CreateProject("PRJ-UI", "Operator Console Smoke", "M8 smoke test", "tester");
        var template = wf.CreateDefaultTemplate(project.Id, "Default Template", "tester");
        var document = wf.CreateDocument(project.Id, "TCS-MAIN", "Main Feature TCS", null, "tester");

        var xlsxPath = CreateSyntheticWorkbook("valid.xlsx");
        var importResult = wf.ImportWorkbook(document.Id, template.LatestRevisionId, xlsxPath, "tester");
        Assert.True(importResult.Succeeded);
        Assert.NotNull(importResult.CreatedRevision);
        Assert.Equal(2, importResult.ImportedRowCount);

        var items = wf.ListItems(importResult.CreatedRevision!.Id);
        Assert.Equal(2, items.Count);

        var atc = wf.CreateAtcFromTcsItem(
            importResult.CreatedRevision.Id,
            items[0].Id,
            "ATC-001",
            items[0].Title,
            "tester",
            datasets:
            [
                new AtcDatasetDefinition(
                    Guid.NewGuid().ToString("N"),
                    "DS-SECRET",
                    "Default Credentials",
                    "{\"username\":\"operator\",\"password\":\"super-secret-value\"}")
            ]);

        var config = wf.CreateQuickConfiguration(
            project.Id,
            "Windows Smoke Config",
            "SampleApp",
            "2.0.0",
            "Local PC",
            AdapterType.Windows);

        // Pass run
        var passSession = wf.CreateDraftRun(
            project.Id,
            config.Id,
            "Pass Smoke Run",
            FailureContinuationPolicy.Continue,
            "tester",
            [atc.Id]);
        Assert.Equal(TestRunStatus.Draft, passSession.CurrentStatus);

        passSession = wf.ValidateDraftRun(passSession);
        Assert.Equal(TestRunStatus.Ready, passSession.CurrentStatus);
        Assert.NotEmpty(wf.ListValidations(passSession.PreparationData.TestRunId));

        var passSummary = await wf.ExecuteWithMockAdapterAsync(passSession, new ExecutionControl());
        Assert.Equal(TestRunStatus.Completed, passSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Pass, passSummary.FinalOutcome);

        // Failed run -> captures failure & screenshot evidence
        var failSession = wf.CreateDraftRun(
            project.Id,
            config.Id,
            "Fail Smoke Run",
            FailureContinuationPolicy.Continue,
            "tester",
            [atc.Id]);
        failSession = wf.ValidateDraftRun(failSession);
        Assert.Equal(TestRunStatus.Ready, failSession.CurrentStatus);

        var failSummary = await wf.ExecuteWithMockAdapterAsync(
            failSession,
            new ExecutionControl(),
            simulateFailureOnFirstStep: true);
        Assert.Equal(TestRunStatus.Completed, failSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Fail, failSummary.FinalOutcome);

        var runs = wf.ListTestRuns(project.Id);
        Assert.Equal(2, runs.Count);

        var trace = wf.GetTestRunTrace(failSummary.TestRunId, maskSensitiveValues: true);
        Assert.NotNull(trace);
        Assert.NotNull(trace!.ConfigurationSnapshot);
        Assert.Single(trace.Attempts);

        var attempt = trace.Attempts[0];
        Assert.NotNull(attempt.MaskedDatasetSnapshot);
        Assert.DoesNotContain("super-secret-value", attempt.MaskedDatasetSnapshot!, StringComparison.Ordinal);
        Assert.NotEmpty(attempt.Steps);
        Assert.NotEmpty(attempt.Failures);
        Assert.NotEmpty(attempt.Evidence);

        var evidence = attempt.Evidence[0];
        Assert.True(wf.VerifyEvidenceIntegrity(evidence.RelativeFilePath, evidence.FileHash));
        Assert.NotEmpty(wf.ReadEvidenceBytes(evidence.RelativeFilePath));
    }

    [Fact]
    public void ValidateDraftRun_RejectsAtcWithNoSteps_WithBlockingFinding()
    {
        using var context = TcsWorkspaceContext.Initialize(_tempDir);
        var wf = context.WorkflowService;

        var project = wf.CreateProject("PRJ-VAL", "Validation Test", null, "tester");
        var template = wf.CreateDefaultTemplate(project.Id, "Default Template", "tester");
        var document = wf.CreateDocument(project.Id, "TCS-VAL", "Validation Doc", null, "tester");
        var xlsxPath = CreateSyntheticWorkbook("val.xlsx");
        var importResult = wf.ImportWorkbook(document.Id, template.LatestRevisionId, xlsxPath, "tester");
        Assert.True(importResult.Succeeded);

        var config = wf.CreateQuickConfiguration(
            project.Id,
            "Val Config",
            "SampleApp",
            "1.0.0",
            "Local PC",
            AdapterType.Windows);

        var database = new Tcs.Data.Sqlite.SqliteDatabase($"Data Source={context.DatabasePath};");
        var importStore = new Tcs.Data.Sqlite.SqliteTcsImportStore(database);
        var items = wf.ListItems(importResult.CreatedRevision!.Id);
        var emptyAtc = importStore.CreateAtcRevision(new AtcCreateRequest(
            Guid.NewGuid().ToString("N"),
            importResult.CreatedRevision.Id,
            items[0].Id,
            "ATC-EMPTY",
            "Empty ATC",
            "tester",
            [],
            []));

        var session = wf.CreateDraftRun(
            project.Id,
            config.Id,
            "Empty ATC Run",
            FailureContinuationPolicy.Stop,
            "tester",
            [emptyAtc.Id]);

        var validated = wf.ValidateDraftRun(session);
        Assert.Equal(TestRunStatus.ValidationFailed, validated.CurrentStatus);
        Assert.Contains(validated.Findings, f => f.Severity == "ERROR" && f.Code == "ATC_NO_STEPS");

        var storedValidations = wf.ListValidations(session.PreparationData.TestRunId);
        Assert.Single(storedValidations);
        Assert.Equal(ValidationResult.Failed, storedValidations[0].Result);
        Assert.Contains("ATC_NO_STEPS", storedValidations[0].FindingsJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemeDictionaries_AreWellFormedAndHaveIdenticalKeys_AndCoverAllDynamicResources()
    {
        var repoRoot = FindRepoRoot();
        var uiDir = Path.Combine(repoRoot, "src", "Tcs.Ui");
        var themeDir = Path.Combine(uiDir, "Theme");

        var lightDoc = XDocument.Load(Path.Combine(themeDir, "LightTheme.xaml"));
        var darkDoc = XDocument.Load(Path.Combine(themeDir, "DarkTheme.xaml"));
        _ = XDocument.Load(Path.Combine(themeDir, "ControlStyles.xaml"));
        _ = XDocument.Load(Path.Combine(uiDir, "App.xaml"));
        _ = XDocument.Load(Path.Combine(uiDir, "MainWindow.xaml"));

        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var lightKeys = lightDoc.Root!.Elements().Select(e => e.Attribute(xNs + "Key")?.Value).Where(k => k is not null).ToHashSet(StringComparer.Ordinal)!;
        var darkKeys = darkDoc.Root!.Elements().Select(e => e.Attribute(xNs + "Key")?.Value).Where(k => k is not null).ToHashSet(StringComparer.Ordinal)!;

        Assert.NotEmpty(lightKeys);
        Assert.True(lightKeys.SetEquals(darkKeys),
            $"Theme key mismatch. Only in Light: [{string.Join(", ", lightKeys.Except(darkKeys))}]. Only in Dark: [{string.Join(", ", darkKeys.Except(lightKeys))}].");

        var regex = new Regex(@"\{DynamicResource\s+([A-Za-z0-9_]+)\}");
        var referencedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { Path.Combine(themeDir, "ControlStyles.xaml"), Path.Combine(uiDir, "MainWindow.xaml") })
        {
            var text = File.ReadAllText(file);
            foreach (Match match in regex.Matches(text))
            {
                referencedKeys.Add(match.Groups[1].Value);
            }
        }

        var missing = referencedKeys.Except(lightKeys).ToList();
        Assert.True(missing.Count == 0, $"DynamicResource key(s) missing from Light/Dark themes: {string.Join(", ", missing)}");
    }

    private string CreateSyntheticWorkbook(string fileName)
    {
        var path = Path.Combine(_tempDir, fileName);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("TCS");
        ws.Cell(1, 1).Value = "Test Case ID";
        ws.Cell(1, 2).Value = "Requirement ID";
        ws.Cell(1, 3).Value = "Title";
        ws.Cell(1, 4).Value = "Expected Result";

        ws.Cell(2, 1).Value = "TC-001";
        ws.Cell(2, 2).Value = "REQ-10";
        ws.Cell(2, 3).Value = "Confirm OK action";
        ws.Cell(2, 4).Value = "Dialog closes cleanly";

        ws.Cell(3, 1).Value = "TC-002";
        ws.Cell(3, 2).Value = "REQ-11";
        ws.Cell(3, 3).Value = "Verify status banner";
        ws.Cell(3, 4).Value = "Banner shows Ready";

        wb.SaveAs(path);
        return path;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TcsAutomation.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate TcsAutomation.sln from test output directory.");
    }
}
