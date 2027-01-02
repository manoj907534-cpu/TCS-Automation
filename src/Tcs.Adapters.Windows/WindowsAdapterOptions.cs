using System;
using System.Collections.Generic;
using System.IO;
using Tcs.Adapters.Abstractions;

namespace Tcs.Adapters.Windows;

/// <summary>
/// Adapter configuration parsed from <see cref="ConnectionInfo"/> and <see cref="ApplicationInfo"/>
/// without leaking FlaUI or UIA3 types into Core or Application layers.
/// </summary>
public sealed record WindowsAdapterOptions(
    string? ExecutablePath,
    string? Arguments,
    string? WorkingDirectory,
    string? ProcessName,
    int? ProcessId,
    string? WindowTitle,
    int DefaultTimeoutMs,
    bool CloseLaunchedAppOnDisconnect = true)
{
    public const string ExecutablePathProperty = "executablePath";
    public const string ArgumentsProperty = "arguments";
    public const string WorkingDirectoryProperty = "workingDirectory";
    public const string ProcessNameProperty = "processName";
    public const string ProcessIdProperty = "processId";
    public const string WindowTitleProperty = "windowTitle";
    public const string TimeoutMsProperty = "timeoutMs";
    public const string CloseOnDisconnectProperty = "closeOnDisconnect";

    public static WindowsAdapterOptions FromConnectionInfo(ConnectionInfo connectionInfo)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);

        var props = connectionInfo.Properties;
        var executablePath = Clean(TryGet(props, ExecutablePathProperty));
        var arguments = Clean(TryGet(props, ArgumentsProperty));
        var workingDirectory = Clean(TryGet(props, WorkingDirectoryProperty));
        var processName = Clean(TryGet(props, ProcessNameProperty));
        var windowTitle = Clean(TryGet(props, WindowTitleProperty));

        int? processId = null;
        var processIdRaw = Clean(TryGet(props, ProcessIdProperty));
        if (processIdRaw is not null)
        {
            if (!int.TryParse(processIdRaw, out var parsedPid) || parsedPid <= 0)
            {
                throw new ArgumentException($"Invalid '{ProcessIdProperty}' value '{processIdRaw}'. Expected a positive integer.");
            }

            processId = parsedPid;
        }

        var timeoutMs = 10_000;
        var timeoutRaw = Clean(TryGet(props, TimeoutMsProperty));
        if (timeoutRaw is not null)
        {
            if (!int.TryParse(timeoutRaw, out var parsedTimeout) || parsedTimeout <= 0)
            {
                throw new ArgumentException($"Invalid '{TimeoutMsProperty}' value '{timeoutRaw}'. Expected a positive integer.");
            }

            timeoutMs = parsedTimeout;
        }

        var closeOnDisconnect = true;
        var closeRaw = Clean(TryGet(props, CloseOnDisconnectProperty));
        if (closeRaw is not null && bool.TryParse(closeRaw, out var parsedClose))
        {
            closeOnDisconnect = parsedClose;
        }

        var hostHint = Clean(connectionInfo.HostIdentifier);
        if (hostHint is not null)
        {
            if (executablePath is null && LooksLikeExecutablePath(hostHint))
            {
                executablePath = hostHint;
            }
            else if (processName is null && processId is null && windowTitle is null && !LooksLikePlaceholderHost(hostHint))
            {
                windowTitle = hostHint;
            }
        }

        return new WindowsAdapterOptions(
            executablePath,
            arguments,
            workingDirectory,
            processName,
            processId,
            windowTitle,
            timeoutMs,
            closeOnDisconnect);
    }

    public WindowsAdapterOptions MergeApplicationInfo(ApplicationInfo applicationInfo)
    {
        ArgumentNullException.ThrowIfNull(applicationInfo);

        var exe = Clean(applicationInfo.ExecutablePath) ?? ExecutablePath;
        var args = Clean(applicationInfo.Arguments) ?? Arguments;
        var workDir = WorkingDirectory;
        if (workDir is null && exe is not null && Path.IsPathRooted(exe))
        {
            workDir = Path.GetDirectoryName(exe);
        }

        return this with
        {
            ExecutablePath = exe,
            Arguments = args,
            WorkingDirectory = workDir
        };
    }

    public static bool TryValidateExecutablePath(string? candidate, out string? fullPath)
    {
        fullPath = null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        try
        {
            var resolved = Path.GetFullPath(trimmed);
            if (!File.Exists(resolved))
            {
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeExecutablePath(string value) =>
        value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
        value.Contains('\\') ||
        value.Contains('/');

    private static bool LooksLikePlaceholderHost(string value) =>
        string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "local", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "local-pc", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "local-mock", StringComparison.OrdinalIgnoreCase);

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
