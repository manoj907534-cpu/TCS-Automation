using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Tcs.Adapters.Abstractions.Testing;

/// <summary>
/// Deterministic in-memory adapter implementing <see cref="ITestTargetAdapter"/>
/// for automated testing without any real Windows or embedded target.
/// </summary>
public sealed class MockTestTargetAdapter : ITestTargetAdapter
{
    private readonly Queue<IdentificationResult> _identificationQueue = new();
    private readonly Queue<StepExecutionResult> _stepResultQueue = new();
    private readonly CapabilitySet _capabilities;
    private readonly string _adapterVersion;

    public MockTestTargetAdapter(
        AdapterKind adapterKind = AdapterKind.Windows,
        string adapterVersion = "mock-1.0.0",
        IReadOnlySet<ActionType>? supportedActions = null,
        bool supportsScreenshotEvidence = true,
        bool supportsHealthCheck = true)
    {
        _adapterVersion = adapterVersion;
        _capabilities = new CapabilitySet(
            adapterKind,
            supportedActions ?? new HashSet<ActionType>(Enum.GetValues<ActionType>()),
            supportsScreenshotEvidence,
            supportsHealthCheck);
    }

    public bool IsConnected { get; private set; }
    public bool IsApplicationReady { get; private set; }
    public bool CancelRequested { get; private set; }
    public int ConnectCallCount { get; private set; }
    public int DisconnectCallCount { get; private set; }
    public int ExecutedStepCount { get; private set; }

    public ConnectResult? NextConnectResult { get; set; }
    public PrepareResult? NextPrepareResult { get; set; }
    public EvidenceCaptureResult NextEvidenceResult { get; set; } = new(true, [0x89, 0x50, 0x4E, 0x47]);
    public HealthStatus NextHealthStatus { get; set; } = new(true, "Healthy");

    public void EnqueueIdentificationResult(IdentificationResult result) =>
        _identificationQueue.Enqueue(result ?? throw new ArgumentNullException(nameof(result)));

    public void EnqueueStepResult(StepExecutionResult result) =>
        _stepResultQueue.Enqueue(result ?? throw new ArgumentNullException(nameof(result)));

    public void ResetCancel() => CancelRequested = false;

    public Task<ConnectResult> ConnectAsync(
        ConnectionInfo connectionInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);
        ConnectCallCount++;

        if (IsConnected)
        {
            // Connect must be idempotent (Contract Sec 4.1).
            return Task.FromResult(new ConnectResult(true, _adapterVersion));
        }

        var result = NextConnectResult ?? new ConnectResult(true, _adapterVersion);
        IsConnected = result.Connected;
        if (result.Connected)
        {
            CancelRequested = false;
        }

        return Task.FromResult(result);
    }

    public Task<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_capabilities);

    public Task<PrepareResult> PrepareApplicationAsync(
        PreparationMode mode,
        ApplicationInfo applicationInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applicationInfo);

        if (!IsConnected)
        {
            return Task.FromResult(new PrepareResult(
                false,
                new FailureInfo(FailureCategoryHint.CommunicationFailure, "Adapter is not connected.")));
        }

        if (_capabilities.AdapterType == AdapterKind.EmbeddedLinuxQt && mode == PreparationMode.Automatic)
        {
            return Task.FromResult(new PrepareResult(
                false,
                new FailureInfo(
                    FailureCategoryHint.ConfigurationFailure,
                    "AUTOMATIC launch mode is not supported for EMBEDDED_LINUX_QT in V1.")));
        }

        var result = NextPrepareResult ?? new PrepareResult(true);
        IsApplicationReady = result.Ready;
        return Task.FromResult(result);
    }

    public Task<IdentificationResult> IdentifyObjectAsync(
        string targetLocator,
        string identificationMethod,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            return Task.FromResult(new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Adapter is not connected.")));
        }

        if (_identificationQueue.Count > 0)
        {
            return Task.FromResult(_identificationQueue.Dequeue());
        }

        return Task.FromResult(new IdentificationResult(
            IdentificationOutcome.Found,
            new ObjectRef($"mock:{targetLocator}")));
    }

    public Task<StepExecutionResult> ExecuteStepAsync(
        ActionType actionType,
        ObjectRef? objectRef,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ExecutedStepCount++;

        if (!IsConnected)
        {
            return Task.FromResult(new StepExecutionResult(
                StepOutcome.CommunicationLost,
                VerificationPerformed: false,
                DurationMs: 0,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Adapter is not connected.")));
        }

        if (!_capabilities.SupportedActionTypes.Contains(actionType))
        {
            return Task.FromResult(new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                DurationMs: 0,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, $"Unsupported action '{actionType}'.")));
        }

        if (_stepResultQueue.Count > 0)
        {
            return Task.FromResult(_stepResultQueue.Dequeue());
        }

        return Task.FromResult(new StepExecutionResult(
            StepOutcome.Match,
            VerificationPerformed: true,
            DurationMs: 5,
            ActualResult: expectedResult));
    }

    public Task<EvidenceCaptureResult> CaptureEvidenceAsync(
        EvidenceType evidenceType,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(NextEvidenceResult);

    public Task<HealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(NextHealthStatus);

    public void RequestCancel() => CancelRequested = true;

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        DisconnectCallCount++;
        IsConnected = false;
        IsApplicationReady = false;
        return Task.CompletedTask;
    }
}
