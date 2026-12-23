using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Tcs.Ui.Theme;

/// <summary>
/// Manages Light, Dark, and System-selected WPF themes with live Windows theme tracking
/// and optional native DWM dark title-bar synchronization. Zero external packages required.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private const string PersonalizeRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private const string LightThemeUri = "pack://application:,,,/Tcs.Ui;component/Theme/LightTheme.xaml";
    private const string DarkThemeUri = "pack://application:,,,/Tcs.Ui;component/Theme/DarkTheme.xaml";

    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly UiPreferencesStore? _preferencesStore;
    private bool _disposed;
    private bool _subscribed;

    public ThemeService(UiPreferencesStore? preferencesStore = null)
    {
        _preferencesStore = preferencesStore;
    }

    public ThemeMode SelectedMode { get; private set; } = ThemeMode.System;

    public bool IsEffectiveDark { get; private set; }

    public event EventHandler? ThemeChanged;

    public void Initialize(System.Windows.Application app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var saved = _preferencesStore?.Load() ?? new UiPreferences(ThemeMode.System);
        SelectedMode = saved.ThemeMode;

        if (!_subscribed)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _subscribed = true;
        }

        ApplyEffectiveTheme(app, notify: false);
    }

    public void SetThemeMode(ThemeMode mode, bool persist = true)
    {
        SelectedMode = mode;
        if (persist)
        {
            _preferencesStore?.Save(new UiPreferences(mode));
        }

        if (System.Windows.Application.Current is not null)
        {
            ApplyEffectiveTheme(System.Windows.Application.Current, notify: true);
        }
    }

    public void ToggleLightDark()
    {
        var target = IsEffectiveDark ? ThemeMode.Light : ThemeMode.Dark;
        SetThemeMode(target, persist: true);
    }

    public static bool DetectSystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegistryPath);
            var value = key?.GetValue(AppsUseLightThemeValue);
            if (value is int intValue)
            {
                return intValue == 0;
            }
        }
        catch
        {
            // Default safely to Light theme if OS registry key is unavailable.
        }

        return false;
    }

    public void ApplyWindowTitleBar(Window? window)
    {
        if (window is null)
        {
            return;
        }

        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var useDark = IsEffectiveDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }
        }
        catch
        {
            // Ignore title-bar theming errors on older Windows versions or non-DWM environments.
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (SelectedMode != ThemeMode.System)
        {
            return;
        }

        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        app.Dispatcher.BeginInvoke(() => ApplyEffectiveTheme(app, notify: true));
    }

    private void ApplyEffectiveTheme(System.Windows.Application app, bool notify)
    {
        var useDark = SelectedMode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => DetectSystemPrefersDark()
        };

        var targetUri = new Uri(useDark ? DarkThemeUri : LightThemeUri, UriKind.Absolute);
        var merged = app.Resources.MergedDictionaries;

        var existingTheme = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith("Theme/LightTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith("Theme/DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDictionary = new ResourceDictionary { Source = targetUri };
        if (existingTheme is not null)
        {
            var index = merged.IndexOf(existingTheme);
            merged[index] = newDictionary;
        }
        else
        {
            merged.Insert(0, newDictionary);
        }

        IsEffectiveDark = useDark;

        foreach (Window window in app.Windows)
        {
            ApplyWindowTitleBar(window);
        }

        if (notify)
        {
            ThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_subscribed)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _subscribed = false;
        }

        _disposed = true;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int attributeValue,
        int attributeSize);
}
