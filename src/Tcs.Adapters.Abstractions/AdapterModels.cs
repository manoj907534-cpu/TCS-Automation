using System;
using System.Collections.Generic;

namespace Tcs.Adapters.Abstractions;

public enum AdapterKind
{
    Windows,
    EmbeddedLinuxQt,
    Web
}

public enum PreparationMode
{
    AlreadyRunning,
    Manual,
    Automatic
}

/// <summary>
/// Canonical action/verification capability vocabulary from System Architecture Sec 9.
/// </summary>
public enum ActionType
{
    ApplicationLaunch,
    ApplicationAttach,
    Connect,
    Navigate,
    Click,
    DoubleClick,
    RightClick,
    Type,
    Clear,
    KeyPress,
    Select,
    Check,
    Uncheck,
    Scroll,
    DragDrop,
    WaitForObject,
    WaitForState,
    WaitForText,
    VerifyExists,
    VerifyVisible,
    VerifyText,
    VerifyValue,
    VerifyState,
    CaptureEvidence,
    ConnectionHealthCheck,
    TargetReconnect
}

public enum IdentificationOutcome
{
    Found,
    Candidate,
    NotFound
}

/// <summary>
/// Factual step execution outcomes reported by adapters (Adapter Contract Sec 6.1).
/// Adapters never report PASS, FAIL, or BLOCKED.
/// </summary>
public enum StepOutcome
{
    Match,
    Mismatch,
    ObjectUnavailable,
    CommunicationLost,
    AdapterError,
    EnvironmentError,
    TimedOutUnverified
}

public enum FailureCategoryHint
{
    TestFailure,
    AutomationFailure,
    MappingException,
    CommunicationFailure,
    ConfigurationFailure,
    EnvironmentFailure
}

public enum EvidenceType
{
    Screenshot,
    Attachment
}

public sealed record FailureInfo(
    FailureCategoryHint CategoryHint,
    string Message,
    string? Code = null,
    string? TechnicalDetails = null);

public sealed record ConnectionInfo(
    string? HostIdentifier = null,
    string? NetworkIdentifier = null,
    IReadOnlyDictionary<string, string>? Properties = null);

public sealed record ConnectResult(
    bool Connected,
    string AdapterVersion,
    FailureInfo? Failure = null);

public sealed record CapabilitySet(
    AdapterKind AdapterType,
    IReadOnlySet<ActionType> SupportedActionTypes,
    bool SupportsScreenshotEvidence,
    bool SupportsHealthCheck);

public sealed record ApplicationInfo(
    string Name,
    string? ExecutablePath = null,
    string? Arguments = null);

public sealed record PrepareResult(
    bool Ready,
    FailureInfo? Failure = null);

public sealed record ObjectRef(string Handle);

public sealed record IdentificationResult(
    IdentificationOutcome Outcome,
    ObjectRef? MatchedObjectRef = null,
    string? CandidateDetails = null,
    FailureInfo? Failure = null);

public sealed record StepExecutionResult(
    StepOutcome Outcome,
    bool VerificationPerformed,
    long DurationMs,
    string? ActualResult = null,
    FailureInfo? Failure = null);

public sealed record EvidenceCaptureResult(
    bool Captured,
    byte[]? FileBytes = null,
    FailureInfo? Failure = null);

public sealed record HealthStatus(
    bool Healthy,
    string? Detail = null);
