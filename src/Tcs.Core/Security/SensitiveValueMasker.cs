using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tcs.Core.Security;

/// <summary>
/// Masks credential-like keys and values before writing data to logs, diagnostics, or reports.
/// </summary>
public static partial class SensitiveValueMasker
{
    public const string Mask = "***";

    private static readonly string[] SensitiveKeyTokens =
    [
        "password",
        "passwd",
        "pwd",
        "secret",
        "token",
        "apikey",
        "api_key",
        "api-key",
        "credential",
        "authorization",
        "privatekey",
        "private_key",
        "connectionstring",
        "connection_string"
    ];

    public static bool IsSensitiveKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        foreach (var token in SensitiveKeyTokens)
        {
            if (key.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyDictionary<string, string?> MaskDictionary(
        IReadOnlyDictionary<string, string?>? values)
    {
        if (values is null || values.Count == 0)
        {
            return new Dictionary<string, string?>(StringComparer.Ordinal);
        }

        var masked = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            masked[key] = IsSensitiveKey(key) ? Mask : value;
        }

        return masked;
    }

    public static string MaskJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (node is null)
            {
                return json;
            }

            MaskNode(node);
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        catch (JsonException)
        {
            return MaskText(json);
        }
    }

    public static string MaskText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return KeyValueSensitiveRegex().Replace(text, match =>
            $"{match.Groups["key"].Value}{match.Groups["sep"].Value}{Mask}");
    }

    private static void MaskNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in new List<string>(GetKeys(obj)))
                {
                    if (IsSensitiveKey(key))
                    {
                        obj[key] = Mask;
                    }
                    else if (obj[key] is { } child)
                    {
                        MaskNode(child);
                    }
                }
                break;

            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not null)
                    {
                        MaskNode(item);
                    }
                }
                break;
        }
    }

    private static IEnumerable<string> GetKeys(JsonObject obj)
    {
        foreach (var pair in obj)
        {
            yield return pair.Key;
        }
    }

    [GeneratedRegex(
        @"(?<key>\b(?:password|passwd|pwd|secret|token|api[-_]?key|credential|authorization|private[-_]?key|connection[-_]?string)\b)(?<sep>\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,;&}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex KeyValueSensitiveRegex();
}
