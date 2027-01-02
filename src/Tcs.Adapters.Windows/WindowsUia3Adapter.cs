using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Tcs.Adapters.Abstractions;
using FlaUIApplication = FlaUI.Core.Application;
using FlaUIControlType = FlaUI.Core.Definitions.ControlType;

namespace Tcs.Adapters.Windows;

/// <summary>
/// Windows desktop implementation of <see cref="ITestTargetAdapter"/> backed by
/// FlaUI / UIA3 (4.x). Reports factual observations only; Core/Application owns PASS/FAIL/BLOCKED.
/// </summary>
public sealed class WindowsUia3Adapter : ITestTargetAdapter, IDisposable
{
    public const string AdapterVersion = "flaui-uia3-4.0.0";

    private static readonly IReadOnlySet<ActionType> SupportedActions = new HashSet<ActionType>
    {
        ActionType.ApplicationLaunch,
        ActionType.ApplicationAttach,
        ActionType.Connect,
        ActionType.Click,
        ActionType.DoubleClick,
        ActionType.RightClick,
        ActionType.Type,
        ActionType.Clear,
        ActionType.KeyPress,
        ActionType.Select,
        ActionType.Check,
        ActionType.Uncheck,
        ActionType.Scroll,
        ActionType.DragDrop,
        ActionType.WaitForObject,
        ActionType.WaitForState,
        ActionType.WaitForText,
        ActionType.VerifyExists,
        ActionType.VerifyVisible,
        ActionType.VerifyText,
        ActionType.VerifyValue,
        ActionType.VerifyState,
        ActionType.CaptureEvidence,
        ActionType.ConnectionHealthCheck,
        ActionType.TargetReconnect
    };

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<string, CachedElement> _objectCache = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    private UIA3Automation? _automation;
    private FlaUIApplication? _application;
    private Window? _mainWindow;
    private WindowsAdapterOptions? _options;
    private ApplicationInfo? _lastApplicationInfo;
    private PreparationMode? _lastPreparationMode;
    private bool _ownsProcess;
    private bool _isConnected;
    private volatile bool _cancelRequested;

    public bool IsConnected => _isConnected;

    public Task<ConnectResult> ConnectAsync(
        ConnectionInfo connectionInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);

        lock (_sync)
        {
            if (_isConnected)
            {
                // Connect must be idempotent (Contract Sec 4.1).
                return Task.FromResult(new ConnectResult(true, AdapterVersion));
            }

            try
            {
                _options = WindowsAdapterOptions.FromConnectionInfo(connectionInfo);
                _automation = new UIA3Automation();
                _cancelRequested = false;
                _isConnected = true;
                return Task.FromResult(new ConnectResult(true, AdapterVersion));
            }
            catch (Exception ex)
            {
                CleanupAutomationOnly();
                return Task.FromResult(new ConnectResult(
                    false,
                    AdapterVersion,
                    new FailureInfo(
                        FailureCategoryHint.ConfigurationFailure,
                        $"Invalid Windows adapter connection settings: {ex.Message}",
                        Code: "WIN_CONFIG_INVALID",
                        TechnicalDetails: ex.ToString())));
            }
        }
    }

    public Task<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CapabilitySet(
            AdapterKind.Windows,
            SupportedActions,
            SupportsScreenshotEvidence: true,
            SupportsHealthCheck: true));

    public Task<PrepareResult> PrepareApplicationAsync(
        PreparationMode mode,
        ApplicationInfo applicationInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applicationInfo);

        return Task.Run(() => PrepareApplicationCore(mode, applicationInfo), cancellationToken);
    }

    private PrepareResult PrepareApplicationCore(PreparationMode mode, ApplicationInfo applicationInfo)
    {
        lock (_sync)
        {
            if (!_isConnected || _options is null || _automation is null)
            {
                return new PrepareResult(
                    false,
                    new FailureInfo(
                        FailureCategoryHint.CommunicationFailure,
                        "Windows adapter is not connected.",
                        Code: "WIN_NOT_CONNECTED"));
            }

            var merged = _options.MergeApplicationInfo(applicationInfo);
            _objectCache.Clear();
            ReleaseApplicationHandleOnly();

            try
            {
                switch (mode)
                {
                    case PreparationMode.Automatic:
                    {
                        if (!WindowsAdapterOptions.TryValidateExecutablePath(merged.ExecutablePath, out var fullPath) ||
                            fullPath is null)
                        {
                            return new PrepareResult(
                                false,
                                new FailureInfo(
                                    FailureCategoryHint.ConfigurationFailure,
                                    "AUTOMATIC Windows mode requires an existing executable path.",
                                    Code: "WIN_EXE_INVALID"));
                        }

                        var startInfo = new ProcessStartInfo
                        {
                            FileName = fullPath,
                            Arguments = merged.Arguments ?? string.Empty,
                            WorkingDirectory = merged.WorkingDirectory ?? Path.GetDirectoryName(fullPath) ?? string.Empty,
                            UseShellExecute = false
                        };

                        var app = FlaUIApplication.Launch(startInfo);
                        _ownsProcess = true;
                        _application = app;
                        _options = merged;
                        _lastApplicationInfo = applicationInfo;
                        _lastPreparationMode = mode;

                        var window = WaitForMainWindow(app, _automation, TimeSpan.FromMilliseconds(merged.DefaultTimeoutMs));
                        if (window is null)
                        {
                            ReleaseApplicationHandleOnly();
                            return new PrepareResult(
                                false,
                                new FailureInfo(
                                    FailureCategoryHint.EnvironmentFailure,
                                    $"Launched '{Path.GetFileName(fullPath)}' but its main window did not appear within {merged.DefaultTimeoutMs} ms.",
                                    Code: "WIN_MAIN_WINDOW_TIMEOUT"));
                        }

                        _mainWindow = window;
                        TryFocusWindow(window);
                        return new PrepareResult(true);
                    }

                    case PreparationMode.AlreadyRunning:
                    case PreparationMode.Manual:
                    {
                        var attachResult = AttachToExistingProcess(merged, applicationInfo, _automation);
                        if (!attachResult.Ready)
                        {
                            return attachResult;
                        }

                        _options = merged;
                        _lastApplicationInfo = applicationInfo;
                        _lastPreparationMode = mode;
                        return attachResult;
                    }

                    default:
                        return new PrepareResult(
                            false,
                            new FailureInfo(
                                FailureCategoryHint.ConfigurationFailure,
                                $"Unsupported preparation mode '{mode}'.",
                                Code: "WIN_MODE_INVALID"));
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                ReleaseApplicationHandleOnly();
                return new PrepareResult(
                    false,
                    new FailureInfo(
                        FailureCategoryHint.EnvironmentFailure,
                        $"Failed to launch or access Windows application: {ex.Message}",
                        Code: "WIN_PREPARE_FAILED",
                        TechnicalDetails: ex.ToString()));
            }
            catch (Exception ex)
            {
                ReleaseApplicationHandleOnly();
                return new PrepareResult(
                    false,
                    new FailureInfo(
                        FailureCategoryHint.AutomationFailure,
                        $"Unexpected error preparing Windows application: {ex.Message}",
                        Code: "WIN_PREPARE_ERROR",
                        TechnicalDetails: ex.ToString()));
            }
        }
    }

    public Task<IdentificationResult> IdentifyObjectAsync(
        string targetLocator,
        string identificationMethod,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => IdentifyObjectCore(targetLocator, identificationMethod, cancellationToken), cancellationToken);
    }

    private IdentificationResult IdentifyObjectCore(
        string targetLocator,
        string identificationMethod,
        CancellationToken cancellationToken)
    {
        if (_cancelRequested || cancellationToken.IsCancellationRequested)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    "Object identification canceled before starting.",
                    Code: "WIN_CANCELED"));
        }

        Window? window;
        UIA3Automation? automation;
        lock (_sync)
        {
            if (!IsProcessAndWindowAliveLocked(out var reason))
            {
                return new IdentificationResult(
                    IdentificationOutcome.NotFound,
                    Failure: new FailureInfo(
                        FailureCategoryHint.CommunicationFailure,
                        reason,
                        Code: "WIN_WINDOW_CLOSED"));
            }

            window = _mainWindow;
            automation = _automation;
        }

        WindowsLocator parsed;
        try
        {
            parsed = WindowsLocator.Parse(targetLocator, identificationMethod);
        }
        catch (Exception ex)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(
                    FailureCategoryHint.MappingException,
                    ex.Message,
                    Code: "WIN_LOCATOR_INVALID"));
        }

        try
        {
            var matches = FindElements(window!, automation!, parsed);
            if (matches.Length == 0)
            {
                return new IdentificationResult(
                    IdentificationOutcome.NotFound,
                    Failure: new FailureInfo(
                        FailureCategoryHint.MappingException,
                        $"No Windows UIA3 element matched {parsed.Strategy} locator '{parsed.Value}'.",
                        Code: "WIN_ELEMENT_NOT_FOUND"));
            }

            var handle = Guid.NewGuid().ToString("N");
            _objectCache[handle] = new CachedElement(matches[0], parsed);

            if (matches.Length > 1)
            {
                return new IdentificationResult(
                    IdentificationOutcome.Candidate,
                    new ObjectRef(handle),
                    CandidateDetails: $"{matches.Length} Windows UIA3 elements matched {parsed.Strategy} locator '{parsed.Value}'. Engineer confirmation required.");
            }

            return new IdentificationResult(IdentificationOutcome.Found, new ObjectRef(handle));
        }
        catch (Exception ex) when (IsCommunicationLossException(ex))
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(
                    FailureCategoryHint.CommunicationFailure,
                    $"Lost communication with Windows target during object identification: {ex.Message}",
                    Code: "WIN_COMM_LOST",
                    TechnicalDetails: ex.ToString()));
        }
        catch (Exception ex)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    ex.Message,
                    Code: "WIN_IDENTIFY_ERROR",
                    TechnicalDetails: ex.ToString()));
        }
    }

    public Task<StepExecutionResult> ExecuteStepAsync(
        ActionType actionType,
        ObjectRef? objectRef,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ExecuteStepCore(actionType, objectRef, parameters, expectedResult, timeout, cancellationToken), cancellationToken);
    }

    private StepExecutionResult ExecuteStepCore(
        ActionType actionType,
        ObjectRef? objectRef,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        // Respect step-boundary cancellation hint (Contract Sec 9.2).
        if (_cancelRequested || cancellationToken.IsCancellationRequested)
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    "Step execution canceled before starting.",
                    Code: "WIN_CANCELED"));
        }

        if (!SupportedActions.Contains(actionType))
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.ConfigurationFailure,
                    $"Action '{actionType}' is not supported by Windows UIA3 adapter.",
                    Code: "WIN_ACTION_UNSUPPORTED"));
        }

        var effectiveTimeout = timeout <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(_options?.DefaultTimeoutMs ?? 10_000)
            : timeout;

        try
        {
            switch (actionType)
            {
                case ActionType.Connect:
                {
                    if (_isConnected)
                    {
                        return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, $"Connected ({AdapterVersion})");
                    }

                    var conn = new ConnectionInfo(
                        HostIdentifier: GetParam(parameters, "host"),
                        Properties: parameters);
                    var connectResult = ConnectAsync(conn, cancellationToken).GetAwaiter().GetResult();
                    return connectResult.Connected
                        ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, connectResult.AdapterVersion)
                        : new StepExecutionResult(StepOutcome.EnvironmentError, false, sw.ElapsedMilliseconds, Failure: connectResult.Failure);
                }

                case ActionType.ApplicationLaunch:
                {
                    var exePath = GetParam(parameters, WindowsAdapterOptions.ExecutablePathProperty)
                                  ?? _options?.ExecutablePath
                                  ?? _lastApplicationInfo?.ExecutablePath;
                    var args = GetParam(parameters, WindowsAdapterOptions.ArgumentsProperty)
                               ?? _options?.Arguments;
                    var appName = GetParam(parameters, "name") ?? _lastApplicationInfo?.Name ?? Path.GetFileName(exePath) ?? "WindowsApp";
                    var prep = PrepareApplicationCore(PreparationMode.Automatic, new ApplicationInfo(appName, exePath, args));
                    return prep.Ready
                        ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, $"Launched {appName}")
                        : new StepExecutionResult(StepOutcome.EnvironmentError, false, sw.ElapsedMilliseconds, Failure: prep.Failure);
                }

                case ActionType.ApplicationAttach:
                {
                    var appName = GetParam(parameters, "name") ?? _lastApplicationInfo?.Name ?? "WindowsApp";
                    var exePath = GetParam(parameters, WindowsAdapterOptions.ExecutablePathProperty) ?? _options?.ExecutablePath;
                    var prep = PrepareApplicationCore(PreparationMode.AlreadyRunning, new ApplicationInfo(appName, exePath));
                    return prep.Ready
                        ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, $"Attached to {appName}")
                        : new StepExecutionResult(StepOutcome.CommunicationLost, false, sw.ElapsedMilliseconds, Failure: prep.Failure);
                }

                case ActionType.TargetReconnect:
                {
                    var reconnect = ReconnectCore();
                    return reconnect.Ready
                        ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Reconnected")
                        : new StepExecutionResult(StepOutcome.CommunicationLost, false, sw.ElapsedMilliseconds, Failure: reconnect.Failure);
                }

                case ActionType.ConnectionHealthCheck:
                {
                    var health = CheckHealthCore();
                    return health.Healthy
                        ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, health.Detail)
                        : new StepExecutionResult(
                            StepOutcome.CommunicationLost,
                            VerificationPerformed: false,
                            sw.ElapsedMilliseconds,
                            Failure: new FailureInfo(
                                FailureCategoryHint.CommunicationFailure,
                                health.Detail ?? "Windows target unhealthy.",
                                Code: "WIN_UNHEALTHY"));
                }

                case ActionType.CaptureEvidence:
                {
                    var shot = CaptureEvidenceCore(EvidenceType.Screenshot);
                    return shot.Captured
                        ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, $"Captured {shot.FileBytes?.Length ?? 0} bytes")
                        : new StepExecutionResult(StepOutcome.AdapterError, false, sw.ElapsedMilliseconds, Failure: shot.Failure);
                }
            }

            Window window;
            UIA3Automation automation;
            lock (_sync)
            {
                if (!IsProcessAndWindowAliveLocked(out var reason))
                {
                    return new StepExecutionResult(
                        StepOutcome.CommunicationLost,
                        VerificationPerformed: false,
                        sw.ElapsedMilliseconds,
                        Failure: new FailureInfo(
                            FailureCategoryHint.CommunicationFailure,
                            reason,
                            Code: "WIN_WINDOW_CLOSED"));
                }

                window = _mainWindow!;
                automation = _automation!;
            }

            if (actionType == ActionType.WaitForText)
            {
                return ExecuteWaitForText(window, automation, objectRef, parameters, expectedResult, effectiveTimeout, sw);
            }

            if (objectRef is null || !_objectCache.TryGetValue(objectRef.Handle, out var cached))
            {
                return new StepExecutionResult(
                    StepOutcome.ObjectUnavailable,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(
                        FailureCategoryHint.MappingException,
                        "Object reference is missing or expired.",
                        Code: "WIN_OBJECT_UNAVAILABLE"));
            }

            return ExecuteElementAction(window, automation, actionType, cached, parameters, expectedResult, effectiveTimeout, sw);
        }
        catch (TimeoutException ex)
        {
            return new StepExecutionResult(
                StepOutcome.TimedOutUnverified,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    GetTimeoutCategoryHint(),
                    ex.Message,
                    Code: "WIN_TIMEOUT",
                    TechnicalDetails: ex.ToString()));
        }
        catch (ElementNotAvailableException ex)
        {
            return new StepExecutionResult(
                StepOutcome.ObjectUnavailable,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.MappingException,
                    $"Target UIA3 element is no longer available: {ex.Message}",
                    Code: "WIN_ELEMENT_UNAVAILABLE",
                    TechnicalDetails: ex.ToString()));
        }
        catch (PatternNotSupportedException ex)
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    $"Required UIA3 control pattern is not supported: {ex.Message}",
                    Code: "WIN_PATTERN_UNSUPPORTED",
                    TechnicalDetails: ex.ToString()));
        }
        catch (PropertyNotSupportedException ex)
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    $"Required UIA3 property is not supported: {ex.Message}",
                    Code: "WIN_PROPERTY_UNSUPPORTED",
                    TechnicalDetails: ex.ToString()));
        }
        catch (Exception ex) when (IsCommunicationLossException(ex))
        {
            return new StepExecutionResult(
                StepOutcome.CommunicationLost,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.CommunicationFailure,
                    $"Lost communication with Windows target: {ex.Message}",
                    Code: "WIN_COMM_LOST",
                    TechnicalDetails: ex.ToString()));
        }
        catch (Exception ex)
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    ex.Message,
                    Code: "WIN_STEP_ERROR",
                    TechnicalDetails: ex.ToString()));
        }
    }

    public Task<EvidenceCaptureResult> CaptureEvidenceAsync(
        EvidenceType evidenceType,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CaptureEvidenceCore(evidenceType), cancellationToken);
    }

    private EvidenceCaptureResult CaptureEvidenceCore(EvidenceType evidenceType)
    {
        if (evidenceType != EvidenceType.Screenshot)
        {
            return new EvidenceCaptureResult(
                false,
                Failure: new FailureInfo(
                    FailureCategoryHint.ConfigurationFailure,
                    $"Evidence type '{evidenceType}' is not supported by Windows UIA3 adapter.",
                    Code: "WIN_EVIDENCE_UNSUPPORTED"));
        }

        Window? window;
        lock (_sync)
        {
            window = _mainWindow;
        }

        try
        {
            CaptureImage? capture = null;
            if (window is not null)
            {
                try
                {
                    capture = Capture.Element(window);
                }
                catch
                {
                    // Fallback to full screen capture if window handle cannot be directly captured.
                    capture = Capture.MainScreen();
                }
            }
            else
            {
                capture = Capture.MainScreen();
            }

            using (capture)
            using (var ms = new MemoryStream())
            {
                capture.Bitmap.Save(ms, ImageFormat.Png);
                return new EvidenceCaptureResult(true, ms.ToArray());
            }
        }
        catch (Exception ex)
        {
            return new EvidenceCaptureResult(
                false,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    $"Windows screenshot capture failed: {ex.Message}",
                    Code: "WIN_SCREENSHOT_FAILED",
                    TechnicalDetails: ex.ToString()));
        }
    }

    public Task<HealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CheckHealthCore());

    private HealthStatus CheckHealthCore()
    {
        lock (_sync)
        {
            if (!_isConnected || _automation is null)
            {
                return new HealthStatus(false, "Windows adapter is not connected.");
            }

            if (!IsProcessAndWindowAliveLocked(out var reason))
            {
                return new HealthStatus(false, reason);
            }

            var title = SafeGetName(_mainWindow!) ?? _application!.Name;
            return new HealthStatus(true, $"Connected (PID {_application!.ProcessId}, '{title}')");
        }
    }

    /// <summary>
    /// Best-effort step-boundary cancellation hint (Adapter Interface Contract v0.2 Sec 9.2).
    /// Any already in-flight UIA3 action completes naturally; subsequent identification and
    /// step calls return cancellation without starting.
    /// </summary>
    public void RequestCancel() => _cancelRequested = true;

    public void ResetCancel() => _cancelRequested = false;

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            DisconnectCoreLocked();
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisconnectCoreLocked();
        }
    }

    private PrepareResult ReconnectCore()
    {
        lock (_sync)
        {
            if (_options is null)
            {
                return new PrepareResult(
                    false,
                    new FailureInfo(
                        FailureCategoryHint.CommunicationFailure,
                        "Cannot reconnect before ConnectAsync has been called.",
                        Code: "WIN_NOT_CONNECTED"));
            }

            _objectCache.Clear();
            ReleaseApplicationHandleOnly();
            _automation?.Dispose();
            _automation = new UIA3Automation();
            _isConnected = true;

            var appInfo = _lastApplicationInfo ?? new ApplicationInfo("WindowsApp", _options.ExecutablePath, _options.Arguments);
            // Reconnect prefers attaching to an existing process if available.
            var attach = AttachToExistingProcess(_options, appInfo, _automation);
            if (attach.Ready)
            {
                return attach;
            }

            if (_lastPreparationMode == PreparationMode.Automatic &&
                WindowsAdapterOptions.TryValidateExecutablePath(_options.ExecutablePath, out _))
            {
                return PrepareApplicationCore(PreparationMode.Automatic, appInfo);
            }

            return attach;
        }
    }

    private PrepareResult AttachToExistingProcess(
        WindowsAdapterOptions options,
        ApplicationInfo applicationInfo,
        UIA3Automation automation)
    {
        Process? process = null;

        if (options.ProcessId is { } pid)
        {
            try
            {
                var candidate = Process.GetProcessById(pid);
                if (!candidate.HasExited)
                {
                    process = candidate;
                }
            }
            catch (ArgumentException)
            {
                return new PrepareResult(
                    false,
                    new FailureInfo(
                        FailureCategoryHint.CommunicationFailure,
                        $"No running process found with PID {pid}.",
                        Code: "WIN_PROCESS_NOT_FOUND"));
            }
        }

        if (process is null)
        {
            var processNameCandidate = options.ProcessName;
            if (string.IsNullOrWhiteSpace(processNameCandidate) && !string.IsNullOrWhiteSpace(options.ExecutablePath))
            {
                processNameCandidate = Path.GetFileNameWithoutExtension(options.ExecutablePath);
            }

            if (!string.IsNullOrWhiteSpace(processNameCandidate))
            {
                var normalized = processNameCandidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? processNameCandidate[..^4]
                    : processNameCandidate;
                process = Process.GetProcessesByName(normalized)
                    .FirstOrDefault(p => !p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                    ?? Process.GetProcessesByName(normalized).FirstOrDefault(p => !p.HasExited);
            }
        }

        if (process is null && !string.IsNullOrWhiteSpace(options.WindowTitle))
        {
            var title = options.WindowTitle;
            process = Process.GetProcesses()
                .FirstOrDefault(p =>
                {
                    try
                    {
                        return !p.HasExited &&
                               p.MainWindowHandle != IntPtr.Zero &&
                               p.MainWindowTitle.Contains(title, StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        return false;
                    }
                });
        }

        if (process is null && !string.IsNullOrWhiteSpace(applicationInfo.Name))
        {
            var name = applicationInfo.Name;
            process = Process.GetProcesses()
                .FirstOrDefault(p =>
                {
                    try
                    {
                        return !p.HasExited &&
                               p.MainWindowHandle != IntPtr.Zero &&
                               (string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase) ||
                                p.MainWindowTitle.Contains(name, StringComparison.OrdinalIgnoreCase));
                    }
                    catch
                    {
                        return false;
                    }
                });
        }

        if (process is null)
        {
            return new PrepareResult(
                false,
                new FailureInfo(
                    FailureCategoryHint.CommunicationFailure,
                    "No matching running Windows application process was found to attach to.",
                    Code: "WIN_PROCESS_NOT_FOUND"));
        }

        var app = FlaUIApplication.Attach(process);
        var window = WaitForMainWindow(app, automation, TimeSpan.FromMilliseconds(options.DefaultTimeoutMs));
        if (window is null)
        {
            app.Dispose();
            return new PrepareResult(
                false,
                new FailureInfo(
                    FailureCategoryHint.CommunicationFailure,
                    $"Attached to process '{process.ProcessName}' (PID {process.Id}), but no main window was reachable.",
                    Code: "WIN_MAIN_WINDOW_TIMEOUT"));
        }

        _ownsProcess = false;
        _application = app;
        _mainWindow = window;
        return new PrepareResult(true);
    }

    private StepExecutionResult ExecuteWaitForText(
        Window window,
        UIA3Automation automation,
        ObjectRef? objectRef,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        Stopwatch sw)
    {
        var targetText = GetParam(parameters, "text") ?? expectedResult ?? string.Empty;
        var deadline = sw.Elapsed + timeout;

        while (true)
        {
            if (objectRef is not null && _objectCache.TryGetValue(objectRef.Handle, out var cached))
            {
                var current = SafeRefreshAndReadText(window, automation, cached);
                if (current is not null && current.Contains(targetText, StringComparison.Ordinal))
                {
                    return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, current);
                }
            }
            else
            {
                var matches = window.FindAllDescendants(automation.ConditionFactory.ByName(targetText));
                if (matches.Length > 0)
                {
                    return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, targetText);
                }
            }

            if (sw.Elapsed >= deadline)
            {
                // Contract Sec 6.3: never convert a timeout into a synthetic Mismatch.
                return new StepExecutionResult(
                    StepOutcome.TimedOutUnverified,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(
                        GetTimeoutCategoryHint(),
                        $"Timed out after {sw.ElapsedMilliseconds} ms waiting for text '{targetText}'.",
                        Code: "WIN_WAIT_TEXT_TIMEOUT"));
            }

            Thread.Sleep(PollInterval);
        }
    }

    private StepExecutionResult ExecuteElementAction(
        Window window,
        UIA3Automation automation,
        ActionType actionType,
        CachedElement cached,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        Stopwatch sw)
    {
        var element = cached.Element;

        switch (actionType)
        {
            case ActionType.Click:
                PerformClick(element, parameters);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Clicked");

            case ActionType.DoubleClick:
                EnsureElementAvailable(element);
                element.DoubleClick();
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Double-clicked");

            case ActionType.RightClick:
                EnsureElementAvailable(element);
                element.RightClick();
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Right-clicked");

            case ActionType.Type:
            {
                var value = GetParam(parameters, "value") ?? GetParam(parameters, "text") ?? string.Empty;
                PerformType(element, value);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Value entered");
            }

            case ActionType.Clear:
                PerformType(element, string.Empty);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Cleared");

            case ActionType.KeyPress:
            {
                var keyName = GetParam(parameters, "key") ?? "Enter";
                PerformKeyPress(element, keyName);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, keyName);
            }

            case ActionType.Select:
            {
                var option = GetParam(parameters, "value") ?? GetParam(parameters, "label") ?? expectedResult ?? string.Empty;
                PerformSelect(element, option);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, option);
            }

            case ActionType.Check:
                PerformSetToggleState(element, ToggleState.On);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Checked");

            case ActionType.Uncheck:
                PerformSetToggleState(element, ToggleState.Off);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Unchecked");

            case ActionType.Scroll:
                EnsureElementAvailable(element);
                if (element.Patterns.ScrollItem.IsSupported)
                {
                    element.Patterns.ScrollItem.Pattern.ScrollIntoView();
                }
                else
                {
                    element.Focus();
                }
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Scrolled into view");

            case ActionType.DragDrop:
            {
                var targetLocator = GetParam(parameters, "target") ?? GetParam(parameters, "destination");
                if (string.IsNullOrWhiteSpace(targetLocator))
                {
                    return new StepExecutionResult(
                        StepOutcome.AdapterError,
                        VerificationPerformed: false,
                        sw.ElapsedMilliseconds,
                        Failure: new FailureInfo(
                            FailureCategoryHint.ConfigurationFailure,
                            "DragDrop requires a 'target' locator parameter.",
                            Code: "WIN_DRAG_TARGET_MISSING"));
                }

                var targetMatches = FindElements(window, automation, WindowsLocator.Parse(targetLocator, null));
                if (targetMatches.Length == 0)
                {
                    return new StepExecutionResult(
                        StepOutcome.ObjectUnavailable,
                        VerificationPerformed: false,
                        sw.ElapsedMilliseconds,
                        Failure: new FailureInfo(
                            FailureCategoryHint.MappingException,
                            $"DragDrop target locator '{targetLocator}' was not found.",
                            Code: "WIN_DRAG_TARGET_NOT_FOUND"));
                }

                var fromPoint = element.GetClickablePoint();
                var toPoint = targetMatches[0].GetClickablePoint();
                Mouse.Drag(fromPoint, toPoint);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Dragged and dropped");
            }

            case ActionType.WaitForObject:
                return WaitForObject(window, automation, cached.Locator, timeout, sw);

            case ActionType.WaitForState:
            {
                var desiredState = (GetParam(parameters, "state") ?? expectedResult ?? "enabled").Trim();
                return WaitForState(window, automation, cached, desiredState, timeout, sw);
            }

            case ActionType.VerifyExists:
            {
                var exists = FindElements(window, automation, cached.Locator).Length > 0;
                return exists
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Exists")
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        "Not found",
                        new FailureInfo(
                            FailureCategoryHint.TestFailure,
                            $"Expected UIA3 element '{cached.Locator.Value}' to exist.",
                            Code: "WIN_VERIFY_EXISTS_FAILED"));
            }

            case ActionType.VerifyVisible:
            {
                var refreshed = RefreshElement(window, automation, cached);
                var visible = refreshed is not null && !IsOffscreen(refreshed);
                return visible
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Visible")
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        "Hidden",
                        new FailureInfo(
                            FailureCategoryHint.TestFailure,
                            $"Expected UIA3 element '{cached.Locator.Value}' to be visible.",
                            Code: "WIN_VERIFY_VISIBLE_FAILED"));
            }

            case ActionType.VerifyText:
            {
                var actual = ReadElementText(RefreshRequired(window, automation, cached));
                var expected = (expectedResult ?? GetParam(parameters, "expected") ?? string.Empty).Trim();
                var trimmedActual = actual.Trim();
                return string.Equals(trimmedActual, expected, StringComparison.Ordinal)
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, trimmedActual)
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        trimmedActual,
                        new FailureInfo(
                            FailureCategoryHint.TestFailure,
                            $"Expected text '{expected}', observed '{trimmedActual}'.",
                            Code: "WIN_TEXT_MISMATCH"));
            }

            case ActionType.VerifyValue:
            {
                var actual = ReadElementValue(RefreshRequired(window, automation, cached));
                var expected = expectedResult ?? GetParam(parameters, "expected") ?? string.Empty;
                return string.Equals(actual, expected, StringComparison.Ordinal)
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, actual)
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        actual,
                        new FailureInfo(
                            FailureCategoryHint.TestFailure,
                            $"Expected value '{expected}', observed '{actual}'.",
                            Code: "WIN_VALUE_MISMATCH"));
            }

            case ActionType.VerifyState:
            {
                var target = RefreshRequired(window, automation, cached);
                var desiredState = (expectedResult ?? GetParam(parameters, "state") ?? string.Empty).Trim();
                var (matches, observed) = EvaluateState(target, desiredState);
                return matches
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, observed)
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        observed,
                        new FailureInfo(
                            FailureCategoryHint.TestFailure,
                            $"Expected state '{desiredState}', observed '{observed}'.",
                            Code: "WIN_STATE_MISMATCH"));
            }

            default:
                return new StepExecutionResult(
                    StepOutcome.AdapterError,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(
                        FailureCategoryHint.ConfigurationFailure,
                        $"Action '{actionType}' is not supported by Windows UIA3 adapter.",
                        Code: "WIN_ACTION_UNSUPPORTED"));
        }
    }

    private StepExecutionResult WaitForObject(
        Window window,
        UIA3Automation automation,
        WindowsLocator locator,
        TimeSpan timeout,
        Stopwatch sw)
    {
        var deadline = sw.Elapsed + timeout;
        while (true)
        {
            var matches = FindElements(window, automation, locator);
            if (matches.Length > 0 && !IsOffscreen(matches[0]))
            {
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Visible");
            }

            if (sw.Elapsed >= deadline)
            {
                return new StepExecutionResult(
                    StepOutcome.TimedOutUnverified,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(
                        GetTimeoutCategoryHint(),
                        $"Timed out after {sw.ElapsedMilliseconds} ms waiting for object '{locator.Value}'.",
                        Code: "WIN_WAIT_OBJECT_TIMEOUT"));
            }

            Thread.Sleep(PollInterval);
        }
    }

    private StepExecutionResult WaitForState(
        Window window,
        UIA3Automation automation,
        CachedElement cached,
        string desiredState,
        TimeSpan timeout,
        Stopwatch sw)
    {
        var deadline = sw.Elapsed + timeout;
        while (true)
        {
            var element = RefreshElement(window, automation, cached);
            if (element is not null)
            {
                var (matches, observed) = EvaluateState(element, desiredState);
                if (matches)
                {
                    return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, observed);
                }
            }

            if (sw.Elapsed >= deadline)
            {
                return new StepExecutionResult(
                    StepOutcome.TimedOutUnverified,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(
                        GetTimeoutCategoryHint(),
                        $"Timed out after {sw.ElapsedMilliseconds} ms waiting for state '{desiredState}' on '{cached.Locator.Value}'.",
                        Code: "WIN_WAIT_STATE_TIMEOUT"));
            }

            Thread.Sleep(PollInterval);
        }
    }

    private static AutomationElement[] FindElements(Window window, UIA3Automation automation, WindowsLocator locator)
    {
        var cf = automation.ConditionFactory;

        if (locator.Strategy == WindowsLocatorStrategy.XPath)
        {
            return window.FindAllByXPath(locator.Value);
        }

        ConditionBase condition = locator.Strategy switch
        {
            WindowsLocatorStrategy.AutomationId => cf.ByAutomationId(locator.Value),
            WindowsLocatorStrategy.Name => cf.ByName(locator.Value),
            WindowsLocatorStrategy.ClassName => cf.ByClassName(locator.Value),
            WindowsLocatorStrategy.ControlType => cf.ByControlType(ParseControlType(locator.Value)),
            WindowsLocatorStrategy.Composite => BuildCompositeCondition(cf, locator),
            _ => throw new ArgumentOutOfRangeException(nameof(locator), locator.Strategy, null)
        };

        return window.FindAllDescendants(condition);
    }

    private static ConditionBase BuildCompositeCondition(ConditionFactory cf, WindowsLocator locator)
    {
        var parts = new List<ConditionBase>();
        if (!string.IsNullOrWhiteSpace(locator.AutomationId))
        {
            parts.Add(cf.ByAutomationId(locator.AutomationId));
        }

        if (!string.IsNullOrWhiteSpace(locator.Name))
        {
            parts.Add(cf.ByName(locator.Name));
        }

        if (!string.IsNullOrWhiteSpace(locator.ClassName))
        {
            parts.Add(cf.ByClassName(locator.ClassName));
        }

        if (!string.IsNullOrWhiteSpace(locator.ControlType))
        {
            parts.Add(cf.ByControlType(ParseControlType(locator.ControlType)));
        }

        if (parts.Count == 1)
        {
            return parts[0];
        }

        ConditionBase combined = parts[0];
        for (var i = 1; i < parts.Count; i++)
        {
            combined = combined.And(parts[i]);
        }

        return combined;
    }

    private static FlaUIControlType ParseControlType(string value)
    {
        if (Enum.TryParse<FlaUIControlType>(value, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        throw new FormatException($"Unsupported UIA3 ControlType '{value}'.");
    }

    private static void PerformClick(AutomationElement element, IReadOnlyDictionary<string, string>? parameters)
    {
        EnsureElementAvailable(element);
        var forcePhysical = string.Equals(GetParam(parameters, "physical"), "true", StringComparison.OrdinalIgnoreCase);

        if (!forcePhysical && element.Patterns.Invoke.IsSupported)
        {
            element.Patterns.Invoke.Pattern.Invoke();
            return;
        }

        if (!forcePhysical && element.Patterns.Toggle.IsSupported)
        {
            element.Patterns.Toggle.Pattern.Toggle();
            return;
        }

        element.Click();
    }

    private static void PerformType(AutomationElement element, string value)
    {
        EnsureElementAvailable(element);

        if (element.Patterns.Value.IsSupported)
        {
            element.Patterns.Value.Pattern.SetValue(value);
            return;
        }

        element.Focus();
        Keyboard.Type(value);
    }

    private static void PerformKeyPress(AutomationElement element, string keyName)
    {
        EnsureElementAvailable(element);
        element.Focus();

        if (TryMapVirtualKey(keyName, out var vk))
        {
            Keyboard.Press(vk);
            Keyboard.Release(vk);
            return;
        }

        Keyboard.Type(keyName);
    }

    private static void PerformSelect(AutomationElement element, string option)
    {
        EnsureElementAvailable(element);

        if (element.ControlType == FlaUIControlType.ComboBox)
        {
            var combo = element.AsComboBox();
            var item = combo.Items.FirstOrDefault(i =>
                string.Equals(i.Text, option, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.Name, option, StringComparison.OrdinalIgnoreCase));

            if (item is null)
            {
                // Expand once for virtualized/lazy combo boxes (common in WPF).
                combo.Expand();
                Thread.Sleep(50);
                item = combo.Items.FirstOrDefault(i =>
                    string.Equals(i.Text, option, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(i.Name, option, StringComparison.OrdinalIgnoreCase));
            }

            if (item is null)
            {
                throw new ElementNotAvailableException($"ComboBox item '{option}' was not found.");
            }

            item.Select();
            if (combo.Patterns.ExpandCollapse.IsSupported &&
                combo.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Expanded)
            {
                combo.Collapse();
            }

            return;
        }

        if (element.ControlType == FlaUIControlType.List)
        {
            var list = element.AsListBox();
            var listItem = list.Items.FirstOrDefault(i =>
                string.Equals(i.Text, option, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.Name, option, StringComparison.OrdinalIgnoreCase))
                ?? throw new ElementNotAvailableException($"ListBox item '{option}' was not found.");
            listItem.Select();
            return;
        }

        if (element.Patterns.SelectionItem.IsSupported)
        {
            element.Patterns.SelectionItem.Pattern.Select();
            return;
        }

        throw new PatternNotSupportedException(
            $"Element '{SafeGetName(element)}' does not support selection.",
            element.Automation.PatternLibrary.SelectionItemPattern);
    }

    private static void PerformSetToggleState(AutomationElement element, ToggleState desired)
    {
        EnsureElementAvailable(element);

        if (!element.Patterns.Toggle.IsSupported)
        {
            throw new PatternNotSupportedException(
                $"Element '{SafeGetName(element)}' does not support UIA3 Toggle pattern.",
                element.Automation.PatternLibrary.TogglePattern);
        }

        var pattern = element.Patterns.Toggle.Pattern;
        var guard = 0;
        while (pattern.ToggleState.Value != desired && guard < 3)
        {
            pattern.Toggle();
            guard++;
        }
    }

    private static (bool Matches, string Observed) EvaluateState(AutomationElement element, string desiredState)
    {
        var normalized = desiredState.Trim().ToUpperInvariant();
        return normalized switch
        {
            "ENABLED" => (element.IsEnabled, element.IsEnabled ? "enabled" : "disabled"),
            "DISABLED" => (!element.IsEnabled, element.IsEnabled ? "enabled" : "disabled"),
            "VISIBLE" => (!IsOffscreen(element), IsOffscreen(element) ? "hidden" : "visible"),
            "HIDDEN" or "OFFSCREEN" => (IsOffscreen(element), IsOffscreen(element) ? "hidden" : "visible"),
            "CHECKED" or "ON" => EvaluateToggleState(element, ToggleState.On),
            "UNCHECKED" or "OFF" => EvaluateToggleState(element, ToggleState.Off),
            "INDETERMINATE" => EvaluateToggleState(element, ToggleState.Indeterminate),
            "SELECTED" => EvaluateSelectedState(element, expected: true),
            "UNSELECTED" => EvaluateSelectedState(element, expected: false),
            _ => throw new FormatException($"Unsupported Windows element state '{desiredState}'.")
        };
    }

    private static (bool Matches, string Observed) EvaluateToggleState(AutomationElement element, ToggleState expected)
    {
        if (!element.Patterns.Toggle.IsSupported)
        {
            throw new PatternNotSupportedException(
                $"Element '{SafeGetName(element)}' does not support UIA3 Toggle pattern.",
                element.Automation.PatternLibrary.TogglePattern);
        }

        var current = element.Patterns.Toggle.Pattern.ToggleState.Value;
        return (current == expected, current.ToString().ToLowerInvariant());
    }

    private static (bool Matches, string Observed) EvaluateSelectedState(AutomationElement element, bool expected)
    {
        if (!element.Patterns.SelectionItem.IsSupported)
        {
            throw new PatternNotSupportedException(
                $"Element '{SafeGetName(element)}' does not support UIA3 SelectionItem pattern.",
                element.Automation.PatternLibrary.SelectionItemPattern);
        }

        var isSelected = element.Patterns.SelectionItem.Pattern.IsSelected.Value;
        return (isSelected == expected, isSelected ? "selected" : "unselected");
    }

    private static string ReadElementText(AutomationElement element)
    {
        if (element.Patterns.Text.IsSupported)
        {
            var text = element.Patterns.Text.Pattern.DocumentRange.GetText(-1);
            if (!string.IsNullOrEmpty(text))
            {
                return text;
            }
        }

        if (element.Patterns.Value.IsSupported)
        {
            var val = element.Patterns.Value.Pattern.Value.ValueOrDefault;
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }

        return SafeGetName(element) ?? string.Empty;
    }

    private static string ReadElementValue(AutomationElement element)
    {
        if (element.Patterns.Value.IsSupported)
        {
            return element.Patterns.Value.Pattern.Value.ValueOrDefault ?? string.Empty;
        }

        if (element.ControlType == FlaUIControlType.ComboBox)
        {
            return element.AsComboBox().SelectedItem?.Text ?? string.Empty;
        }

        return SafeGetName(element) ?? string.Empty;
    }

    private static string? SafeRefreshAndReadText(Window window, UIA3Automation automation, CachedElement cached)
    {
        try
        {
            var element = RefreshElement(window, automation, cached);
            return element is null ? null : ReadElementText(element);
        }
        catch
        {
            return null;
        }
    }

    private static AutomationElement RefreshRequired(Window window, UIA3Automation automation, CachedElement cached)
    {
        return RefreshElement(window, automation, cached)
               ?? throw new ElementNotAvailableException($"Element '{cached.Locator.Value}' is no longer available.");
    }

    private static AutomationElement? RefreshElement(Window window, UIA3Automation automation, CachedElement cached)
    {
        try
        {
            // Touching a property checks if cached reference is still valid.
            _ = cached.Element.IsAvailable;
            if (cached.Element.IsAvailable)
            {
                return cached.Element;
            }
        }
        catch
        {
            // Fall through to re-query by locator.
        }

        var found = FindElements(window, automation, cached.Locator);
        return found.Length > 0 ? found[0] : null;
    }

    private static void EnsureElementAvailable(AutomationElement element)
    {
        if (!element.IsAvailable)
        {
            throw new ElementNotAvailableException("Cached UIA3 element is no longer available.");
        }
    }

    private static bool IsOffscreen(AutomationElement element)
    {
        try
        {
            return element.Properties.IsOffscreen.ValueOrDefault;
        }
        catch
        {
            return true;
        }
    }

    private static string? SafeGetName(AutomationElement element)
    {
        try
        {
            return element.Name;
        }
        catch
        {
            return null;
        }
    }

    private static Window? WaitForMainWindow(FlaUIApplication app, UIA3Automation automation, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (app.HasExited)
            {
                return null;
            }

            try
            {
                var window = app.GetMainWindow(automation, TimeSpan.FromMilliseconds(250));
                if (window is not null)
                {
                    return window;
                }
            }
            catch
            {
                // Window handle may still be initializing.
            }

            Thread.Sleep(PollInterval);
        }

        return null;
    }

    private static void TryFocusWindow(Window window)
    {
        try
        {
            window.Focus();
        }
        catch
        {
            // Non-fatal on headless/background desktop sessions.
        }
    }

    private bool IsProcessAndWindowAliveLocked(out string reason)
    {
        if (_application is null)
        {
            reason = "Windows application process is not attached or launched.";
            return false;
        }

        if (_application.HasExited)
        {
            reason = $"Windows application process (PID {_application.ProcessId}) has exited.";
            return false;
        }

        if (_mainWindow is null)
        {
            reason = "Windows application main window is not available.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private FailureCategoryHint GetTimeoutCategoryHint()
    {
        lock (_sync)
        {
            return IsProcessAndWindowAliveLocked(out _)
                ? FailureCategoryHint.AutomationFailure
                : FailureCategoryHint.CommunicationFailure;
        }
    }

    private static bool IsCommunicationLossException(Exception ex)
    {
        if (ex is COMException com)
        {
            // RPC server unavailable (0x800706BA), RPC call failed (0x800706BE), disconnected (0x80010108)
            var hr = unchecked((uint)com.HResult);
            if (hr is 0x800706BA or 0x800706BE or 0x80010108)
            {
                return true;
            }
        }

        var msg = ex.Message;
        return msg.Contains("process has exited", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("RPC server is unavailable", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("disconnected", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryMapVirtualKey(string keyName, out VirtualKeyShort key)
    {
        switch (keyName.Trim().ToUpperInvariant())
        {
            case "ENTER":
            case "RETURN":
                key = VirtualKeyShort.RETURN;
                return true;
            case "TAB":
                key = VirtualKeyShort.TAB;
                return true;
            case "ESC":
            case "ESCAPE":
                key = VirtualKeyShort.ESCAPE;
                return true;
            case "SPACE":
                key = VirtualKeyShort.SPACE;
                return true;
            case "BACKSPACE":
            case "BACK":
                key = VirtualKeyShort.BACK;
                return true;
            case "DELETE":
            case "DEL":
                key = VirtualKeyShort.DELETE;
                return true;
            case "UP":
                key = VirtualKeyShort.UP;
                return true;
            case "DOWN":
                key = VirtualKeyShort.DOWN;
                return true;
            case "LEFT":
                key = VirtualKeyShort.LEFT;
                return true;
            case "RIGHT":
                key = VirtualKeyShort.RIGHT;
                return true;
            case "HOME":
                key = VirtualKeyShort.HOME;
                return true;
            case "END":
                key = VirtualKeyShort.END;
                return true;
            case "PAGEUP":
            case "PGUP":
                key = VirtualKeyShort.PRIOR;
                return true;
            case "PAGEDOWN":
            case "PGDN":
                key = VirtualKeyShort.NEXT;
                return true;
            default:
                return Enum.TryParse(keyName.Trim(), ignoreCase: true, out key);
        }
    }

    private void DisconnectCoreLocked()
    {
        _objectCache.Clear();
        _isConnected = false;
        ReleaseApplicationHandleOnly();
        CleanupAutomationOnly();
    }

    private void ReleaseApplicationHandleOnly()
    {
        _mainWindow = null;
        if (_application is not null)
        {
            try
            {
                if (_ownsProcess &&
                    (_options?.CloseLaunchedAppOnDisconnect ?? true) &&
                    !_application.HasExited)
                {
                    _application.Close();
                }
            }
            catch
            {
                // Safe teardown even if process already exited or refused close.
            }
            finally
            {
                try
                {
                    _application.Dispose();
                }
                catch
                {
                    // Safe no-op during teardown.
                }

                _application = null;
                _ownsProcess = false;
            }
        }
    }

    private void CleanupAutomationOnly()
    {
        if (_automation is not null)
        {
            try
            {
                _automation.Dispose();
            }
            catch
            {
                // Safe no-op during teardown.
            }
            finally
            {
                _automation = null;
            }
        }
    }

    private static string? GetParam(IReadOnlyDictionary<string, string>? parameters, string key)
    {
        if (parameters is null)
        {
            return null;
        }

        if (parameters.TryGetValue(key, out var exact))
        {
            return exact;
        }

        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private sealed record CachedElement(AutomationElement Element, WindowsLocator Locator);
}
