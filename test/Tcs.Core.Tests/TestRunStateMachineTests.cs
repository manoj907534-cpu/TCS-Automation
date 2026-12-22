using System;
using System.Linq;
using Tcs.Core.Domain;
using Tcs.Core.StateMachine;
using Xunit;

namespace Tcs.Core.Tests;

public class TestRunStateMachineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 6, 40, 0, TimeSpan.Zero);

    [Fact]
    public void ValidationCycle_RepeatsAndSupersedesOnEditFromReady()
    {
        var run = CreateDraftRun("run-1", attemptCount: 1);

        run.RequestValidation();
        Assert.Equal(TestRunStatus.ReadyForValidation, run.Status);

        run.RecordValidationResult(new TestRunValidation("val-1", run.Id, T0, "1.0", ValidationResult.Failed, "[\"missing map\"]"));
        Assert.Equal(TestRunStatus.ValidationFailed, run.Status);

        run.RequestValidation();
        run.RecordValidationResult(new TestRunValidation("val-2", run.Id, T0.AddMinutes(1), "1.0", ValidationResult.Passed, "[]"));
        Assert.Equal(TestRunStatus.Ready, run.Status);
        Assert.False(run.SnapshotFrozen);

        run.MarkEditedAndInvalidateReady();
        Assert.Equal(TestRunStatus.Draft, run.Status);
        Assert.Equal(2, run.Validations.Count);
        Assert.All(run.Validations, v => Assert.True(v.Superseded));
    }

    [Fact]
    public void TerminalStates_RejectReopeningAndFurtherMutation()
    {
        var run = CreateRunningRun("run-1", attemptCount: 1);
        var attempt = run.Attempts[0];
        run.StartAttempt(attempt.Id, MappingConfidenceState.Strong, T0);
        var step = new StepResult("sr-1", attempt.Id, 1, "VERIFY_TEXT");
        step.RecordOutcome(StepResultState.Pass, T0, T0.AddSeconds(1), actualResult: "OK");
        attempt.AddStep(step);
        attempt.CompleteFromSteps(T0.AddSeconds(1));
        run.Complete(T0.AddSeconds(2));

        Assert.Equal(TestRunStatus.Completed, run.Status);
        Assert.Equal(TestRunOutcome.Pass, run.Outcome);

        Assert.Throws<StateTransitionException>(() => run.Start(T0.AddSeconds(3)));
        Assert.Throws<StateTransitionException>(() => run.Stop(T0.AddSeconds(3)));
        Assert.Throws<StateTransitionException>(() => run.MarkEditedAndInvalidateReady());
        Assert.Throws<StateTransitionException>(() => run.AddAttempt(new ExecutionAttempt("att-new", "ds-1", 2)));
        Assert.Throws<StateTransitionException>(() => step.RecordOutcome(StepResultState.Fail, T0, T0.AddSeconds(3)));
    }

    [Fact]
    public void AttemptConcurrency_AllowsOnlyOneExecutingAttemptPerTestRun()
    {
        var run = CreateRunningRun("run-1", attemptCount: 2);
        run.StartAttempt(run.Attempts[0].Id, MappingConfidenceState.Strong, T0);

        var ex = Assert.Throws<StateTransitionException>(() =>
            run.StartAttempt(run.Attempts[1].Id, MappingConfidenceState.Strong, T0.AddSeconds(1)));
        Assert.Equal("I-07", ex.InvariantId);
    }

    [Fact]
    public void MappingGate_RunScopedCandidateConfirmationDoesNotMutateCanonicalRevision()
    {
        var canonical = new MappingRevision("mr-1", "map-1", 1, "{}", "UIA3", MappingConfidenceState.Candidate);
        var run = CreateRunningRun("run-1", attemptCount: 2);

        // Without confirmation -> requires engineer confirmation, cannot start
        Assert.Equal(MappingGateAction.RequireEngineerConfirmation, TestRunStateRules.EvaluateMappingGate(canonical.ConfidenceState));
        Assert.Throws<StateTransitionException>(() =>
            run.StartAttemptWithMapping(run.Attempts[0].Id, canonical, T0));

        // Record run-scoped confirmation -> proceeds without mutating canonical mapping
        run.RecordMappingResolution(new TestRunMappingResolution(
            "res-1", run.Id, "map-1", canonical.Id, RunMappingResolutionDecision.ManualConfirmed, "tester", T0));
        run.StartAttemptWithMapping(run.Attempts[0].Id, canonical, T0);

        Assert.Equal(ExecutionAttemptStatus.Executing, run.Attempts[0].Status);
        Assert.Equal(MappingConfidenceState.Candidate, canonical.ConfidenceState);

        // A second independent run still sees CANDIDATE and requires its own resolution
        var secondRun = CreateRunningRun("run-2", attemptCount: 1);
        Assert.Throws<StateTransitionException>(() =>
            secondRun.StartAttemptWithMapping(secondRun.Attempts[0].Id, canonical, T0));

        // Rejected CANDIDATE -> pre-execution BLOCKED
        Assert.Equal(
            MappingGateAction.BlockPreExecution,
            TestRunStateRules.EvaluateMappingGate(MappingConfidenceState.Candidate, RunMappingResolutionDecision.Rejected));
        Assert.Equal(
            MappingGateAction.BlockPreExecution,
            TestRunStateRules.EvaluateMappingGate(MappingConfidenceState.Unresolved));
    }

    [Fact]
    public void AttemptAggregation_EnforcesPriorityAndFailureCategories()
    {
        // Zero executed steps cannot aggregate to PASS (I-10)
        var zeroEx = Assert.Throws<StateTransitionException>(() =>
            TestRunStateRules.AggregateAttemptStatus(enteredExecuting: true, [StepResultState.NotExecuted]));
        Assert.Equal("I-10", zeroEx.InvariantId);

        // Pre-execution BLOCKED only via MAPPING_EXCEPTION and zero steps (I-03)
        Assert.Equal(
            ExecutionAttemptStatus.Blocked,
            TestRunStateRules.AggregateAttemptStatus(false, [], FailureCategory.MappingException));
        Assert.Throws<StateTransitionException>(() =>
            TestRunStateRules.AggregateAttemptStatus(false, [], FailureCategory.CommunicationFailure));

        // Priority: INTERRUPTED > STOPPED > FAIL > BLOCKED > PASS
        Assert.Equal(
            ExecutionAttemptStatus.Fail,
            TestRunStateRules.AggregateAttemptStatus(true, [StepResultState.Pass, StepResultState.Blocked, StepResultState.Fail]));
        Assert.Equal(
            ExecutionAttemptStatus.Stopped,
            TestRunStateRules.AggregateAttemptStatus(true, [StepResultState.Fail, StepResultState.Stopped]));
        Assert.Equal(
            ExecutionAttemptStatus.Interrupted,
            TestRunStateRules.AggregateAttemptStatus(true, [StepResultState.Stopped, StepResultState.Interrupted]));

        // Pre-execution BLOCKED keeps StartedAt == null
        var attempt = new ExecutionAttempt("att-b", "ds-1", 1);
        attempt.BlockPreExecution(T0, "Unresolved mapping");
        Assert.Equal(ExecutionAttemptStatus.Blocked, attempt.Status);
        Assert.Null(attempt.StartedAt);
        Assert.Equal(FailureCategory.MappingException, attempt.FailureCategory);

        // I-04 / I-05 category validation
        var failAttempt = new ExecutionAttempt("att-f", "ds-1", 2);
        failAttempt.Start(MappingConfidenceState.Strong, null, T0);
        var failStep = new StepResult("sr-f", failAttempt.Id, 1, "VERIFY_TEXT");
        failStep.RecordOutcome(StepResultState.Fail, T0, T0.AddSeconds(1));
        failAttempt.AddStep(failStep);
        Assert.Throws<StateTransitionException>(() =>
            failAttempt.CompleteFromSteps(T0.AddSeconds(1), FailureCategory.CommunicationFailure));
        failAttempt.CompleteFromSteps(T0.AddSeconds(1), FailureCategory.TestFailure, "Mismatch");
        Assert.Equal(ExecutionAttemptStatus.Fail, failAttempt.Status);

        var blockedAttempt = new ExecutionAttempt("att-blk", "ds-1", 3);
        blockedAttempt.Start(MappingConfidenceState.Strong, null, T0);
        var blockedStep = new StepResult("sr-blk", blockedAttempt.Id, 1, "VERIFY_TEXT");
        blockedStep.RecordOutcome(StepResultState.Blocked, T0, T0.AddSeconds(1));
        blockedAttempt.AddStep(blockedStep);
        Assert.Throws<StateTransitionException>(() =>
            blockedAttempt.CompleteFromSteps(T0.AddSeconds(1), FailureCategory.TestFailure));
        blockedAttempt.CompleteFromSteps(T0.AddSeconds(1), FailureCategory.CommunicationFailure, "Link lost");
        Assert.Equal(ExecutionAttemptStatus.Blocked, blockedAttempt.Status);
    }

    [Fact]
    public void PauseStopAndInterrupt_RespectRaceAndConsistencyRules()
    {
        // Stop beats pending Pause (Sec 3.2)
        var stopRun = CreateRunningRun("run-stop", attemptCount: 2);
        stopRun.StartAttempt(stopRun.Attempts[0].Id, MappingConfidenceState.Strong, T0);
        var activeStep = new StepResult("sr-1", stopRun.Attempts[0].Id, 1, "CLICK");
        var remainingStep = new StepResult("sr-2", stopRun.Attempts[0].Id, 2, "VERIFY_TEXT");
        stopRun.Attempts[0].AddStep(activeStep);
        stopRun.Attempts[0].AddStep(remainingStep);

        stopRun.RequestPause(T0.AddSeconds(1));
        Assert.True(stopRun.IsPausePending);
        Assert.Throws<StateTransitionException>(() => stopRun.CompletePause(T0.AddSeconds(2))); // I-12

        stopRun.Stop(T0.AddSeconds(2), activeStepSequence: 1);
        Assert.Equal(TestRunStatus.Stopped, stopRun.Status);
        Assert.Equal(TestRunOutcome.Partial, stopRun.Outcome);
        Assert.Null(stopRun.PauseRequestedAt);
        Assert.Equal(ExecutionAttemptStatus.Stopped, stopRun.Attempts[0].Status);
        Assert.Equal(StepResultState.Stopped, activeStep.State);
        Assert.Equal(StepResultState.NotExecuted, remainingStep.State);
        Assert.True(remainingStep.IsFinalized);
        Assert.Equal(ExecutionAttemptStatus.NotExecuted, stopRun.Attempts[1].Status);

        // PAUSED -> INTERRUPTED never marks any Attempt INTERRUPTED (I-12)
        var pausedRun = CreateRunningRun("run-paused", attemptCount: 2);
        pausedRun.StartAttempt(pausedRun.Attempts[0].Id, MappingConfidenceState.Strong, T0);
        var passStep = new StepResult("sr-p", pausedRun.Attempts[0].Id, 1, "VERIFY_TEXT");
        passStep.RecordOutcome(StepResultState.Pass, T0, T0.AddSeconds(1));
        pausedRun.Attempts[0].AddStep(passStep);
        pausedRun.Attempts[0].CompleteFromSteps(T0.AddSeconds(1));

        pausedRun.RequestPause(T0.AddSeconds(2));
        pausedRun.CompletePause(T0.AddSeconds(3));
        Assert.Equal(TestRunStatus.Paused, pausedRun.Status);

        pausedRun.Interrupt(T0.AddSeconds(4));
        Assert.Equal(TestRunStatus.Interrupted, pausedRun.Status);
        Assert.Equal(TestRunOutcome.Partial, pausedRun.Outcome);
        Assert.Equal(ExecutionAttemptStatus.Pass, pausedRun.Attempts[0].Status);
        Assert.Equal(ExecutionAttemptStatus.NotExecuted, pausedRun.Attempts[1].Status);
    }

    [Fact]
    public void InterruptionRecovery_IncludesOnlyNotExecutedAndInterruptedAttempts()
    {
        var run = CreateRunningRun("run-int", attemptCount: 3);
        var a1 = run.Attempts[0];
        var a2 = run.Attempts[1];
        var a3 = run.Attempts[2];

        // a1 -> PASS
        run.StartAttempt(a1.Id, MappingConfidenceState.Strong, T0);
        var s1 = new StepResult("s1", a1.Id, 1, "VERIFY_TEXT");
        s1.RecordOutcome(StepResultState.Pass, T0, T0.AddSeconds(1));
        a1.AddStep(s1);
        a1.CompleteFromSteps(T0.AddSeconds(1));

        // a2 -> INTERRUPTED mid-execution, a3 stays NOT_EXECUTED
        run.StartAttempt(a2.Id, MappingConfidenceState.Strong, T0.AddSeconds(2));
        run.Interrupt(T0.AddSeconds(3));

        var recovery = run.CreateRecoveryDraft("run-rec", "Recovery-1", 2, "tester");
        Assert.Equal(TestRunStatus.Draft, recovery.Status);
        Assert.Equal(run.Id, recovery.ParentTestRunId);
        Assert.Equal(2, recovery.Attempts.Count);
        Assert.Equal([a2.TestRunDatasetId, a3.TestRunDatasetId], recovery.Attempts.Select(a => a.TestRunDatasetId).ToArray());

        // Original interrupted run remains immutable
        Assert.Equal(TestRunStatus.Interrupted, run.Status);
        Assert.Equal(ExecutionAttemptStatus.Interrupted, a2.Status);
    }

    [Fact]
    public void ComputeTestRunOutcome_MatchesStateMachineWorkedExamples()
    {
        Assert.Equal(
            TestRunOutcome.Partial,
            TestRunStateRules.ComputeTestRunOutcome(TestRunStatus.Stopped, [ExecutionAttemptStatus.Pass, ExecutionAttemptStatus.Stopped]));
        Assert.Equal(
            TestRunOutcome.Fail,
            TestRunStateRules.ComputeTestRunOutcome(TestRunStatus.Stopped, [ExecutionAttemptStatus.Fail, ExecutionAttemptStatus.Stopped]));
        Assert.Equal(
            TestRunOutcome.Blocked,
            TestRunStateRules.ComputeTestRunOutcome(TestRunStatus.Stopped, [ExecutionAttemptStatus.Blocked, ExecutionAttemptStatus.Stopped]));
        Assert.Equal(
            TestRunOutcome.Pass,
            TestRunStateRules.ComputeTestRunOutcome(TestRunStatus.Completed, [ExecutionAttemptStatus.Pass, ExecutionAttemptStatus.Pass]));
        Assert.Equal(
            TestRunOutcome.Fail,
            TestRunStateRules.ComputeTestRunOutcome(TestRunStatus.Completed, [ExecutionAttemptStatus.Fail, ExecutionAttemptStatus.Blocked]));
        Assert.Equal(
            TestRunOutcome.NotEvaluated,
            TestRunStateRules.ComputeTestRunOutcome(TestRunStatus.Completed, []));
    }

    private static TestRun CreateDraftRun(string id, int attemptCount)
    {
        var run = new TestRun(id, "proj-1", $"Run-{id}", 1, AdapterType.Windows, "tester");
        for (var i = 1; i <= attemptCount; i++)
        {
            run.AddAttempt(new ExecutionAttempt($"{id}-att-{i}", $"ds-{i}", i));
        }

        return run;
    }

    private static TestRun CreateRunningRun(string id, int attemptCount)
    {
        var run = CreateDraftRun(id, attemptCount);
        run.RequestValidation();
        run.RecordValidationResult(new TestRunValidation($"{id}-val", id, T0, "1.0", ValidationResult.Passed, "[]"));
        run.Start(T0);
        return run;
    }
}
