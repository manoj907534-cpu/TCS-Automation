using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Tcs.Adapters.Abstractions;

namespace Tcs.Adapters.Web;

/// <summary>
/// Browser/web-application implementation of <see cref="ITestTargetAdapter"/> backed by
/// Microsoft Playwright. Reports factual observations only; Core/Application owns PASS/FAIL/BLOCKED.
/// </summary>
public sealed class PlaywrightWebAdapter : ITestTargetAdapter, IAsyncDisposable
{
    public const string AdapterVersion = "playwright-1.49.0";

    private static readonly IReadOnlySet<ActionType> SupportedActions = new HashSet<ActionType>
    {
        ActionType.Connect,
        ActionType.Navigate,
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
        ActionType.WaitForObject,
        ActionType.WaitForText,
        ActionType.VerifyExists,
        ActionType.VerifyVisible,
        ActionType.VerifyText,
        ActionType.VerifyValue,
        ActionType.CaptureEvidence,
        ActionType.ConnectionHealthCheck,
        ActionType.TargetReconnect
    };

    private readonly ConcurrentDictionary<string, ILocator> _objectCache = new(StringComparer.Ordinal);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowserContext? _context;
    private IPage? _page;
    private WebAdapterOptions? _options;
    private bool _isConnected;
    private volatile bool _cancelRequested;

    public bool IsConnected => _isConnected;

    public Task<ConnectResult> ConnectAsync(
        ConnectionInfo connectionInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);

        if (_isConnected)
        {
            // Connect must be idempotent (Contract Sec 4.1).
            return Task.FromResult(new ConnectResult(true, AdapterVersion));
        }

        try
        {
            _options = WebAdapterOptions.FromConnectionInfo(connectionInfo);
            _cancelRequested = false;
            _isConnected = true;
            return Task.FromResult(new ConnectResult(true, AdapterVersion));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ConnectResult(
                false,
                AdapterVersion,
                new FailureInfo(
                    FailureCategoryHint.ConfigurationFailure,
                    $"Invalid web adapter connection settings: {ex.Message}",
                    Code: "WEB_CONFIG_INVALID",
                    TechnicalDetails: ex.ToString())));
        }
    }

    public Task<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CapabilitySet(
            AdapterKind.Web,
            SupportedActions,
            SupportsScreenshotEvidence: true,
            SupportsHealthCheck: true));

    public async Task<PrepareResult> PrepareApplicationAsync(
        PreparationMode mode,
        ApplicationInfo applicationInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applicationInfo);

        if (!_isConnected || _options is null)
        {
            return new PrepareResult(
                false,
                new FailureInfo(FailureCategoryHint.CommunicationFailure, "Web adapter is not connected.", "WEB_NOT_CONNECTED"));
        }

        var targetUrlCandidate = !string.IsNullOrWhiteSpace(applicationInfo.ExecutablePath)
            ? applicationInfo.ExecutablePath
            : _options.BaseUrl;

        try
        {
            _objectCache.Clear();
            _playwright ??= await Playwright.CreateAsync().ConfigureAwait(false);

            switch (mode)
            {
                case PreparationMode.Automatic:
                {
                    if (!WebAdapterOptions.TryValidateUrl(targetUrlCandidate, out var uri) || uri is null)
                    {
                        return new PrepareResult(
                            false,
                            new FailureInfo(
                                FailureCategoryHint.ConfigurationFailure,
                                "AUTOMATIC web mode requires a valid http/https/file URL.",
                                Code: "WEB_URL_INVALID"));
                    }

                    _browser = await LaunchBrowserAsync(_playwright, _options).ConfigureAwait(false);
                    _context = await _browser.NewContextAsync().ConfigureAwait(false);
                    _page = await _context.NewPageAsync().ConfigureAwait(false);
                    _page.SetDefaultTimeout(_options.DefaultTimeoutMs);

                    await _page.GotoAsync(uri.ToString(), new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = _options.DefaultTimeoutMs
                    }).ConfigureAwait(false);
                    return new PrepareResult(true);
                }

                case PreparationMode.AlreadyRunning:
                case PreparationMode.Manual:
                {
                    if (string.IsNullOrWhiteSpace(_options.CdpEndpointUrl))
                    {
                        return new PrepareResult(
                            false,
                            new FailureInfo(
                                FailureCategoryHint.ConfigurationFailure,
                                $"{mode} web mode requires '{WebAdapterOptions.CdpUrlProperty}' pointing to a reachable Chromium CDP endpoint.",
                                Code: "WEB_CDP_MISSING"));
                    }

                    _browser = await _playwright.Chromium.ConnectOverCDPAsync(_options.CdpEndpointUrl).ConfigureAwait(false);
                    var existingContext = _browser.Contexts.Count > 0
                        ? _browser.Contexts[0]
                        : await _browser.NewContextAsync().ConfigureAwait(false);
                    _context = existingContext;
                    _page = existingContext.Pages.Count > 0
                        ? existingContext.Pages[0]
                        : await existingContext.NewPageAsync().ConfigureAwait(false);
                    _page.SetDefaultTimeout(_options.DefaultTimeoutMs);

                    if (WebAdapterOptions.TryValidateUrl(targetUrlCandidate, out var navUri) && navUri is not null &&
                        string.Equals(_page.Url, "about:blank", StringComparison.OrdinalIgnoreCase))
                    {
                        await _page.GotoAsync(navUri.ToString(), new PageGotoOptions
                        {
                            WaitUntil = WaitUntilState.DOMContentLoaded,
                            Timeout = _options.DefaultTimeoutMs
                        }).ConfigureAwait(false);
                    }

                    return new PrepareResult(true);
                }

                default:
                    return new PrepareResult(
                        false,
                        new FailureInfo(FailureCategoryHint.ConfigurationFailure, $"Unsupported preparation mode '{mode}'.", "WEB_MODE_INVALID"));
            }
        }
        catch (PlaywrightException ex)
        {
            return new PrepareResult(
                false,
                new FailureInfo(
                    FailureCategoryHint.EnvironmentFailure,
                    $"Failed to prepare web browser session: {ex.Message}",
                    Code: "WEB_PREPARE_FAILED",
                    TechnicalDetails: ex.ToString()));
        }
        catch (Exception ex)
        {
            return new PrepareResult(
                false,
                new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    $"Unexpected error preparing web session: {ex.Message}",
                    Code: "WEB_PREPARE_ERROR",
                    TechnicalDetails: ex.ToString()));
        }
    }

    public async Task<IdentificationResult> IdentifyObjectAsync(
        string targetLocator,
        string identificationMethod,
        CancellationToken cancellationToken = default)
    {
        if (_cancelRequested || cancellationToken.IsCancellationRequested)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(
                    FailureCategoryHint.AutomationFailure,
                    "Object identification canceled before starting.",
                    Code: "WEB_CANCELED"));
        }

        if (_page is null || _page.IsClosed)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Browser page is not open.", "WEB_PAGE_CLOSED"));
        }

        WebLocator parsed;
        try
        {
            parsed = WebLocator.Parse(targetLocator, identificationMethod);
        }
        catch (Exception ex)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(FailureCategoryHint.MappingException, ex.Message, "WEB_LOCATOR_INVALID"));
        }

        try
        {
            var locator = CreatePlaywrightLocator(_page, parsed);
            var count = await locator.CountAsync().ConfigureAwait(false);

            if (count == 0)
            {
                return new IdentificationResult(
                    IdentificationOutcome.NotFound,
                    Failure: new FailureInfo(
                        FailureCategoryHint.MappingException,
                        $"No web element matched {parsed.Strategy} locator '{parsed.Value}'.",
                        Code: "WEB_ELEMENT_NOT_FOUND"));
            }

            var handle = Guid.NewGuid().ToString("N");
            _objectCache[handle] = locator;

            if (count > 1)
            {
                return new IdentificationResult(
                    IdentificationOutcome.Candidate,
                    new ObjectRef(handle),
                    CandidateDetails: $"{count} web elements matched {parsed.Strategy} locator '{parsed.Value}'. Engineer confirmation required.");
            }

            return new IdentificationResult(IdentificationOutcome.Found, new ObjectRef(handle));
        }
        catch (TimeoutException ex)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(FailureCategoryHint.MappingException, ex.Message, "WEB_IDENTIFY_TIMEOUT"));
        }
        catch (Exception ex)
        {
            return new IdentificationResult(
                IdentificationOutcome.NotFound,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, ex.Message, "WEB_IDENTIFY_ERROR", ex.ToString()));
        }
    }

    public async Task<StepExecutionResult> ExecuteStepAsync(
        ActionType actionType,
        ObjectRef? objectRef,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();

        if (_cancelRequested || cancellationToken.IsCancellationRequested)
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, "Step execution canceled before starting.", "WEB_CANCELED"));
        }

        if (_page is null || _page.IsClosed)
        {
            return new StepExecutionResult(
                StepOutcome.CommunicationLost,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Browser page is closed or disconnected.", "WEB_PAGE_CLOSED"));
        }

        var timeoutMs = (float)Math.Max(100, timeout.TotalMilliseconds);

        try
        {
            if (actionType == ActionType.ConnectionHealthCheck)
            {
                var health = await CheckHealthAsync(cancellationToken).ConfigureAwait(false);
                return health.Healthy
                    ? new StepExecutionResult(StepOutcome.Match, VerificationPerformed: true, sw.ElapsedMilliseconds, health.Detail)
                    : new StepExecutionResult(
                        StepOutcome.CommunicationLost,
                        VerificationPerformed: false,
                        sw.ElapsedMilliseconds,
                        Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, health.Detail ?? "Browser page unhealthy.", "WEB_UNHEALTHY"));
            }

            if (actionType == ActionType.Navigate)
            {
                var url = GetParam(parameters, "url") ?? expectedResult;
                if (!WebAdapterOptions.TryValidateUrl(url, out var uri) || uri is null)
                {
                    return new StepExecutionResult(
                        StepOutcome.AdapterError,
                        VerificationPerformed: false,
                        sw.ElapsedMilliseconds,
                        Failure: new FailureInfo(FailureCategoryHint.ConfigurationFailure, "Navigate requires a valid 'url' parameter (http/https/file).", "WEB_URL_INVALID"));
                }

                await _page.GotoAsync(uri.ToString(), new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = timeoutMs
                }).ConfigureAwait(false);

                return new StepExecutionResult(StepOutcome.Match, VerificationPerformed: true, sw.ElapsedMilliseconds, _page.Url);
            }

            if (actionType == ActionType.CaptureEvidence)
            {
                var shot = await CaptureEvidenceAsync(EvidenceType.Screenshot, cancellationToken).ConfigureAwait(false);
                return shot.Captured
                    ? new StepExecutionResult(StepOutcome.Match, VerificationPerformed: true, sw.ElapsedMilliseconds, $"Captured {shot.FileBytes?.Length ?? 0} bytes")
                    : new StepExecutionResult(StepOutcome.AdapterError, false, sw.ElapsedMilliseconds, Failure: shot.Failure);
            }

            if (actionType == ActionType.WaitForText)
            {
                var targetText = GetParam(parameters, "text") ?? expectedResult ?? string.Empty;
                var textLocator = _page.GetByText(targetText);
                await textLocator.First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, VerificationPerformed: true, sw.ElapsedMilliseconds, targetText);
            }

            if (objectRef is null || !_objectCache.TryGetValue(objectRef.Handle, out var locator))
            {
                return new StepExecutionResult(
                    StepOutcome.ObjectUnavailable,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(FailureCategoryHint.MappingException, "Object reference is missing or expired.", "WEB_OBJECT_UNAVAILABLE"));
            }

            return await ExecuteElementActionAsync(actionType, locator, parameters, expectedResult, timeoutMs, sw).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            return new StepExecutionResult(
                StepOutcome.TimedOutUnverified,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, ex.Message, "WEB_TIMEOUT", ex.ToString()));
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
                                             ex.Message.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
        {
            return new StepExecutionResult(
                StepOutcome.CommunicationLost,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, ex.Message, "WEB_COMM_LOST", ex.ToString()));
        }
        catch (Exception ex)
        {
            return new StepExecutionResult(
                StepOutcome.AdapterError,
                VerificationPerformed: false,
                sw.ElapsedMilliseconds,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, ex.Message, "WEB_STEP_ERROR", ex.ToString()));
        }
    }

    public async Task<EvidenceCaptureResult> CaptureEvidenceAsync(
        EvidenceType evidenceType,
        CancellationToken cancellationToken = default)
    {
        if (evidenceType != EvidenceType.Screenshot)
        {
            return new EvidenceCaptureResult(
                false,
                Failure: new FailureInfo(FailureCategoryHint.ConfigurationFailure, $"Evidence type '{evidenceType}' is not supported by Web adapter.", "WEB_EVIDENCE_UNSUPPORTED"));
        }

        if (_page is null || _page.IsClosed)
        {
            return new EvidenceCaptureResult(
                false,
                Failure: new FailureInfo(FailureCategoryHint.CommunicationFailure, "Cannot capture screenshot because browser page is closed.", "WEB_PAGE_CLOSED"));
        }

        try
        {
            var bytes = await _page.ScreenshotAsync(new PageScreenshotOptions
            {
                Type = ScreenshotType.Png,
                FullPage = false
            }).ConfigureAwait(false);

            return new EvidenceCaptureResult(true, bytes);
        }
        catch (Exception ex)
        {
            return new EvidenceCaptureResult(
                false,
                Failure: new FailureInfo(FailureCategoryHint.AutomationFailure, $"Screenshot capture failed: {ex.Message}", "WEB_SCREENSHOT_FAILED", ex.ToString()));
        }
    }

    public Task<HealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        if (!_isConnected || _page is null)
        {
            return Task.FromResult(new HealthStatus(false, "Browser page is not initialized."));
        }

        if (_page.IsClosed)
        {
            return Task.FromResult(new HealthStatus(false, "Browser page has been closed."));
        }

        return Task.FromResult(new HealthStatus(true, $"Connected ({_page.Url})"));
    }

    /// <summary>
    /// Best-effort step-boundary cancellation hint (Adapter Interface Contract v0.2 Sec 9.2).
    /// Any already in-flight Playwright call finishes cleanly within its timeout rather than
    /// aborting mid-action; subsequent identification and step calls return cancellation without starting.
    /// </summary>
    public void RequestCancel() => _cancelRequested = true;

    public void ResetCancel() => _cancelRequested = false;

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _objectCache.Clear();
        _isConnected = false;

        try
        {
            if (_page is not null)
            {
                await _page.CloseAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Disconnect must be safe even if browser already exited.
        }
        finally
        {
            _page = null;
        }

        try
        {
            if (_context is not null)
            {
                await _context.CloseAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Safe no-op during teardown.
        }
        finally
        {
            _context = null;
        }

        try
        {
            if (_browser is not null)
            {
                await _browser.CloseAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Safe no-op during teardown.
        }
        finally
        {
            _browser = null;
        }

        _playwright?.Dispose();
        _playwright = null;
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);

    private static async Task<StepExecutionResult> ExecuteElementActionAsync(
        ActionType actionType,
        ILocator locator,
        IReadOnlyDictionary<string, string>? parameters,
        string? expectedResult,
        float timeoutMs,
        Stopwatch sw)
    {
        switch (actionType)
        {
            case ActionType.Click:
                await locator.First.ClickAsync(new LocatorClickOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Clicked");

            case ActionType.DoubleClick:
                await locator.First.DblClickAsync(new LocatorDblClickOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Double-clicked");

            case ActionType.RightClick:
                await locator.First.ClickAsync(new LocatorClickOptions { Button = MouseButton.Right, Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Right-clicked");

            case ActionType.Type:
            {
                var value = GetParam(parameters, "value") ?? GetParam(parameters, "text") ?? string.Empty;
                await locator.First.FillAsync(value, new LocatorFillOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Value entered");
            }

            case ActionType.Clear:
                await locator.First.ClearAsync(new LocatorClearOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Cleared");

            case ActionType.KeyPress:
            {
                var key = GetParam(parameters, "key") ?? "Enter";
                await locator.First.PressAsync(key, new LocatorPressOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, key);
            }

            case ActionType.Select:
            {
                var option = GetParam(parameters, "value") ?? GetParam(parameters, "label") ?? string.Empty;
                await locator.First.SelectOptionAsync(option, new LocatorSelectOptionOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, option);
            }

            case ActionType.Check:
                await locator.First.CheckAsync(new LocatorCheckOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Checked");

            case ActionType.Uncheck:
                await locator.First.UncheckAsync(new LocatorUncheckOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Unchecked");

            case ActionType.Scroll:
                await locator.First.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Scrolled into view");

            case ActionType.WaitForObject:
                await locator.First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = timeoutMs }).ConfigureAwait(false);
                return new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Visible");

            case ActionType.VerifyExists:
            {
                var exists = await locator.CountAsync().ConfigureAwait(false) > 0;
                return exists
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Exists")
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        "Not found",
                        new FailureInfo(FailureCategoryHint.TestFailure, "Expected element to exist.", "WEB_VERIFY_EXISTS_FAILED"));
            }

            case ActionType.VerifyVisible:
            {
                var visible = await locator.First.IsVisibleAsync().ConfigureAwait(false);
                return visible
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, "Visible")
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        "Hidden",
                        new FailureInfo(FailureCategoryHint.TestFailure, "Expected element to be visible.", "WEB_VERIFY_VISIBLE_FAILED"));
            }

            case ActionType.VerifyText:
            {
                var actual = (await locator.First.InnerTextAsync(new LocatorInnerTextOptions { Timeout = timeoutMs }).ConfigureAwait(false)).Trim();
                var expected = (expectedResult ?? GetParam(parameters, "expected") ?? string.Empty).Trim();
                var matches = string.Equals(actual, expected, StringComparison.Ordinal);
                return matches
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, actual)
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        actual,
                        new FailureInfo(FailureCategoryHint.TestFailure, $"Expected text '{expected}', observed '{actual}'.", "WEB_TEXT_MISMATCH"));
            }

            case ActionType.VerifyValue:
            {
                var actual = await locator.First.InputValueAsync(new LocatorInputValueOptions { Timeout = timeoutMs }).ConfigureAwait(false);
                var expected = expectedResult ?? GetParam(parameters, "expected") ?? string.Empty;
                var matches = string.Equals(actual, expected, StringComparison.Ordinal);
                return matches
                    ? new StepExecutionResult(StepOutcome.Match, true, sw.ElapsedMilliseconds, actual)
                    : new StepExecutionResult(
                        StepOutcome.Mismatch,
                        true,
                        sw.ElapsedMilliseconds,
                        actual,
                        new FailureInfo(FailureCategoryHint.TestFailure, $"Expected value '{expected}', observed '{actual}'.", "WEB_VALUE_MISMATCH"));
            }

            default:
                return new StepExecutionResult(
                    StepOutcome.AdapterError,
                    VerificationPerformed: false,
                    sw.ElapsedMilliseconds,
                    Failure: new FailureInfo(FailureCategoryHint.ConfigurationFailure, $"Action '{actionType}' is not supported by Web adapter.", "WEB_ACTION_UNSUPPORTED"));
        }
    }

    private static ILocator CreatePlaywrightLocator(IPage page, WebLocator locator) =>
        locator.Strategy switch
        {
            WebLocatorStrategy.Css => page.Locator(locator.Value),
            WebLocatorStrategy.XPath => page.Locator($"xpath={locator.Value}"),
            WebLocatorStrategy.TestId => page.GetByTestId(locator.Value),
            WebLocatorStrategy.Text => page.GetByText(locator.Value),
            WebLocatorStrategy.Label => page.GetByLabel(locator.Value),
            WebLocatorStrategy.Placeholder => page.GetByPlaceholder(locator.Value),
            WebLocatorStrategy.Role => Enum.TryParse<AriaRole>(locator.Value, ignoreCase: true, out var ariaRole)
                ? page.GetByRole(ariaRole, locator.RoleName is null ? null : new PageGetByRoleOptions { Name = locator.RoleName })
                : throw new FormatException($"Unsupported ARIA role '{locator.Value}'."),
            _ => throw new ArgumentOutOfRangeException(nameof(locator), locator.Strategy, null)
        };

    private static async Task<IBrowser> LaunchBrowserAsync(IPlaywright playwright, WebAdapterOptions options)
    {
        var launchOptions = new BrowserTypeLaunchOptions
        {
            Headless = options.Headless,
            ExecutablePath = options.ExecutablePath
        };
        return options.Browser switch
        {
            WebBrowserEngine.Chromium => await playwright.Chromium.LaunchAsync(launchOptions).ConfigureAwait(false),
            WebBrowserEngine.Firefox => await playwright.Firefox.LaunchAsync(launchOptions).ConfigureAwait(false),
            WebBrowserEngine.WebKit => await playwright.Webkit.LaunchAsync(launchOptions).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Browser, null)
        };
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
}
