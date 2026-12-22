using System;
using Tcs.Adapters.Abstractions;
using Tcs.Core.Domain;

namespace Tcs.Application.Execution;

public sealed record MappedStepOutcome(
    StepResultState ResultState,
    FailureCategory? FailureCategory,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Translates factual adapter outcomes into Core State Machine decisions per
/// Adapter Interface Contract v0.1 Sec 6.2 and Sec 7.
/// </summary>
public static class StepOutcomeMapper
{
    public static void EnsureActionSupported(CapabilitySet capabilities, ActionType actionType)
    {
        ArgumentNullException.ThrowIfNull(capabilities);

        if (!capabilities.SupportedActionTypes.Contains(actionType))
        {
            throw new InvalidOperationException(
                $"Adapter '{capabilities.AdapterType}' does not declare support for action '{actionType}'.");
        }
    }

    public static MappedStepOutcome Map(StepExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Outcome switch
        {
            StepOutcome.Match when result.VerificationPerformed => new MappedStepOutcome(
                StepResultState.Pass,
                FailureCategory: null,
                ErrorCode: null,
                ErrorMessage: null),

            // Defensive rule (Contract Sec 6.2 / I-10): MATCH with verification_performed = false
            // is a contract violation and must NEVER be reported as PASS.
            StepOutcome.Match => new MappedStepOutcome(
                StepResultState.Blocked,
                FailureCategory.AutomationFailure,
                "ADAPTER_CONTRACT_VIOLATION",
                result.Failure?.Message ?? "Adapter returned MATCH with verification_performed = false."),

            StepOutcome.Mismatch when result.VerificationPerformed => new MappedStepOutcome(
                StepResultState.Fail,
                FailureCategory.TestFailure,
                result.Failure?.Code,
                result.Failure?.Message ?? "Actual result did not match expected result."),

            // Defensive rule (Contract Sec 6.2): MISMATCH with verification_performed = false
            // is a contract violation and must NEVER be reported as a product FAIL.
            StepOutcome.Mismatch => new MappedStepOutcome(
                StepResultState.Blocked,
                FailureCategory.AutomationFailure,
                "ADAPTER_CONTRACT_VIOLATION",
                result.Failure?.Message ?? "Adapter returned MISMATCH with verification_performed = false."),

            StepOutcome.ObjectUnavailable => new MappedStepOutcome(
                StepResultState.Blocked,
                FailureCategory.MappingException,
                result.Failure?.Code,
                result.Failure?.Message ?? "Target object was unavailable."),

            StepOutcome.CommunicationLost => new MappedStepOutcome(
                StepResultState.Blocked,
                FailureCategory.CommunicationFailure,
                result.Failure?.Code,
                result.Failure?.Message ?? "Communication with target was lost."),

            StepOutcome.AdapterError => new MappedStepOutcome(
                StepResultState.Blocked,
                FailureCategory.AutomationFailure,
                result.Failure?.Code,
                result.Failure?.Message ?? "Adapter encountered an execution error."),

            StepOutcome.EnvironmentError => new MappedStepOutcome(
                StepResultState.Blocked,
                FailureCategory.EnvironmentFailure,
                result.Failure?.Code,
                result.Failure?.Message ?? "Target environment error prevented execution."),

            StepOutcome.TimedOutUnverified => new MappedStepOutcome(
                StepResultState.Blocked,
                ResolveTimeoutCategory(result.Failure?.CategoryHint),
                result.Failure?.Code,
                result.Failure?.Message ?? "Step timed out before verification completed."),

            _ => throw new ArgumentOutOfRangeException(nameof(result), result.Outcome, "Unknown StepOutcome.")
        };
    }

    private static FailureCategory ResolveTimeoutCategory(FailureCategoryHint? hint) =>
        hint switch
        {
            FailureCategoryHint.CommunicationFailure => FailureCategory.CommunicationFailure,
            FailureCategoryHint.EnvironmentFailure => FailureCategory.EnvironmentFailure,
            FailureCategoryHint.AutomationFailure => FailureCategory.AutomationFailure,
            _ => FailureCategory.AutomationFailure
        };
}
