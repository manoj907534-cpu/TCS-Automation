using System;
using System.Text.Json;

namespace Tcs.Adapters.Windows;

public enum WindowsLocatorStrategy
{
    AutomationId,
    Name,
    ClassName,
    ControlType,
    XPath,
    Composite
}

/// <summary>
/// Parsed Windows UIA3 locator derived from <c>mapping_revisions.target_locator</c>
/// and <c>identification_method</c>. Keeps UIA3 selector logic isolated inside Tcs.Adapters.Windows.
/// </summary>
public sealed record WindowsLocator(
    WindowsLocatorStrategy Strategy,
    string Value,
    string? AutomationId = null,
    string? Name = null,
    string? ClassName = null,
    string? ControlType = null)
{
    public static WindowsLocator Parse(string targetLocator, string? identificationMethod)
    {
        if (string.IsNullOrWhiteSpace(targetLocator))
        {
            throw new ArgumentException("Target locator must not be empty.", nameof(targetLocator));
        }

        var trimmed = targetLocator.Trim();

        // 1. JSON payload format:
        //    {"strategy":"automationId","value":"btn_ok"}
        //    {"automationId":"btn_ok","name":"OK","className":"Button","controlType":"Button"}
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;

            if (root.TryGetProperty("strategy", out var strategyProp) &&
                root.TryGetProperty("value", out var valueProp))
            {
                var strategy = ParseStrategy(strategyProp.GetString() ?? identificationMethod);
                var val = valueProp.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(val))
                {
                    throw new FormatException("JSON Windows locator 'value' must not be empty.");
                }

                return new WindowsLocator(
                    strategy,
                    val,
                    AutomationId: strategy == WindowsLocatorStrategy.AutomationId ? val : null,
                    Name: strategy == WindowsLocatorStrategy.Name ? val : null,
                    ClassName: strategy == WindowsLocatorStrategy.ClassName ? val : null,
                    ControlType: strategy == WindowsLocatorStrategy.ControlType ? val : null);
            }

            var aid = GetOptionalString(root, "automationId");
            var name = GetOptionalString(root, "name");
            var className = GetOptionalString(root, "className");
            var controlType = GetOptionalString(root, "controlType");
            var xpath = GetOptionalString(root, "xpath");

            if (!string.IsNullOrWhiteSpace(xpath))
            {
                return new WindowsLocator(WindowsLocatorStrategy.XPath, xpath);
            }

            var count =
                (aid is null ? 0 : 1) +
                (name is null ? 0 : 1) +
                (className is null ? 0 : 1) +
                (controlType is null ? 0 : 1);

            if (count == 0)
            {
                throw new FormatException("JSON Windows locator must specify 'strategy'+'value', 'xpath', or at least one UIA3 property.");
            }

            if (count == 1)
            {
                if (aid is not null) return new WindowsLocator(WindowsLocatorStrategy.AutomationId, aid, AutomationId: aid);
                if (name is not null) return new WindowsLocator(WindowsLocatorStrategy.Name, name, Name: name);
                if (className is not null) return new WindowsLocator(WindowsLocatorStrategy.ClassName, className, ClassName: className);
                return new WindowsLocator(WindowsLocatorStrategy.ControlType, controlType!, ControlType: controlType);
            }

            return new WindowsLocator(
                WindowsLocatorStrategy.Composite,
                trimmed,
                AutomationId: aid,
                Name: name,
                ClassName: className,
                ControlType: controlType);
        }

        // 2. Prefix format: automationId=btn_ok, aid=btn_ok, name=Submit, className=Button, controlType=Button, xpath=//Button[@Name='OK']
        var eqIndex = trimmed.IndexOf('=');
        if (eqIndex > 0)
        {
            var prefix = trimmed[..eqIndex].Trim();
            var value = trimmed[(eqIndex + 1)..].Trim();
            if (TryParseStrategy(prefix, out var prefixedStrategy))
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new FormatException($"Windows locator value for prefix '{prefix}=' must not be empty.");
                }

                return new WindowsLocator(
                    prefixedStrategy,
                    value,
                    AutomationId: prefixedStrategy == WindowsLocatorStrategy.AutomationId ? value : null,
                    Name: prefixedStrategy == WindowsLocatorStrategy.Name ? value : null,
                    ClassName: prefixedStrategy == WindowsLocatorStrategy.ClassName ? value : null,
                    ControlType: prefixedStrategy == WindowsLocatorStrategy.ControlType ? value : null);
            }
        }

        // 3. Fallback to identification_method hint, defaulting to AutomationId for UIA3.
        var fallbackStrategy = TryParseStrategy(identificationMethod, out var hintStrategy)
            ? hintStrategy
            : (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("(//", StringComparison.Ordinal)
                ? WindowsLocatorStrategy.XPath
                : WindowsLocatorStrategy.AutomationId);

        return new WindowsLocator(
            fallbackStrategy,
            trimmed,
            AutomationId: fallbackStrategy == WindowsLocatorStrategy.AutomationId ? trimmed : null,
            Name: fallbackStrategy == WindowsLocatorStrategy.Name ? trimmed : null,
            ClassName: fallbackStrategy == WindowsLocatorStrategy.ClassName ? trimmed : null,
            ControlType: fallbackStrategy == WindowsLocatorStrategy.ControlType ? trimmed : null);
    }

    private static WindowsLocatorStrategy ParseStrategy(string? value) =>
        TryParseStrategy(value, out var strategy)
            ? strategy
            : throw new FormatException($"Unsupported Windows locator strategy '{value}'.");

    public static bool TryParseStrategy(string? value, out WindowsLocatorStrategy strategy)
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "AUTOMATIONID":
            case "AUTOMATION_ID":
            case "AID":
            case "ID":
            case "UIA3":
            case "UIA":
                strategy = WindowsLocatorStrategy.AutomationId;
                return true;
            case "NAME":
            case "TEXT":
                strategy = WindowsLocatorStrategy.Name;
                return true;
            case "CLASSNAME":
            case "CLASS_NAME":
            case "CLASS":
                strategy = WindowsLocatorStrategy.ClassName;
                return true;
            case "CONTROLTYPE":
            case "CONTROL_TYPE":
            case "TYPE":
                strategy = WindowsLocatorStrategy.ControlType;
                return true;
            case "XPATH":
                strategy = WindowsLocatorStrategy.XPath;
                return true;
            default:
                strategy = WindowsLocatorStrategy.AutomationId;
                return false;
        }
    }

    private static string? GetOptionalString(JsonElement root, string propertyName)
    {
        if (root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        return null;
    }
}
