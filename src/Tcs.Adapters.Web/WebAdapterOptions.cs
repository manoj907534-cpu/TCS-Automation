using System;
using System.Collections.Generic;
using Tcs.Adapters.Abstractions;

namespace Tcs.Adapters.Web;

public enum WebBrowserEngine
{
    Chromium,
    Firefox,
    WebKit
}

/// <summary>
/// Adapter configuration parsed from <see cref="ConnectionInfo"/> and <see cref="ApplicationInfo"/>
/// without leaking Playwright types into Core or Application layers.
/// </summary>
public sealed record WebAdapterOptions(
    WebBrowserEngine Browser,
    bool Headless,
    string? BaseUrl,
    string? CdpEndpointUrl,
    int DefaultTimeoutMs,
    string? ExecutablePath = null)
{
    public const string BrowserProperty = "browser";
    public const string HeadlessProperty = "headless";
    public const string CdpUrlProperty = "cdpUrl";
    public const string TimeoutMsProperty = "timeoutMs";
    public const string ExecutablePathProperty = "executablePath";

    public static WebAdapterOptions FromConnectionInfo(ConnectionInfo connectionInfo)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);

        var props = connectionInfo.Properties;
        var browserRaw = TryGet(props, BrowserProperty);
        var browser = browserRaw?.Trim().ToUpperInvariant() switch
        {
            null or "" or "CHROMIUM" or "CHROME" or "EDGE" => WebBrowserEngine.Chromium,
            "FIREFOX" => WebBrowserEngine.Firefox,
            "WEBKIT" or "SAFARI" => WebBrowserEngine.WebKit,
            _ => throw new ArgumentException($"Unsupported web browser engine '{browserRaw}'.")
        };

        var headless = true;
        var headlessRaw = TryGet(props, HeadlessProperty);
        if (!string.IsNullOrWhiteSpace(headlessRaw) && bool.TryParse(headlessRaw, out var parsedHeadless))
        {
            headless = parsedHeadless;
        }

        var timeoutMs = 10_000;
        var timeoutRaw = TryGet(props, TimeoutMsProperty);
        if (!string.IsNullOrWhiteSpace(timeoutRaw) && int.TryParse(timeoutRaw, out var parsedTimeout) && parsedTimeout > 0)
        {
            timeoutMs = parsedTimeout;
        }

        var cdpUrl = TryGet(props, CdpUrlProperty);
        var executablePath = TryGet(props, ExecutablePathProperty);
        var baseUrl = string.IsNullOrWhiteSpace(connectionInfo.HostIdentifier)
            ? null
            : connectionInfo.HostIdentifier.Trim();

        return new WebAdapterOptions(
            browser,
            headless,
            baseUrl,
            string.IsNullOrWhiteSpace(cdpUrl) ? null : cdpUrl.Trim(),
            timeoutMs,
            string.IsNullOrWhiteSpace(executablePath) ? null : executablePath.Trim());
    }

    public static bool TryValidateUrl(string? candidate, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme is not ("http" or "https" or "file"))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static string? TryGet(IReadOnlyDictionary<string, string>? props, string key)
    {
        if (props is null)
        {
            return null;
        }

        if (props.TryGetValue(key, out var exact))
        {
            return exact;
        }

        foreach (var pair in props)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }
}
