using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Tcs.Adapters.Abstractions;

/// <summary>
/// Common contract implemented by every target adapter (Windows, Embedded Linux/Qt, Mock)
/// per Adapter Interface Contract v0.1.
/// Adapters report factual observations; the core engine owns PASS/FAIL/BLOCKED decisions.
/// </summary>
public interface ITestTargetAdapter
{
    Task<ConnectResult> ConnectAsync(
        ConnectionInfo connectionInfo,
        CancellationToken cancellationToken = default);

    Task<CapabilitySet> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default);

    Task<PrepareResult> PrepareApplicationAsync(
        PreparationMode mode,
        ApplicationInfo applicationInfo,
        CancellationToken cancellationToken = default);

    Task<IdentificationResult> IdentifyObjectAsync(
        string targetLocator,
        string identificationMethod,
        CancellationToken cancellationToken = default);

    Task<StepExecutionResult> ExecuteStepAsync(
        ActionType actionType,
        ObjectRef? objectRef,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<EvidenceCaptureResult> CaptureEvidenceAsync(
        EvidenceType evidenceType,
        CancellationToken cancellationToken = default);

    Task<HealthStatus> CheckHealthAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Best-effort asynchronous cancellation hint. Must respect step boundaries
    /// and never leave an in-flight step in an undefined state (Contract Sec 9.2).
    /// </summary>
    void RequestCancel();

    Task DisconnectAsync(
        CancellationToken cancellationToken = default);
}
