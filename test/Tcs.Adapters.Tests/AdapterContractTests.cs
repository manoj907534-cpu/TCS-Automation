using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Abstractions.Testing;
using Tcs.Application.Execution;
using Tcs.Core.Domain;
using Xunit;

namespace Tcs.Adapters.Tests;

public class AdapterContractTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 6, 48, 0, TimeSpan.Zero);

    [Fact]
    public async Task Lifecycle_IsIdempotentAndSafeWhenDisconnected()
    {
        var adapter = new MockTestTargetAdapter(AdapterKind.Windows, "win-mock-1.0");

        // Disconnect before connect is a safe no-op
        await adapter.DisconnectAsync();
        Assert.False(adapter.IsConnected);

        var first = await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "localhost"));
        var second = await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "localhost"));
        Assert.True(first.Connected);
        Assert.True(second.Connected);
        Assert.Equal("win-mock-1.0", first.AdapterVersion);

        var health = await adapter.CheckHealthAsync();
        Assert.True(health.Healthy);

        var prepare = await adapter.PrepareApplicationAsync(
            PreparationMode.Automatic,
            new ApplicationInfo("SM1.exe"));
        Assert.True(prepare.Ready);

        adapter.RequestCancel();
        Assert.True(adapter.CancelRequested);

        await adapter.DisconnectAsync();
        Assert.False(adapter.IsConnected);
        Assert.False(adapter.IsApplicationReady);
    }

    [Fact]
    public async Task EmbeddedLinuxQt_AllowsAlreadyRunningAndManual_RejectsAutomatic()
    {
        var adapter = new MockTestTargetAdapter(AdapterKind.EmbeddedLinuxQt);
        await adapter.ConnectAsync(new ConnectionInfo(NetworkIdentifier: "192.168.1.50"));

        Assert.True((await adapter.PrepareApplicationAsync(PreparationMode.AlreadyRunning, new ApplicationInfo("qt_app"))).Ready);
        Assert.True((await adapter.PrepareApplicationAsync(PreparationMode.Manual, new ApplicationInfo("qt_app"))).Ready);

        var auto = await adapter.PrepareApplicationAsync(PreparationMode.Automatic, new ApplicationInfo("qt_app"));
        Assert.False(auto.Ready);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, auto.Failure!.CategoryHint);
    }

    [Fact]
    public void StepOutcomeMapper_EnforcesExactContractSec62Mapping()
    {
        var match = StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.Match, true, 10, "OK"));
        Assert.Equal(StepResultState.Pass, match.ResultState);
        Assert.Null(match.FailureCategory);

        // Contract violation: MATCH with verification_performed = false must NEVER become PASS (Issue #5)
        var invalidMatch = StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.Match, false, 10, "OK"));
        Assert.Equal(StepResultState.Blocked, invalidMatch.ResultState);
        Assert.Equal(FailureCategory.AutomationFailure, invalidMatch.FailureCategory);
        Assert.Equal("ADAPTER_CONTRACT_VIOLATION", invalidMatch.ErrorCode);

        var validMismatch = StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.Mismatch, true, 12, "ERR"));
        Assert.Equal(StepResultState.Fail, validMismatch.ResultState);
        Assert.Equal(FailureCategory.TestFailure, validMismatch.FailureCategory);

        // Contract violation: MISMATCH with verification_performed = false must NEVER become FAIL
        var invalidMismatch = StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.Mismatch, false, 12, null));
        Assert.Equal(StepResultState.Blocked, invalidMismatch.ResultState);
        Assert.Equal(FailureCategory.AutomationFailure, invalidMismatch.FailureCategory);
        Assert.Equal("ADAPTER_CONTRACT_VIOLATION", invalidMismatch.ErrorCode);

        Assert.Equal(
            FailureCategory.MappingException,
            StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.ObjectUnavailable, false, 5)).FailureCategory);
        Assert.Equal(
            FailureCategory.CommunicationFailure,
            StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.CommunicationLost, false, 5)).FailureCategory);
        Assert.Equal(
            FailureCategory.AutomationFailure,
            StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.AdapterError, false, 5)).FailureCategory);
        Assert.Equal(
            FailureCategory.EnvironmentFailure,
            StepOutcomeMapper.Map(new StepExecutionResult(StepOutcome.EnvironmentError, false, 5)).FailureCategory);

        // Timeout disambiguates allowed hints and rejects TestFailure hint
        Assert.Equal(
            FailureCategory.CommunicationFailure,
            StepOutcomeMapper.Map(new StepExecutionResult(
                StepOutcome.TimedOutUnverified, false, 5000,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Link dropped"))).FailureCategory);
        Assert.Equal(
            FailureCategory.EnvironmentFailure,
            StepOutcomeMapper.Map(new StepExecutionResult(
                StepOutcome.TimedOutUnverified, false, 5000,
                Failure: new FailureInfo(FailureCategoryHint.EnvironmentFailure, "Board powered off"))).FailureCategory);
        Assert.Equal(
            FailureCategory.AutomationFailure,
            StepOutcomeMapper.Map(new StepExecutionResult(
                StepOutcome.TimedOutUnverified, false, 5000,
                Failure: new FailureInfo(FailureCategoryHint.TestFailure, "Invalid hint"))).FailureCategory);
    }

    [Fact]
    public async Task CapabilityCheck_RejectsUnsupportedActions()
    {
        var limited = new HashSet<ActionType> { ActionType.Connect, ActionType.VerifyText };
        var adapter = new MockTestTargetAdapter(AdapterKind.Windows, supportedActions: limited);
        var capabilities = await adapter.GetCapabilitiesAsync();

        StepOutcomeMapper.EnsureActionSupported(capabilities, ActionType.VerifyText);
        Assert.Throws<InvalidOperationException>(() =>
            StepOutcomeMapper.EnsureActionSupported(capabilities, ActionType.DragDrop));
    }

    [Fact]
    public async Task MockExecution_DrivesCoreStateMachineWithoutRealTarget()
    {
        ITestTargetAdapter adapter = new MockTestTargetAdapter(AdapterKind.Windows);
        var mock = (MockTestTargetAdapter)adapter;

        mock.EnqueueIdentificationResult(new IdentificationResult(IdentificationOutcome.Found, new ObjectRef("btn:ok")));
        mock.EnqueueStepResult(new StepExecutionResult(StepOutcome.Match, true, 15, "Ready"));
        mock.NextEvidenceResult = new EvidenceCaptureResult(false, null, new FailureInfo(FailureCategoryHint.AutomationFailure, "No display"));

        await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "local"));
        var capabilities = await adapter.GetCapabilitiesAsync();
        await adapter.PrepareApplicationAsync(PreparationMode.AlreadyRunning, new ApplicationInfo("SM1.exe"));

        var run = new TestRun("run-1", "proj-1", "Mock-Run", 1, AdapterType.Windows, "tester");
        var attempt = new ExecutionAttempt("att-1", "ds-1", 1);
        run.AddAttempt(attempt);
        run.RequestValidation();
        run.RecordValidationResult(new TestRunValidation("val-1", run.Id, T0, "1.0", ValidationResult.Passed, "[]"));
        run.Start(T0);
        run.StartAttempt(attempt.Id, MappingConfidenceState.Strong, T0);

        StepOutcomeMapper.EnsureActionSupported(capabilities, ActionType.VerifyText);
        var identified = await adapter.IdentifyObjectAsync("lbl_status", "UIA3");
        Assert.Equal(IdentificationOutcome.Found, identified.Outcome);

        var execResult = await adapter.ExecuteStepAsync(
            ActionType.VerifyText,
            identified.MatchedObjectRef,
            parameters: null,
            expectedResult: "Ready",
            timeout: TimeSpan.FromSeconds(5));
        var mapped = StepOutcomeMapper.Map(execResult);

        // Evidence failure must NOT alter the step outcome (Contract Sec 8.1)
        var evidence = await adapter.CaptureEvidenceAsync(EvidenceType.Screenshot);
        Assert.False(evidence.Captured);

        var step = new StepResult("sr-1", attempt.Id, 1, nameof(ActionType.VerifyText), "lbl_status", "Ready");
        step.RecordOutcome(mapped.ResultState, T0, T0.AddMilliseconds(execResult.DurationMs), execResult.ActualResult);
        attempt.AddStep(step);
        attempt.CompleteFromSteps(T0.AddSeconds(1), mapped.FailureCategory, mapped.ErrorMessage);
        run.Complete(T0.AddSeconds(2));

        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.Equal(TestRunOutcome.Pass, run.Outcome);
        Assert.Equal(ExecutionAttemptStatus.Pass, attempt.Status);
    }
}
