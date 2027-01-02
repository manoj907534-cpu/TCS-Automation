using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Windows;
using Tcs.Application.Execution;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Infrastructure.Composition;

namespace Tcs.Adapters.Windows.Tests;

[CollectionDefinition("WindowsUia3", DisableParallelization = true)]
public sealed class WindowsUia3CollectionDefinition
{
}

[Collection("WindowsUia3")]
public sealed class WindowsAdapterIntegrationTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task AutomaticLaunch_ExercisesIdentifyActionsVerificationsTimeoutCancelAndScreenshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var exePath = LocateSampleAppExecutable();
        Assert.True(File.Exists(exePath), $"SampleApp executable not found at '{exePath}'.");

        using var adapter = new WindowsUia3Adapter();
        var connect = await adapter.ConnectAsync(new ConnectionInfo(
            HostIdentifier: exePath,
            Properties: new Dictionary<string, string> { ["timeoutMs"] = "15000" }));
        Assert.True(connect.Connected, connect.Failure?.Message);

        var prep = await adapter.PrepareApplicationAsync(
            PreparationMode.Automatic,
            new ApplicationInfo("TCS Sample App", exePath));
        Assert.True(prep.Ready, prep.Failure?.Message);

        try
        {
            var health = await adapter.CheckHealthAsync();
            Assert.True(health.Healthy, health.Detail);

            // Identification: Found / Candidate / NotFound
            var nameBox = await adapter.IdentifyObjectAsync("automationId=input_name", "UIA3");
            Assert.Equal(IdentificationOutcome.Found, nameBox.Outcome);
            Assert.NotNull(nameBox.MatchedObjectRef);

            var greetBtn = await adapter.IdentifyObjectAsync("automationId=btn_greet", "UIA3");
            Assert.Equal(IdentificationOutcome.Found, greetBtn.Outcome);

            var statusLabel = await adapter.IdentifyObjectAsync("automationId=lbl_status", "UIA3");
            Assert.Equal(IdentificationOutcome.Found, statusLabel.Outcome);

            var duplicate = await adapter.IdentifyObjectAsync("name=DuplicateAction", "NAME");
            Assert.Equal(IdentificationOutcome.Candidate, duplicate.Outcome);
            Assert.NotNull(duplicate.CandidateDetails);

            var missing = await adapter.IdentifyObjectAsync("automationId=does_not_exist", "UIA3");
            Assert.Equal(IdentificationOutcome.NotFound, missing.Outcome);
            Assert.Equal(FailureCategoryHint.MappingException, missing.Failure?.CategoryHint);

            // Type + VerifyValue + Click + VerifyText (Match & Mismatch)
            var typeResult = await adapter.ExecuteStepAsync(
                ActionType.Type,
                nameBox.MatchedObjectRef,
                new Dictionary<string, string> { ["value"] = "FlaUI" },
                null,
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, typeResult.Outcome);
            Assert.True(typeResult.VerificationPerformed);

            var valueVerify = await adapter.ExecuteStepAsync(
                ActionType.VerifyValue,
                nameBox.MatchedObjectRef,
                null,
                "FlaUI",
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, valueVerify.Outcome);
            Assert.True(valueVerify.VerificationPerformed);

            var clickResult = await adapter.ExecuteStepAsync(
                ActionType.Click,
                greetBtn.MatchedObjectRef,
                null,
                null,
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, clickResult.Outcome);

            var textMatch = await adapter.ExecuteStepAsync(
                ActionType.VerifyText,
                statusLabel.MatchedObjectRef,
                null,
                "Hello, FlaUI!",
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, textMatch.Outcome);
            Assert.True(textMatch.VerificationPerformed);

            var textMismatch = await adapter.ExecuteStepAsync(
                ActionType.VerifyText,
                statusLabel.MatchedObjectRef,
                null,
                "Wrong Text",
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Mismatch, textMismatch.Outcome);
            Assert.True(textMismatch.VerificationPerformed);
            Assert.Equal(FailureCategoryHint.TestFailure, textMismatch.Failure?.CategoryHint);

            // Clear
            var clearResult = await adapter.ExecuteStepAsync(
                ActionType.Clear,
                nameBox.MatchedObjectRef,
                null,
                null,
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, clearResult.Outcome);

            // Check / Uncheck + VerifyState
            var agreeCheck = await adapter.IdentifyObjectAsync("automationId=chk_agree", "UIA3");
            Assert.Equal(IdentificationOutcome.Found, agreeCheck.Outcome);
            var checkResult = await adapter.ExecuteStepAsync(ActionType.Check, agreeCheck.MatchedObjectRef, null, null, TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, checkResult.Outcome);
            var checkedState = await adapter.ExecuteStepAsync(ActionType.VerifyState, agreeCheck.MatchedObjectRef, null, "checked", TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, checkedState.Outcome);

            var uncheckResult = await adapter.ExecuteStepAsync(ActionType.Uncheck, agreeCheck.MatchedObjectRef, null, null, TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, uncheckResult.Outcome);
            var uncheckedState = await adapter.ExecuteStepAsync(ActionType.VerifyState, agreeCheck.MatchedObjectRef, null, "unchecked", TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, uncheckedState.Outcome);

            // Disabled button VerifyState
            var disabledBtn = await adapter.IdentifyObjectAsync("automationId=btn_disabled", "UIA3");
            Assert.Equal(IdentificationOutcome.Found, disabledBtn.Outcome);
            var disabledState = await adapter.ExecuteStepAsync(ActionType.VerifyState, disabledBtn.MatchedObjectRef, null, "disabled", TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, disabledState.Outcome);

            // ComboBox Select
            var combo = await adapter.IdentifyObjectAsync("automationId=cmb_option", "UIA3");
            var optionLabel = await adapter.IdentifyObjectAsync("automationId=lbl_option", "UIA3");
            var selectResult = await adapter.ExecuteStepAsync(
                ActionType.Select,
                combo.MatchedObjectRef,
                new Dictionary<string, string> { ["value"] = "Beta" },
                null,
                TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, selectResult.Outcome);
            var optionVerify = await adapter.ExecuteStepAsync(ActionType.VerifyText, optionLabel.MatchedObjectRef, null, "Beta", TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, optionVerify.Outcome);

            // WaitForText succeeds after delayed reveal
            var delayedBtn = await adapter.IdentifyObjectAsync("automationId=btn_delayed", "UIA3");
            await adapter.ExecuteStepAsync(ActionType.Click, delayedBtn.MatchedObjectRef, null, null, TimeSpan.FromSeconds(5));
            var waitText = await adapter.ExecuteStepAsync(
                ActionType.WaitForText,
                null,
                new Dictionary<string, string> { ["text"] = "Revealed!" },
                "Revealed!",
                TimeSpan.FromSeconds(4));
            Assert.Equal(StepOutcome.Match, waitText.Outcome);
            Assert.True(waitText.VerificationPerformed);

            // Timeout MUST return TimedOutUnverified with VerificationPerformed = false (Contract Sec 6.3)
            var timedOut = await adapter.ExecuteStepAsync(
                ActionType.WaitForText,
                null,
                new Dictionary<string, string> { ["text"] = "NEVER_APPEARS_12345" },
                "NEVER_APPEARS_12345",
                TimeSpan.FromMilliseconds(350));
            Assert.Equal(StepOutcome.TimedOutUnverified, timedOut.Outcome);
            Assert.False(timedOut.VerificationPerformed);

            // VerifyExists + VerifyVisible
            var exists = await adapter.ExecuteStepAsync(ActionType.VerifyExists, greetBtn.MatchedObjectRef, null, null, TimeSpan.FromSeconds(2));
            Assert.Equal(StepOutcome.Match, exists.Outcome);
            var visible = await adapter.ExecuteStepAsync(ActionType.VerifyVisible, greetBtn.MatchedObjectRef, null, null, TimeSpan.FromSeconds(2));
            Assert.Equal(StepOutcome.Match, visible.Outcome);

            // Screenshot evidence capture (valid PNG bytes)
            var shot = await adapter.CaptureEvidenceAsync(EvidenceType.Screenshot);
            Assert.True(shot.Captured, shot.Failure?.Message);
            Assert.NotNull(shot.FileBytes);
            Assert.True(shot.FileBytes!.Length > 8);
            Assert.True(shot.FileBytes.Take(8).SequenceEqual(PngSignature), "Captured screenshot must be a valid PNG.");

            // Cancellation respected at step boundary (Contract Sec 9.2)
            adapter.RequestCancel();
            var canceled = await adapter.ExecuteStepAsync(ActionType.VerifyExists, greetBtn.MatchedObjectRef, null, null, TimeSpan.FromSeconds(2));
            Assert.Equal(StepOutcome.AdapterError, canceled.Outcome);
            Assert.False(canceled.VerificationPerformed);
            Assert.Equal("WIN_CANCELED", canceled.Failure?.Code);
        }
        finally
        {
            await adapter.DisconnectAsync();
        }
    }

    [Fact]
    public async Task AlreadyRunningAttach_AndTargetReconnect_WorkAgainstExternalProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var exePath = LocateSampleAppExecutable();
        Assert.True(File.Exists(exePath), $"SampleApp executable not found at '{exePath}'.");

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false
        });
        Assert.NotNull(process);

        try
        {
            // Give WPF sample app a moment to expose its main window handle.
            var deadline = Stopwatch.StartNew();
            while (process!.MainWindowHandle == IntPtr.Zero && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(100);
                process.Refresh();
            }

            using var adapter = new WindowsUia3Adapter();
            var connect = await adapter.ConnectAsync(new ConnectionInfo(
                Properties: new Dictionary<string, string>
                {
                    ["processId"] = process.Id.ToString(),
                    ["timeoutMs"] = "10000"
                }));
            Assert.True(connect.Connected, connect.Failure?.Message);

            var prep = await adapter.PrepareApplicationAsync(
                PreparationMode.AlreadyRunning,
                new ApplicationInfo("TCS Sample App"));
            Assert.True(prep.Ready, prep.Failure?.Message);

            var health = await adapter.CheckHealthAsync();
            Assert.True(health.Healthy, health.Detail);

            var reconnect = await adapter.ExecuteStepAsync(
                ActionType.TargetReconnect,
                null,
                null,
                null,
                TimeSpan.FromSeconds(10));
            Assert.Equal(StepOutcome.Match, reconnect.Outcome);

            var status = await adapter.IdentifyObjectAsync("automationId=lbl_status", "UIA3");
            Assert.Equal(IdentificationOutcome.Found, status.Outcome);
            var verify = await adapter.ExecuteStepAsync(ActionType.VerifyText, status.MatchedObjectRef, null, "Ready", TimeSpan.FromSeconds(5));
            Assert.Equal(StepOutcome.Match, verify.Outcome);

            // Disconnect must NOT close an attached externally launched process.
            await adapter.DisconnectAsync();
            process.Refresh();
            Assert.False(process.HasExited);
        }
        finally
        {
            try
            {
                if (!process!.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // Best-effort cleanup of test helper process.
            }
        }
    }

    [Fact]
    public async Task EndToEndWorkflow_RunsRealWindowsAdapterThroughExecutionEngine_AndPersistsEvidence()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var exePath = LocateSampleAppExecutable();
        Assert.True(File.Exists(exePath), $"SampleApp executable not found at '{exePath}'.");

        var tempDir = Path.Combine(Path.GetTempPath(), $"tcs-win-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var context = TcsWorkspaceContext.Initialize(tempDir);
            var wf = context.WorkflowService;

            var project = wf.CreateProject("PRJ-WIN", "Windows E2E Test", null, "tester");
            var template = wf.CreateDefaultTemplate(project.Id, "Default Template", "tester");
            var doc = wf.CreateDocument(project.Id, "TCS-WIN", "Windows TCS", null, "tester");

            var database = new Tcs.Data.Sqlite.SqliteDatabase($"Data Source={context.DatabasePath};");
            var importStore = new Tcs.Data.Sqlite.SqliteTcsImportStore(database);
            var revision = importStore.SaveTcsRevisionWithItems(
                doc.Id,
                template.LatestRevisionId,
                "synthetic-win.xlsx",
                "0000000000000000000000000000000000000000000000000000000000000000",
                "tester",
                [
                    new ImportedTcsRow(
                        SourceRowNumber: 2,
                        TcsKey: "TCS-001",
                        RequirementRefs: "REQ-1",
                        Title: "Verify greeting",
                        Description: "Type name and click Greet",
                        Scenario: "Happy path",
                        Inputs: "Engine",
                        ExpectedResult: "Hello, Engine!",
                        ObservedResult: null,
                        RawRowJson: "{}")
                ]);
            var items = wf.ListItems(revision.Id);

            // Passing ATC
            var passAtc = wf.CreateAtcFromTcsItem(
                revision.Id,
                items[0].Id,
                "ATC-WIN-PASS",
                "Type and verify greeting",
                "tester",
                [
                    new AtcStepDefinition(Guid.NewGuid().ToString("N"), 1, "Type", "automationId=input_name", "{\"value\":\"Engine\"}", null, 5000),
                    new AtcStepDefinition(Guid.NewGuid().ToString("N"), 2, "Click", "automationId=btn_greet", null, null, 5000),
                    new AtcStepDefinition(Guid.NewGuid().ToString("N"), 3, "VerifyText", "automationId=lbl_status", null, "Hello, Engine!", 5000)
                ]);

            var config = wf.CreateQuickConfiguration(project.Id, "Win Config", "TCS Sample App", "1.0.0", "Local PC", AdapterType.Windows);
            var passSession = wf.CreateDraftRun(project.Id, config.Id, "Win E2E Pass", FailureContinuationPolicy.Stop, "tester", [passAtc.Id]);
            passSession = wf.ValidateDraftRun(passSession);
            Assert.Equal(TestRunStatus.Ready, passSession.CurrentStatus);

            var passSummary = await wf.ExecuteRunAsync(
                passSession,
                new ExecutionControl(),
                new Tcs.Application.Workspace.ExecutionOptions(
                    UseRealAdapter: true,
                    PreparationMode: PreparationMode.Automatic,
                    WindowsExecutablePath: exePath,
                    TimeoutMs: 15_000));
            Assert.Equal(TestRunStatus.Completed, passSummary.FinalStatus);
            Assert.Equal(TestRunOutcome.Pass, passSummary.FinalOutcome);

            // Failing ATC (Core engine owns FAIL decision & captures verified PNG evidence)
            var failAtc = wf.CreateAtcFromTcsItem(
                revision.Id,
                items[0].Id,
                "ATC-WIN-FAIL",
                "Verify wrong greeting",
                "tester",
                [
                    new AtcStepDefinition(Guid.NewGuid().ToString("N"), 1, "VerifyText", "automationId=lbl_status", null, "IMPOSSIBLE_TEXT", 5000)
                ]);
            var failSession = wf.CreateDraftRun(project.Id, config.Id, "Win E2E Fail", FailureContinuationPolicy.Stop, "tester", [failAtc.Id]);
            failSession = wf.ValidateDraftRun(failSession);
            var failSummary = await wf.ExecuteRunAsync(
                failSession,
                new ExecutionControl(),
                new Tcs.Application.Workspace.ExecutionOptions(
                    UseRealAdapter: true,
                    PreparationMode: PreparationMode.Automatic,
                    WindowsExecutablePath: exePath,
                    TimeoutMs: 15_000));
            Assert.Equal(TestRunStatus.Completed, failSummary.FinalStatus);
            Assert.Equal(TestRunOutcome.Fail, failSummary.FinalOutcome);

            var trace = wf.GetTestRunTrace(failSummary.TestRunId);
            Assert.NotNull(trace);
            Assert.NotEmpty(trace!.Attempts[0].Evidence);
            var evidence = trace.Attempts[0].Evidence[0];
            Assert.True(wf.VerifyEvidenceIntegrity(evidence.RelativeFilePath, evidence.FileHash));
            var bytes = wf.ReadEvidenceBytes(evidence.RelativeFilePath);
            Assert.True(bytes.Take(8).SequenceEqual(PngSignature));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup races on Windows file handles.
            }
        }
    }

    private static string LocateSampleAppExecutable()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TcsAutomation.sln")))
            {
                var sampleBinRoot = Path.Combine(dir.FullName, "test", "Tcs.Adapters.Windows.SampleApp", "bin");
                foreach (var config in new[] { "Release", "Debug" })
                {
                    var candidate = Path.Combine(sampleBinRoot, config, "net8.0-windows", "Tcs.Adapters.Windows.SampleApp.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                // Prefer matching current test build configuration if directory exists.
                var preferred = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
                return Path.Combine(sampleBinRoot, preferred, "net8.0-windows", "Tcs.Adapters.Windows.SampleApp.exe");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate TcsAutomation.sln from test base directory.");
    }
}
