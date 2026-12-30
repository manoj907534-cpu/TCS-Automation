using System;
using System.Text.Json;

namespace Tcs.Adapters.Web;

public enum WebLocatorStrategy
{
    Css,
    XPath,
    TestId,
    Text,
    Role,
    Label,
    Placeholder
}

/// <summary>
/// Parsed web element locator derived from <c>mapping_revisions.target_locator</c>
/// and <c>identification_method</c>. Keeps web selector logic isolated inside Tcs.Adapters.Web.
/// </summary>
public sealed record WebLocator(
    WebLocatorStrategy Strategy,
    string Value,
    string? RoleName = null)
{
    public static WebLocator Parse(string targetLocator, string? identificationMethod)
    {
        if (string.IsNullOrWhiteSpace(targetLocator))
        {
            throw new ArgumentException("Target locator must not be empty.", nameof(targetLocator));
        }

        var trimmed = targetLocator.Trim();

        // 1. JSON payload format: {"strategy":"css","value":"#submit"} or {"role":"button","name":"Save"}
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;

            if (root.TryGetProperty("strategy", out var strategyProp) &&
                root.TryGetProperty("value", out var valueProp))
            {
                var strategy = ParseStrategy(strategyProp.GetString() ?? identificationMethod);
                var val = valueProp.GetString() ?? string.Empty;
                var name = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(val))
                {
                    throw new FormatException("JSON web locator 'value' must not be empty.");
                }

                return new WebLocator(strategy, val, name);
            }

            if (root.TryGetProperty("role", out var roleProp))
            {
                var roleVal = roleProp.GetString() ?? string.Empty;
                var roleName = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(roleVal))
                {
                    throw new FormatException("JSON web locator 'role' must not be empty.");
                }

                return new WebLocator(WebLocatorStrategy.Role, roleVal, roleName);
            }

            throw new FormatException("JSON web locator must contain 'strategy'+'value' or 'role'.");
        }

        // 2. Prefix format: css=#btn, xpath=//button, testid=submit, text=Sign in, label=Email, placeholder=User, role=button[name="Save"]
        var eqIndex = trimmed.IndexOf('=');
        if (eqIndex > 0)
        {
            var prefix = trimmed[..eqIndex].Trim();
            var value = trimmed[(eqIndex + 1)..].Trim();
            if (TryParseStrategy(prefix, out var prefixedStrategy))
            {
                if (prefixedStrategy == WebLocatorStrategy.Role)
                {
                    return ParseRoleExpression(value);
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new FormatException($"Web locator value for prefix '{prefix}=' must not be empty.");
                }

                return new WebLocator(prefixedStrategy, value);
            }
        }

        // 3. Fallback to identification_method hint, defaulting to CSS.
        var fallbackStrategy = TryParseStrategy(identificationMethod, out var hintStrategy)
            ? hintStrategy
            : (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("(//", StringComparison.Ordinal)
                ? WebLocatorStrategy.XPath
                : WebLocatorStrategy.Css);

        return fallbackStrategy == WebLocatorStrategy.Role
            ? ParseRoleExpression(trimmed)
            : new WebLocator(fallbackStrategy, trimmed);
    }

    private static WebLocator ParseRoleExpression(string value)
    {
        var bracketStart = value.IndexOf("[name=", StringComparison.OrdinalIgnoreCase);
        if (bracketStart > 0 && value.EndsWith(']'))
        {
            var role = value[..bracketStart].Trim();
            var namePart = value[(bracketStart + 6)..^1].Trim().Trim('"', '\'');
            return new WebLocator(WebLocatorStrategy.Role, role, string.IsNullOrWhiteSpace(namePart) ? null : namePart);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException("Web role locator must not be empty.");
        }

        return new WebLocator(WebLocatorStrategy.Role, value.Trim());
    }

    private static WebLocatorStrategy ParseStrategy(string? value) =>
        TryParseStrategy(value, out var strategy)
            ? strategy
            : throw new FormatException($"Unsupported web locator strategy '{value}'.");

    public static bool TryParseStrategy(string? value, out WebLocatorStrategy strategy)
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "CSS":
            case "SELECTOR":
                strategy = WebLocatorStrategy.Css;
                return true;
            case "XPATH":
                strategy = WebLocatorStrategy.XPath;
                return true;
            case "TESTID":
            case "TEST_ID":
            case "DATA-TESTID":
                strategy = WebLocatorStrategy.TestId;
                return true;
            case "TEXT":
                strategy = WebLocatorStrategy.Text;
                return true;
            case "ROLE":
            case "ARIA_ROLE":
                strategy = WebLocatorStrategy.Role;
                return true;
            case "LABEL":
                strategy = WebLocatorStrategy.Label;
                return true;
            case "PLACEHOLDER":
                strategy = WebLocatorStrategy.Placeholder;
                return true;
            default:
                strategy = WebLocatorStrategy.Css;
                return false;
        }
    }
}
