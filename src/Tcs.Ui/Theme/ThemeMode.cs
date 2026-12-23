using System;
using System.IO;
using System.Text.Json;

namespace Tcs.Ui.Theme;

public enum ThemeMode
{
    System,
    Light,
    Dark
}

public sealed record UiPreferences(ThemeMode ThemeMode = ThemeMode.System);

/// <summary>
/// Persists non-sensitive UI preferences (theme mode) in the user's local workspace folder.
/// </summary>
public sealed class UiPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsFilePath;

    public UiPreferencesStore(string workspaceDirectory)
    {
        if (string.IsNullOrWhiteSpace(workspaceDirectory))
        {
            throw new ArgumentException("Workspace directory must not be empty.", nameof(workspaceDirectory));
        }

        _settingsFilePath = Path.Combine(workspaceDirectory, "ui-settings.json");
    }

    public UiPreferences Load()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return new UiPreferences();
            }

            var json = File.ReadAllText(_settingsFilePath);
            return JsonSerializer.Deserialize<UiPreferences>(json, JsonOptions) ?? new UiPreferences();
        }
        catch
        {
            return new UiPreferences();
        }
    }

    public void Save(UiPreferences preferences)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(preferences, JsonOptions);
            File.WriteAllText(_settingsFilePath, json);
        }
        catch
        {
            // Preference save failures must never block operator workflows.
        }
    }
}
