using System;
using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using Tcs.Infrastructure.Composition;
using Tcs.Ui.Theme;
using Tcs.Ui.ViewModels;

namespace Tcs.Ui;

/// <summary>
/// WPF application entry point wiring the workspace composition root, theme service,
/// and MainViewModel without embedding business or state-machine logic.
/// </summary>
public partial class App : System.Windows.Application
{
    private TcsWorkspaceContext? _workspaceContext;
    private ThemeService? _themeService;
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _workspaceContext = TcsWorkspaceContext.InitializeDefault();
            var preferencesStore = new UiPreferencesStore(_workspaceContext.WorkspaceDirectory);
            _themeService = new ThemeService(preferencesStore);
            _themeService.Initialize(this);

            _mainViewModel = new MainViewModel(
                _workspaceContext.WorkflowService,
                _themeService,
                _workspaceContext.DatabasePath,
                _workspaceContext.EvidenceDirectory,
                pickWorkbookFile: PickExcelWorkbook,
                openFolder: OpenFolderInExplorer,
                dispatchToUi: action => Dispatcher.BeginInvoke(action));

            var window = new MainWindow(_mainViewModel, _themeService);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"TCS Automation failed to start:\n\n{ex.Message}",
                "Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Dispose();
        _themeService?.Dispose();
        _workspaceContext?.Dispose();
        base.OnExit(e);
    }

    private static string? PickExcelWorkbook()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select TCS Excel Workbook",
            Filter = "Excel Workbook (*.xlsx)|*.xlsx|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static void OpenFolderInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }
}
