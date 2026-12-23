using System;
using System.Windows;
using Tcs.Ui.Theme;
using Tcs.Ui.ViewModels;

namespace Tcs.Ui;

/// <summary>
/// Presentation-only shell window. Keeps all workflow and state-machine logic inside
/// ViewModels and Application services; code-behind only syncs native title-bar theme.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ThemeService? _themeService;

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainViewModel viewModel, ThemeService themeService)
        : this()
    {
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _themeService.ThemeChanged += OnThemeChanged;
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e) =>
        _themeService?.ApplyWindowTitleBar(this);

    private void OnThemeChanged(object? sender, EventArgs e) =>
        _themeService?.ApplyWindowTitleBar(this);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }

        SourceInitialized -= OnSourceInitialized;
        Closed -= OnWindowClosed;
    }
}