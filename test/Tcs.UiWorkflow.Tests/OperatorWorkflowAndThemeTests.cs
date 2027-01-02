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

    [Fact]
    public void MainWindowBindings_DoNotUseTwoWayOnReadOnlyMainViewModelProperties()
    {
        var repoRoot = FindRepoRoot();
        var mainWindowPath = Path.Combine(repoRoot, "src", "Tcs.Ui", "MainWindow.xaml");
        var viewModelPath = Path.Combine(repoRoot, "src", "Tcs.Ui", "ViewModels", "MainViewModel.cs");

        var doc = XDocument.Load(mainWindowPath);
        var vmSource = File.ReadAllText(viewModelPath);

        var propertyWritability = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(vmSource, @"public\s+[\w<>\?\s\[\]]+\s+([A-Za-z0-9_]+)\s*=>"))
        {
            propertyWritability[match.Groups[1].Value] = false;
        }

        foreach (Match match in Regex.Matches(vmSource, @"public\s+[\w<>\?\s\[\]]+\s+([A-Za-z0-9_]+)\s*\{([^}]*)\}", RegexOptions.Singleline))
        {
            var propName = match.Groups[1].Value;
            var body = match.Groups[2].Value;
            var hasPublicSetter = Regex.IsMatch(body, @"(?<!private\s)(?<!protected\s)(?<!internal\s)\bset\b");
            propertyWritability[propName] = hasPublicSetter;
        }

        var twoWayDefaults = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["TextBox"] = ["Text"],
            ["CheckBox"] = ["IsChecked"],
            ["RadioButton"] = ["IsChecked"],
            ["ComboBox"] = ["SelectedItem", "SelectedIndex", "SelectedValue", "Text"],
            ["ListBox"] = ["SelectedItem", "SelectedIndex", "SelectedValue"],
            ["DataGrid"] = ["SelectedItem", "SelectedIndex", "SelectedValue"],
            ["TabControl"] = ["SelectedItem", "SelectedIndex", "SelectedValue"]
        };

        var bindingRegex = new Regex(@"^\{Binding\s+([^}]+)\}$");
        var violations = new List<string>();

        foreach (var element in doc.Descendants())
        {
            if (!twoWayDefaults.TryGetValue(element.Name.LocalName, out var attrs))
            {
                continue;
            }

            foreach (var attr in element.Attributes())
            {
                if (!attrs.Contains(attr.Name.LocalName))
                {
                    continue;
                }

                var m = bindingRegex.Match(attr.Value.Trim());
                if (!m.Success)
                {
                    continue;
                }

                var expr = m.Groups[1].Value;
                if (expr.Contains("Mode=OneWay", StringComparison.Ordinal) ||
                    expr.Contains("Mode=OneTime", StringComparison.Ordinal))
                {
                    continue;
                }

                var propName = expr.Split(',')[0].Trim();
                if (propertyWritability.TryGetValue(propName, out var writable) && !writable)
                {
                    violations.Add($"<{element.Name.LocalName} {attr.Name.LocalName}=\"{attr.Value}\"> targets read-only property '{propName}'.");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "TwoWay WPF binding(s) targeting read-only MainViewModel property:\n" + string.Join("\n", violations));
    }

    [Fact]
    public async Task WebExecutionWiring_PassesOptionsToAdapter_AndRejectsUnregisteredWindowsRealAdapter()
    {
        using var context = TcsWorkspaceContext.Initialize(_tempDir);
        var wf = context.WorkflowService;

        Assert.True(wf.HasRealAdapter(AdapterType.Web));
        Assert.False(wf.HasRealAdapter(AdapterType.Windows));
        Assert.False(wf.HasRealAdapter(AdapterType.EmbeddedLinuxQt));

        var project = wf.CreateProject("PRJ-WEB", "Web Wiring Test", null, "tester");
        var template = wf.CreateDefaultTemplate(project.Id, "Default Template", "tester");
        var doc = wf.CreateDocument(project.Id, "TCS-WEB", "Web TCS", null, "tester");
        var xlsxPath = CreateSyntheticWorkbook("web.xlsx");
        var importResult = wf.ImportWorkbook(doc.Id, template.LatestRevisionId, xlsxPath, "tester");
        var items = wf.ListItems(importResult.CreatedRevision!.Id);

        var atc = wf.CreateAtcFromTcsItem(
            importResult.CreatedRevision.Id,
            items[0].Id,
            "ATC-WEB-1",
            "Verify Web Page",
            "tester",
            [
                new AtcStepDefinition(
                    Guid.NewGuid().ToString("N"),
                    1,
                    "Click",
                    "#btn-go",
                    null,
                    "OK",
                    5000)
            ]);

        var webConfig = wf.CreateQuickConfiguration(project.Id, "Web Config", "MyWebApp", "1.0.0", "Browser", AdapterType.Web);
        var webSession = wf.CreateDraftRun(project.Id, webConfig.Id, "Web Wiring Run", FailureContinuationPolicy.Stop, "tester", [atc.Id]);
        webSession = wf.ValidateDraftRun(webSession);

        var recordingAdapter = new RecordingWebAdapter();
        var options = new Tcs.Application.Workspace.ExecutionOptions(
            UseRealAdapter: true,
            TargetUrl: "https://example.local/app",
            Browser: "firefox",
            Headless: false,
            CdpEndpointUrl: "http://127.0.0.1:9222",
            PreparationMode: Tcs.Adapters.Abstractions.PreparationMode.AlreadyRunning,
            TimeoutMs: 7500);

        var summary = await wf.ExecuteRunAsync(webSession, new ExecutionControl(), options, adapterOverride: recordingAdapter);
        Assert.Equal(TestRunStatus.Completed, summary.FinalStatus);
        Assert.Equal(TestRunOutcome.Pass, summary.FinalOutcome);
        Assert.Equal("https://example.local/app", recordingAdapter.LastConnection?.HostIdentifier);
        Assert.Equal("firefox", recordingAdapter.LastConnection?.Properties?["browser"]);
        Assert.Equal("false", recordingAdapter.LastConnection?.Properties?["headless"]);
        Assert.Equal("http://127.0.0.1:9222", recordingAdapter.LastConnection?.Properties?["cdpUrl"]);
        Assert.Equal("7500", recordingAdapter.LastConnection?.Properties?["timeoutMs"]);
        Assert.Equal("https://example.local/app", recordingAdapter.LastApplication?.ExecutablePath);
        Assert.Equal(Tcs.Adapters.Abstractions.PreparationMode.AlreadyRunning, recordingAdapter.LastPreparationMode);

        // Windows real adapter is not registered yet (M5 pending) -> clear NotSupportedException
        var winConfig = wf.CreateQuickConfiguration(project.Id, "Win Config", "WinApp", "1.0.0", "PC", AdapterType.Windows);
        var winSession = wf.CreateDraftRun(project.Id, winConfig.Id, "Win Real Attempt", FailureContinuationPolicy.Stop, "tester", [atc.Id]);
        winSession = wf.ValidateDraftRun(winSession);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            wf.ExecuteRunAsync(winSession, new ExecutionControl(), new Tcs.Application.Workspace.ExecutionOptions(UseRealAdapter: true)));
    }

    [Fact]
    public async Task LivePlaywrightWebWorkflow_ExecutesAgainstLocalHtmlPage_AndCapturesVerifiedScreenshot()
    {
        var browserExe = FindSystemChromeOrEdge();
        if (browserExe is null)
        {
            // No local Chrome/Edge binary found on this host; skip live browser check gracefully.
            return;
        }

        var htmlPath = Path.Combine(_tempDir, "test-page.html");
        File.WriteAllText(htmlPath, """
            <!DOCTYPE html>
            <html>
            <body>
              <input id="name-input" type="text" />
              <button id="greet-btn" onclick="document.getElementById('greeting').innerText = 'Hello, ' + document.getElementById('name-input').value + '!';">Greet</button>
              <div id="greeting">Waiting</div>
            </body>
            </html>
            """);
        var fileUrl = new Uri(htmlPath).AbsoluteUri;

        using var context = TcsWorkspaceContext.Initialize(_tempDir);
        var wf = context.WorkflowService;

        var project = wf.CreateProject("PRJ-LIVE-WEB", "Live Web Smoke", null, "tester");
        var template = wf.CreateDefaultTemplate(project.Id, "Default Template", "tester");
        var doc = wf.CreateDocument(project.Id, "TCS-LIVE", "Live Web TCS", null, "tester");
        var xlsxPath = CreateSyntheticWorkbook("live-web.xlsx");
        var importResult = wf.ImportWorkbook(doc.Id, template.LatestRevisionId, xlsxPath, "tester");
        var items = wf.ListItems(importResult.CreatedRevision!.Id);

        var passAtc = wf.CreateAtcFromTcsItem(
            importResult.CreatedRevision.Id,
            items[0].Id,
            "ATC-LIVE-PASS",
            "Greet Operator",
            "tester",
            [
                new AtcStepDefinition(Guid.NewGuid().ToString("N"), 1, "Type", "#name-input", "{\"value\":\"Operator\"}", null, 5000),
                new AtcStepDefinition(Guid.NewGuid().ToString("N"), 2, "Click", "#greet-btn", null, null, 5000),
                new AtcStepDefinition(Guid.NewGuid().ToString("N"), 3, "VerifyText", "#greeting", null, "Hello, Operator!", 5000),
                new AtcStepDefinition(Guid.NewGuid().ToString("N"), 4, "CaptureEvidence", null, null, null, 5000)
            ]);

        var failAtc = wf.CreateAtcFromTcsItem(
            importResult.CreatedRevision.Id,
            items[1].Id,
            "ATC-LIVE-FAIL",
            "Mismatch Greeting",
            "tester",
            [
                new AtcStepDefinition(Guid.NewGuid().ToString("N"), 1, "VerifyText", "#greeting", null, "Wrong Expected Text", 5000)
            ]);

        var config = wf.CreateQuickConfiguration(project.Id, "Live Chrome Config", "LocalHtml", "1.0.0", "Chrome", AdapterType.Web);
        var options = new Tcs.Application.Workspace.ExecutionOptions(
            UseRealAdapter: true,
            TargetUrl: fileUrl,
            Browser: "chromium",
            Headless: true,
            PreparationMode: Tcs.Adapters.Abstractions.PreparationMode.Automatic,
            TimeoutMs: 10_000,
            BrowserExecutablePath: browserExe);

        // 1. Live PASS flow
        var passSession = wf.ValidateDraftRun(wf.CreateDraftRun(project.Id, config.Id, "Live Pass", FailureContinuationPolicy.Continue, "tester", [passAtc.Id]));
        var passSummary = await wf.ExecuteRunAsync(passSession, new ExecutionControl(), options);
        Assert.Equal(TestRunStatus.Completed, passSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Pass, passSummary.FinalOutcome);

        // 2. Live FAIL flow -> verifies genuine mismatch + automatic failure PNG screenshot evidence
        var failSession = wf.ValidateDraftRun(wf.CreateDraftRun(project.Id, config.Id, "Live Fail", FailureContinuationPolicy.Continue, "tester", [failAtc.Id]));
        var failSummary = await wf.ExecuteRunAsync(failSession, new ExecutionControl(), options);
        Assert.Equal(TestRunStatus.Completed, failSummary.FinalStatus);
        Assert.Equal(TestRunOutcome.Fail, failSummary.FinalOutcome);

        var trace = wf.GetTestRunTrace(failSummary.TestRunId);
        Assert.NotNull(trace);
        var evidence = trace!.Attempts[0].Evidence;
        Assert.NotEmpty(evidence);
        Assert.True(wf.VerifyEvidenceIntegrity(evidence[0].RelativeFilePath, evidence[0].FileHash));
        var pngBytes = wf.ReadEvidenceBytes(evidence[0].RelativeFilePath);
        Assert.True(pngBytes.Length > 8 && pngBytes[0] == 0x89 && pngBytes[1] == 0x50 && pngBytes[2] == 0x4E && pngBytes[3] == 0x47);
    }

    private static string? FindSystemChromeOrEdge()
    {
        var candidates = new[]
        {
            "/usr/bin/google-chrome",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private sealed class RecordingWebAdapter : Tcs.Adapters.Abstractions.ITestTargetAdapter
    {
        public Tcs.Adapters.Abstractions.ConnectionInfo? LastConnection { get; private set; }
        public Tcs.Adapters.Abstractions.ApplicationInfo? LastApplication { get; private set; }
        public Tcs.Adapters.Abstractions.PreparationMode? LastPreparationMode { get; private set; }

        public Task<Tcs.Adapters.Abstractions.ConnectResult> ConnectAsync(Tcs.Adapters.Abstractions.ConnectionInfo connectionInfo, System.Threading.CancellationToken cancellationToken = default)
        {
            LastConnection = connectionInfo;
            return Task.FromResult(new Tcs.Adapters.Abstractions.ConnectResult(true, "recording-web"));
        }

        public Task<Tcs.Adapters.Abstractions.CapabilitySet> GetCapabilitiesAsync(System.Threading.CancellationToken cancellationToken = default) =>
            Task.FromResult(new Tcs.Adapters.Abstractions.CapabilitySet(
                Tcs.Adapters.Abstractions.AdapterKind.Web,
                new HashSet<Tcs.Adapters.Abstractions.ActionType>(Enum.GetValues<Tcs.Adapters.Abstractions.ActionType>()),
                true,
                true));

        public Task<Tcs.Adapters.Abstractions.PrepareResult> PrepareApplicationAsync(Tcs.Adapters.Abstractions.PreparationMode mode, Tcs.Adapters.Abstractions.ApplicationInfo applicationInfo, System.Threading.CancellationToken cancellationToken = default)
        {
            LastPreparationMode = mode;
            LastApplication = applicationInfo;
            return Task.FromResult(new Tcs.Adapters.Abstractions.PrepareResult(true));
        }

        public Task<Tcs.Adapters.Abstractions.IdentificationResult> IdentifyObjectAsync(string targetLocator, string identificationMethod, System.Threading.CancellationToken cancellationToken = default) =>
            Task.FromResult(new Tcs.Adapters.Abstractions.IdentificationResult(
                Tcs.Adapters.Abstractions.IdentificationOutcome.Found,
                new Tcs.Adapters.Abstractions.ObjectRef("el-1")));

        public Task<Tcs.Adapters.Abstractions.StepExecutionResult> ExecuteStepAsync(
            Tcs.Adapters.Abstractions.ActionType actionType,
            Tcs.Adapters.Abstractions.ObjectRef? objectRef,
            IReadOnlyDictionary<string, string>? parameters,
            string? expectedResult,
            TimeSpan timeout,
            System.Threading.CancellationToken cancellationToken = default) =>
            Task.FromResult(new Tcs.Adapters.Abstractions.StepExecutionResult(
                Tcs.Adapters.Abstractions.StepOutcome.Match,
                true,
                10,
                "OK"));

        public Task<Tcs.Adapters.Abstractions.EvidenceCaptureResult> CaptureEvidenceAsync(Tcs.Adapters.Abstractions.EvidenceType evidenceType, System.Threading.CancellationToken cancellationToken = default) =>
            Task.FromResult(new Tcs.Adapters.Abstractions.EvidenceCaptureResult(false));

        public Task<Tcs.Adapters.Abstractions.HealthStatus> CheckHealthAsync(System.Threading.CancellationToken cancellationToken = default) =>
            Task.FromResult(new Tcs.Adapters.Abstractions.HealthStatus(true));

        public void RequestCancel() { }

        public Task DisconnectAsync(System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;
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
