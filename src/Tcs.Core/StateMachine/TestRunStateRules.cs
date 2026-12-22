using System;
using System.Collections.Generic;
using System.Linq;
using Tcs.Core.Domain;

namespace Tcs.Core.StateMachine;

/// <summary>
/// Authoritative stateless transition rules, outcome calculation, and invariants
/// implementing Test Run State Machine v0.4.
/// </summary>
public static class TestRunStateRules
{
    public static bool IsTerminal(TestRunStatus status) =>
        status is TestRunStatus.Completed or TestRunStatus.Stopped or TestRunStatus.Interrupted;

    public static bool IsTerminal(ExecutionAttemptStatus status) =>
        status is ExecutionAttemptStatus.Pass
            or ExecutionAttemptStatus.Fail
            or ExecutionAttemptStatus.Blocked
            or ExecutionAttemptStatus.Stopped
            or ExecutionAttemptStatus.Interrupted;

    public static bool CanTransition(TestRunStatus from, TestRunStatus to) =>
        (from, to) switch
        {
            (TestRunStatus.Draft, TestRunStatus.ReadyForValidation) => true,
            (TestRunStatus.ReadyForValidation, TestRunStatus.ValidationFailed) => true,
            (TestRunStatus.ReadyForValidation, TestRunStatus.Ready) => true,
            (TestRunStatus.ValidationFailed, TestRunStatus.ReadyForValidation) => true,
            (TestRunStatus.Ready, TestRunStatus.Draft) => true,
            (TestRunStatus.Ready, TestRunStatus.Running) => true,
            (TestRunStatus.Running, TestRunStatus.Paused) => true,
            (TestRunStatus.Running, TestRunStatus.Completed) => true,
            (TestRunStatus.Running, TestRunStatus.Stopped) => true,
            (TestRunStatus.Running, TestRunStatus.Interrupted) => true,
            (TestRunStatus.Paused, TestRunStatus.Running) => true,
            (TestRunStatus.Paused, TestRunStatus.Stopped) => true,
            (TestRunStatus.Paused, TestRunStatus.Interrupted) => true,
            _ => false
        };

    public static void EnsureCanTransition(TestRunStatus from, TestRunStatus to)
    {
        if (IsTerminal(from))
        {
            throw new StateTransitionException(
                $"Cannot transition Test Run from terminal state {from} to {to}.",
                nameof(TestRun),
                "I-01");
        }

        if (!CanTransition(from, to))
        {
            throw new StateTransitionException(
                $"Invalid Test Run transition from {from} to {to}.",
                nameof(TestRun));
        }
    }

    public static bool CanTransition(ExecutionAttemptStatus from, ExecutionAttemptStatus to) =>
        (from, to) switch
        {
            (ExecutionAttemptStatus.NotExecuted, ExecutionAttemptStatus.Executing) => true,
            (ExecutionAttemptStatus.NotExecuted, ExecutionAttemptStatus.Blocked) => true,
            (ExecutionAttemptStatus.Executing, ExecutionAttemptStatus.Pass) => true,
            (ExecutionAttemptStatus.Executing, ExecutionAttemptStatus.Fail) => true,
            (ExecutionAttemptStatus.Executing, ExecutionAttemptStatus.Blocked) => true,
            (ExecutionAttemptStatus.Executing, ExecutionAttemptStatus.Stopped) => true,
            (ExecutionAttemptStatus.Executing, ExecutionAttemptStatus.Interrupted) => true,
            _ => false
        };

    public static void EnsureCanTransition(ExecutionAttemptStatus from, ExecutionAttemptStatus to)
    {
        if (IsTerminal(from))
        {
            throw new StateTransitionException(
                $"Cannot transition Execution Attempt from terminal state {from} to {to}.",
                nameof(ExecutionAttempt),
                "I-01");
        }

        if (!CanTransition(from, to))
        {
            throw new StateTransitionException(
                $"Invalid Execution Attempt transition from {from} to {to}.",
                nameof(ExecutionAttempt));
        }
    }

    /// <summary>
    /// Evaluates the mapping resolution gate (State Machine Sec 5.2).
    /// Confirming a CANDIDATE mapping is scoped to the Test Run and does not mutate the canonical mapping.
    /// </summary>
    public static MappingGateAction EvaluateMappingGate(
        MappingConfidenceState canonicalState,
        RunMappingResolutionDecision? runScopedResolution = null) =>
        canonicalState switch
        {
            MappingConfidenceState.Strong => MappingGateAction.Proceed,
            MappingConfidenceState.ManualConfirmed => MappingGateAction.Proceed,
            MappingConfidenceState.Candidate => runScopedResolution switch
            {
                RunMappingResolutionDecision.ManualConfirmed => MappingGateAction.Proceed,
                RunMappingResolutionDecision.Rejected => MappingGateAction.BlockPreExecution,
                null => MappingGateAction.RequireEngineerConfirmation,
                _ => throw new ArgumentOutOfRangeException(nameof(runScopedResolution), runScopedResolution, null)
            },
            MappingConfidenceState.Unresolved => MappingGateAction.BlockPreExecution,
            _ => throw new ArgumentOutOfRangeException(nameof(canonicalState), canonicalState, null)
        };

    /// <summary>
    /// Derives an Attempt's terminal state per State Machine I-10.
    /// </summary>
    public static ExecutionAttemptStatus AggregateAttemptStatus(
        bool enteredExecuting,
        IReadOnlyCollection<StepResultState> stepStates,
        FailureCategory? preExecutionFailureCategory = null)
    {
        ArgumentNullException.ThrowIfNull(stepStates);

        if (!enteredExecuting)
        {
            if (stepStates.Count > 0)
            {
                throw new StateTransitionException(
                    "Pre-execution BLOCKED Attempt must have zero Step Results.",
                    nameof(ExecutionAttempt),
                    "I-03");
            }

            if (preExecutionFailureCategory != FailureCategory.MappingException)
            {
                throw new StateTransitionException(
                    "An Attempt that never entered EXECUTING can only become BLOCKED via MAPPING_EXCEPTION.",
                    nameof(ExecutionAttempt),
                    "I-03");
            }

            return ExecutionAttemptStatus.Blocked;
        }

        if (stepStates.Contains(StepResultState.Interrupted))
        {
            return ExecutionAttemptStatus.Interrupted;
        }

        if (stepStates.Contains(StepResultState.Stopped))
        {
            return ExecutionAttemptStatus.Stopped;
        }

        if (stepStates.Contains(StepResultState.Fail))
        {
            return ExecutionAttemptStatus.Fail;
        }

        if (stepStates.Contains(StepResultState.Blocked))
        {
            return ExecutionAttemptStatus.Blocked;
        }

        if (stepStates.Contains(StepResultState.Pass))
        {
            return ExecutionAttemptStatus.Pass;
        }

        throw new StateTransitionException(
            "An Attempt with zero executed Step Results cannot aggregate to PASS.",
            nameof(ExecutionAttempt),
            "I-10");
    }

    /// <summary>
    /// Computes Test Run Outcome once when the run reaches a terminal status (State Machine Sec 4).
    /// </summary>
    public static TestRunOutcome ComputeTestRunOutcome(
        TestRunStatus terminalStatus,
        IReadOnlyCollection<ExecutionAttemptStatus> attemptStatuses)
    {
        ArgumentNullException.ThrowIfNull(attemptStatuses);

        if (!IsTerminal(terminalStatus))
        {
            throw new StateTransitionException(
                $"Outcome can only be computed for a terminal Test Run status, not {terminalStatus}.",
                nameof(TestRun));
        }

        if (attemptStatuses.Contains(ExecutionAttemptStatus.Fail))
        {
            return TestRunOutcome.Fail;
        }

        if (attemptStatuses.Contains(ExecutionAttemptStatus.Blocked))
        {
            return TestRunOutcome.Blocked;
        }

        if (terminalStatus is TestRunStatus.Stopped or TestRunStatus.Interrupted
            && attemptStatuses.Any(s => s is ExecutionAttemptStatus.NotExecuted
                or ExecutionAttemptStatus.Stopped
                or ExecutionAttemptStatus.Interrupted))
        {
            return TestRunOutcome.Partial;
        }

        if (attemptStatuses.Count > 0
            && attemptStatuses.All(s => s == ExecutionAttemptStatus.Pass))
        {
            return TestRunOutcome.Pass;
        }

        return TestRunOutcome.NotEvaluated;
    }

    /// <summary>
    /// Selects Attempts eligible for interruption recovery (State Machine Sec 8):
    /// NOT_EXECUTED or INTERRUPTED only. Deliberately STOPPED Attempts are excluded.
    /// </summary>
    public static IReadOnlyList<ExecutionAttempt> SelectAttemptsForInterruptionRecovery(
        IEnumerable<ExecutionAttempt> attempts)
    {
        ArgumentNullException.ThrowIfNull(attempts);

        return attempts
            .Where(a => a.Status is ExecutionAttemptStatus.NotExecuted or ExecutionAttemptStatus.Interrupted)
            .ToList();
    }
}
