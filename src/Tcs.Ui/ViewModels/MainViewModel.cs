using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Application.Execution;
using Tcs.Application.Workspace;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Core.StateMachine;
using Tcs.Core.Workspace;
using Tcs.Ui.Mvvm;
using Tcs.Ui.Theme;

namespace Tcs.Ui.ViewModels;

/// <summary>
/// Primary operator workflow ViewModel coordinating Projects, TCS Import,
/// Test Run Preparation/Validation/Execution, Results &amp; Evidence, and Theme Mode.
/// Business and state-machine rules stay inside Core/Application services.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly OperatorWorkflowService _workflow;
    private readonly ThemeService _themeService;
    private readonly Func<string?>? _pickWorkbookFile;
    private readonly Action<string>? _openFolder;
    private readonly Action<Action> _dispatchToUi;

    private int _selectedSectionIndex;
    private string _workspaceDbPath;
    private string _evidenceDirectory;
    private string _statusMessage = "Ready.";
    private bool _hasError;
    private bool _isBusy;
    private bool _isExecuting;

    // Theme
    private ThemeMode _selectedThemeMode;

    // Projects & Setup inputs
    private ProjectSummary? _selectedProject;
    private string _newProjectCode = string.Empty;
    private string _newProjectName = string.Empty;
    private string _newProjectDescription = string.Empty;

    private TemplateOption? _selectedTemplate;
    private string _newTemplateName = "Default TCS Template";

    private TcsDocument? _selectedDocument;
    private string _newDocumentCode = string.Empty;
    private string _newDocumentName = string.Empty;

    private TestConfigurationSummary? _selectedConfiguration;
    private string _newConfigName = string.Empty;
    private string _newConfigAppName = string.Empty;
    private string _newConfigAppVersion = "1.0.0";
    private string _newConfigTargetName = "Local Windows Target";
    private AdapterType _newConfigAdapterType = AdapterType.Windows;

    // Import
    private string _selectedWorkbookPath = string.Empty;
    private TcsRevision? _selectedTcsRevision;
    private TcsItemEntity? _selectedTcsItem;
    private string _newAtcKey = string.Empty;
    private string _newAtcTitle = string.Empty;
    private string _newAtcTargetRef = "btn_ok";

    // Prepare & Execute
    private string _newRunName = "Operator Run";
    private FailureContinuationPolicy _selectedFailurePolicy = FailureContinuationPolicy.Continue;
    private bool _simulateFailureOnFirstStep;
    private bool _useRealAdapter;
    private string _webTargetUrl = "https://example.com";
    private string _selectedWebBrowser = "chromium";
    private bool _webHeadless = true;
    private string _webCdpEndpointUrl = string.Empty;
    private PreparationMode _selectedPreparationMode = PreparationMode.Automatic;
    private PreparedRunSession? _activeSession;
    private ExecutionControl? _activeControl;
    private TestRunStatus _activeRunStatus = TestRunStatus.Draft;
    private TestRunOutcome? _activeRunOutcome;

    // Results & Evidence
    private TestRunSummary? _selectedHistoryRun;
    private TestRunTraceSummary? _selectedRunTrace;
    private AttemptTraceItem? _selectedAttempt;
    private EvidenceTraceItem? _selectedEvidence;
    private string _evidenceIntegrityStatus = "Select an evidence record to verify SHA-256 integrity.";
    private string _evidencePreviewText = string.Empty;

    public MainViewModel(
        OperatorWorkflowService workflow,
        ThemeService themeService,
        string workspaceDbPath,
        string evidenceDirectory,
        Func<string?>? pickWorkbookFile = null,
        Action<string>? openFolder = null,
        Action<Action>? dispatchToUi = null)
    {
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _workspaceDbPath = workspaceDbPath;
        _evidenceDirectory = evidenceDirectory;
        _pickWorkbookFile = pickWorkbookFile;
        _openFolder = openFolder;
        _dispatchToUi = dispatchToUi ?? (action => action());

        _selectedThemeMode = _themeService.SelectedMode;
        _themeService.ThemeChanged += OnThemeServiceChanged;

        AdapterTypes = new ObservableCollection<AdapterType>(Enum.GetValues<AdapterType>());
        FailurePolicies = new ObservableCollection<FailureContinuationPolicy>(Enum.GetValues<FailureContinuationPolicy>());
        WebBrowsers = new ObservableCollection<string>(["chromium", "firefox", "webkit"]);
        PreparationModes = new ObservableCollection<PreparationMode>(Enum.GetValues<PreparationMode>());

        // Navigation & theme commands
        SelectSectionCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out var idx))
            {
                SelectedSectionIndex = idx;
            }
            else if (p is int i)
            {
                SelectedSectionIndex = i;
            }
        });

        SetThemeModeCommand = new RelayCommand(p =>
        {
            if (p is ThemeMode mode)
            {
                SelectedThemeMode = mode;
            }
            else if (p is string text && Enum.TryParse<ThemeMode>(text, ignoreCase: true, out var parsed))
            {
                SelectedThemeMode = parsed;
            }
        });

        ToggleThemeCommand = new RelayCommand(() =>
        {
            _themeService.ToggleLightDark();
            _selectedThemeMode = _themeService.SelectedMode;
            RaiseThemeProperties();
            SetStatus($"Switched theme to {EffectiveThemeLabel}.");
        });

        // Setup commands
        RefreshWorkspaceCommand = new RelayCommand(RefreshProjects);
        CreateProjectCommand = new RelayCommand(CreateProject);
        CreateDefaultTemplateCommand = new RelayCommand(CreateDefaultTemplate, () => SelectedProject is not null);
        CreateDocumentCommand = new RelayCommand(CreateDocument, () => SelectedProject is not null);
        CreateConfigurationCommand = new RelayCommand(CreateConfiguration, () => SelectedProject is not null);

        // Import commands
        BrowseWorkbookCommand = new RelayCommand(BrowseWorkbook);
        ImportWorkbookCommand = new AsyncRelayCommand(ImportWorkbookAsync, () =>
            SelectedDocument is not null && SelectedTemplate is not null && !string.IsNullOrWhiteSpace(SelectedWorkbookPath));
        CreateAtcFromItemCommand = new RelayCommand(CreateAtcFromSelectedItem, () =>
            SelectedTcsRevision is not null && SelectedTcsItem is not null);

        // Execution commands (state-machine rules queried from TestRunStateRules)
        CreateDraftRunCommand = new RelayCommand(CreateDraftRun, () =>
            SelectedProject is not null && SelectedConfiguration is not null && !_isExecuting &&
            AtcSelectionItems.Any(i => i.IsSelected));
        ValidateRunCommand = new RelayCommand(ValidateActiveRun, () => CanValidateRun);
        StartExecutionCommand = new AsyncRelayCommand(ExecuteActiveRunAsync, () => CanStartExecution);
        PauseExecutionCommand = new RelayCommand(PauseActiveRun, () => CanPauseRun);
        ResumeExecutionCommand = new RelayCommand(ResumeActiveRun, () => CanResumeRun);
        StopExecutionCommand = new RelayCommand(StopActiveRun, () => CanStopRun);

        // Results & Evidence commands
        RefreshHistoryCommand = new RelayCommand(() => RefreshTestRuns(), () => SelectedProject is not null);
        VerifyEvidenceCommand = new RelayCommand(VerifySelectedEvidence, () => SelectedEvidence is not null);
        OpenEvidenceFolderCommand = new RelayCommand(() =>
        {
            try
            {
                _openFolder?.Invoke(EvidenceDirectory);
            }
            catch (Exception ex)
            {
                SetError($"Could not open evidence folder: {ex.Message}");
            }
        });

        RefreshProjects();
    }

    // Collections
    public ObservableCollection<AdapterType> AdapterTypes { get; }
    public ObservableCollection<FailureContinuationPolicy> FailurePolicies { get; }
    public ObservableCollection<string> WebBrowsers { get; }
    public ObservableCollection<PreparationMode> PreparationModes { get; }
    public ObservableCollection<ProjectSummary> Projects { get; } = [];
    public ObservableCollection<TemplateOption> Templates { get; } = [];
    public ObservableCollection<TcsDocument> Documents { get; } = [];
    public ObservableCollection<TcsRevision> TcsRevisions { get; } = [];
    public ObservableCollection<TcsItemEntity> TcsItems { get; } = [];
    public ObservableCollection<ImportDiagnostic> ImportDiagnostics { get; } = [];
    public ObservableCollection<TestConfigurationSummary> Configurations { get; } = [];
    public ObservableCollection<SelectableAtcItem> AtcSelectionItems { get; } = [];
    public ObservableCollection<ValidationFinding> ValidationFindings { get; } = [];
    public ObservableCollection<string> ExecutionLog { get; } = [];
    public ObservableCollection<TestRunSummary> TestRuns { get; } = [];
    public ObservableCollection<AttemptTraceItem> TraceAttempts { get; } = [];
    public ObservableCollection<StepTraceItem> TraceSteps { get; } = [];
    public ObservableCollection<FailureTraceItem> TraceFailures { get; } = [];
    public ObservableCollection<EvidenceTraceItem> TraceEvidence { get; } = [];

    // Commands
    public RelayCommand SelectSectionCommand { get; }
    public RelayCommand SetThemeModeCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand RefreshWorkspaceCommand { get; }
    public RelayCommand CreateProjectCommand { get; }
    public RelayCommand CreateDefaultTemplateCommand { get; }
    public RelayCommand CreateDocumentCommand { get; }
    public RelayCommand CreateConfigurationCommand { get; }
    public RelayCommand BrowseWorkbookCommand { get; }
    public AsyncRelayCommand ImportWorkbookCommand { get; }
    public RelayCommand CreateAtcFromItemCommand { get; }
    public RelayCommand CreateDraftRunCommand { get; }
    public RelayCommand ValidateRunCommand { get; }
    public AsyncRelayCommand StartExecutionCommand { get; }
    public RelayCommand PauseExecutionCommand { get; }
    public RelayCommand ResumeExecutionCommand { get; }
    public RelayCommand StopExecutionCommand { get; }
    public RelayCommand RefreshHistoryCommand { get; }
    public RelayCommand VerifyEvidenceCommand { get; }
    public RelayCommand OpenEvidenceFolderCommand { get; }

    // Shell / Theme properties
    public int SelectedSectionIndex
    {
        get => _selectedSectionIndex;
        set => SetProperty(ref _selectedSectionIndex, value);
    }

    public string WorkspaceDbPath
    {
        get => _workspaceDbPath;
        private set => SetProperty(ref _workspaceDbPath, value);
    }

    public string EvidenceDirectory
    {
        get => _evidenceDirectory;
        private set => SetProperty(ref _evidenceDirectory, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public ThemeMode SelectedThemeMode
    {
        get => _selectedThemeMode;
        set
        {
            if (SetProperty(ref _selectedThemeMode, value))
            {
                _themeService.SetThemeMode(value, persist: true);
                RaiseThemeProperties();
                SetStatus($"Theme set to {EffectiveThemeLabel}.");
            }
        }
    }

    public bool IsSystemTheme => SelectedThemeMode == ThemeMode.System;
    public bool IsLightTheme => SelectedThemeMode == ThemeMode.Light;
    public bool IsDarkTheme => SelectedThemeMode == ThemeMode.Dark;

    public string EffectiveThemeLabel =>
        SelectedThemeMode == ThemeMode.System
            ? $"System ({(_themeService.IsEffectiveDark ? "Dark" : "Light")})"
            : SelectedThemeMode.ToString();

    public string ToggleThemeIcon => _themeService.IsEffectiveDark ? "☀" : "☾";

    // Project & Setup properties
    public ProjectSummary? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (SetProperty(ref _selectedProject, value))
            {
                LoadProjectData();
                RaiseAllCanExecute();
            }
        }
    }

    public string NewProjectCode
    {
        get => _newProjectCode;
        set => SetProperty(ref _newProjectCode, value);
    }

    public string NewProjectName
    {
        get => _newProjectName;
        set => SetProperty(ref _newProjectName, value);
    }

    public string NewProjectDescription
    {
        get => _newProjectDescription;
        set => SetProperty(ref _newProjectDescription, value);
    }

    public TemplateOption? SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (SetProperty(ref _selectedTemplate, value))
            {
                RaiseAllCanExecute();
            }
        }
    }

    public string NewTemplateName
    {
        get => _newTemplateName;
        set => SetProperty(ref _newTemplateName, value);
    }

    public TcsDocument? SelectedDocument
    {
        get => _selectedDocument;
        set
        {
            if (SetProperty(ref _selectedDocument, value))
            {
                LoadRevisionsForDocument();
                RaiseAllCanExecute();
            }
        }
    }

    public string NewDocumentCode
    {
        get => _newDocumentCode;
        set => SetProperty(ref _newDocumentCode, value);
    }

    public string NewDocumentName
    {
        get => _newDocumentName;
        set => SetProperty(ref _newDocumentName, value);
    }

    public TestConfigurationSummary? SelectedConfiguration
    {
        get => _selectedConfiguration;
        set
        {
            if (SetProperty(ref _selectedConfiguration, value))
            {
                OnPropertyChanged(nameof(ShowWebExecutionOptions));
                OnPropertyChanged(nameof(StartButtonText));
                RaiseAllCanExecute();
            }
        }
    }

    public string NewConfigName
    {
        get => _newConfigName;
        set => SetProperty(ref _newConfigName, value);
    }

    public string NewConfigAppName
    {
        get => _newConfigAppName;
        set => SetProperty(ref _newConfigAppName, value);
    }

    public string NewConfigAppVersion
    {
        get => _newConfigAppVersion;
        set => SetProperty(ref _newConfigAppVersion, value);
    }

    public string NewConfigTargetName
    {
        get => _newConfigTargetName;
        set => SetProperty(ref _newConfigTargetName, value);
    }

    public AdapterType NewConfigAdapterType
    {
        get => _newConfigAdapterType;
        set => SetProperty(ref _newConfigAdapterType, value);
    }

    // Import properties
    public string SelectedWorkbookPath
    {
        get => _selectedWorkbookPath;
        set
        {
            if (SetProperty(ref _selectedWorkbookPath, value))
            {
                RaiseAllCanExecute();
            }
        }
    }

    public TcsRevision? SelectedTcsRevision
    {
        get => _selectedTcsRevision;
        set
        {
            if (SetProperty(ref _selectedTcsRevision, value))
            {
                LoadItemsForRevision();
                RaiseAllCanExecute();
            }
        }
    }

    public TcsItemEntity? SelectedTcsItem
    {
        get => _selectedTcsItem;
        set
        {
            if (SetProperty(ref _selectedTcsItem, value))
            {
                if (value is not null)
                {
                    NewAtcKey = $"ATC-{value.TcsKey}";
                    NewAtcTitle = value.Title;
                }

                RaiseAllCanExecute();
            }
        }
    }

    public string NewAtcKey
    {
        get => _newAtcKey;
        set => SetProperty(ref _newAtcKey, value);
    }

    public string NewAtcTitle
    {
        get => _newAtcTitle;
        set => SetProperty(ref _newAtcTitle, value);
    }

    public string NewAtcTargetRef
    {
        get => _newAtcTargetRef;
        set => SetProperty(ref _newAtcTargetRef, value);
    }

    // Prepare & Execute properties
    public string NewRunName
    {
        get => _newRunName;
        set => SetProperty(ref _newRunName, value);
    }

    public FailureContinuationPolicy SelectedFailurePolicy
    {
        get => _selectedFailurePolicy;
        set => SetProperty(ref _selectedFailurePolicy, value);
    }

    public bool SimulateFailureOnFirstStep
    {
        get => _simulateFailureOnFirstStep;
        set => SetProperty(ref _simulateFailureOnFirstStep, value);
    }

    public bool UseRealAdapter
    {
        get => _useRealAdapter;
        set
        {
            if (SetProperty(ref _useRealAdapter, value))
            {
                OnPropertyChanged(nameof(ShowWebExecutionOptions));
                OnPropertyChanged(nameof(StartButtonText));
            }
        }
    }

    public bool ShowWebExecutionOptions =>
        UseRealAdapter && SelectedConfiguration?.AdapterType == AdapterType.Web;

    public string StartButtonText =>
        !UseRealAdapter
            ? "Start (Mock)"
            : (SelectedConfiguration?.AdapterType == AdapterType.Web ? "Start (Web)" : "Start (Real)");

    public string WebTargetUrl
    {
        get => _webTargetUrl;
        set => SetProperty(ref _webTargetUrl, value);
    }

    public string SelectedWebBrowser
    {
        get => _selectedWebBrowser;
        set => SetProperty(ref _selectedWebBrowser, value);
    }

    public bool WebHeadless
    {
        get => _webHeadless;
        set => SetProperty(ref _webHeadless, value);
    }

    public string WebCdpEndpointUrl
    {
        get => _webCdpEndpointUrl;
        set => SetProperty(ref _webCdpEndpointUrl, value);
    }

    public PreparationMode SelectedPreparationMode
    {
        get => _selectedPreparationMode;
        set => SetProperty(ref _selectedPreparationMode, value);
    }

    public string ActiveRunLabel =>
        _activeSession is null
            ? "No active run"
            : $"{_activeSession.PreparationData.RunName} (#{_activeSession.PreparationData.RunNumber})";

    public TestRunStatus ActiveRunStatus
    {
        get => _activeRunStatus;
        private set
        {
            if (SetProperty(ref _activeRunStatus, value))
            {
                OnPropertyChanged(nameof(ActiveRunStatusText));
                RaiseAllCanExecute();
            }
        }
    }

    public string ActiveRunStatusText =>
        _activeSession is null ? "IDLE" : ActiveRunStatus.ToString().ToUpperInvariant();

    public TestRunOutcome? ActiveRunOutcome
    {
        get => _activeRunOutcome;
        private set
        {
            if (SetProperty(ref _activeRunOutcome, value))
            {
                OnPropertyChanged(nameof(ActiveRunOutcomeText));
            }
        }
    }

    public string ActiveRunOutcomeText =>
        ActiveRunOutcome?.ToString().ToUpperInvariant() ?? "—";

    public bool CanValidateRun =>
        _activeSession is not null &&
        !_isExecuting &&
        TestRunStateRules.CanTransition(_activeSession.CurrentStatus, TestRunStatus.ReadyForValidation);

    public bool CanStartExecution =>
        _activeSession is not null &&
        !_isExecuting &&
        TestRunStateRules.CanTransition(_activeSession.CurrentStatus, TestRunStatus.Running);

    public bool CanPauseRun =>
        _isExecuting &&
        _activeControl is not null &&
        !_activeControl.StopRequested &&
        !_activeControl.PauseRequested &&
        !_activeControl.IsPaused &&
        TestRunStateRules.CanTransition(ActiveRunStatus, TestRunStatus.Paused);

    public bool CanResumeRun =>
        _isExecuting &&
        _activeControl is not null &&
        _activeControl.IsPaused &&
        TestRunStateRules.CanTransition(ActiveRunStatus, TestRunStatus.Running);

    public bool CanStopRun =>
        _isExecuting &&
        _activeControl is not null &&
        !_activeControl.StopRequested &&
        TestRunStateRules.CanTransition(ActiveRunStatus, TestRunStatus.Stopped);

    // Results & Evidence properties
    public TestRunSummary? SelectedHistoryRun
    {
        get => _selectedHistoryRun;
        set
        {
            if (SetProperty(ref _selectedHistoryRun, value))
            {
                LoadSelectedRunTrace();
            }
        }
    }

    public TestRunTraceSummary? SelectedRunTrace
    {
        get => _selectedRunTrace;
        private set
        {
            if (SetProperty(ref _selectedRunTrace, value))
            {
                OnPropertyChanged(nameof(SnapshotSummaryText));
            }
        }
    }

    public string SnapshotSummaryText =>
        SelectedRunTrace?.ConfigurationSnapshot is null
            ? "No configuration snapshot recorded yet."
            : $"{SelectedRunTrace.ConfigurationSnapshot.ApplicationName} v{SelectedRunTrace.ConfigurationSnapshot.ApplicationVersion} | Adapter: {SelectedRunTrace.ConfigurationSnapshot.AdapterType}";

    public AttemptTraceItem? SelectedAttempt
    {
        get => _selectedAttempt;
        set
        {
            if (SetProperty(ref _selectedAttempt, value))
            {
                PopulateAttemptDetails();
            }
        }
    }

    public EvidenceTraceItem? SelectedEvidence
    {
        get => _selectedEvidence;
        set
        {
            if (SetProperty(ref _selectedEvidence, value))
            {
                EvidenceIntegrityStatus = value is null
                    ? "Select an evidence record to verify SHA-256 integrity."
                    : $"Selected: {value.RelativeFilePath}";
                EvidencePreviewText = string.Empty;
                RaiseAllCanExecute();
            }
        }
    }

    public string EvidenceIntegrityStatus
    {
        get => _evidenceIntegrityStatus;
        private set => SetProperty(ref _evidenceIntegrityStatus, value);
    }

    public string EvidencePreviewText
    {
        get => _evidencePreviewText;
        private set => SetProperty(ref _evidencePreviewText, value);
    }

    // Operations
    private void RefreshProjects()
    {
        RunSafely(() =>
        {
            var previousId = SelectedProject?.Id;
            Projects.Clear();
            foreach (var p in _workflow.ListProjects())
            {
                Projects.Add(p);
            }

            SelectedProject = previousId is not null
                ? Projects.FirstOrDefault(p => p.Id == previousId) ?? Projects.FirstOrDefault()
                : Projects.FirstOrDefault();

            SetStatus($"Loaded {Projects.Count} project(s).");
        });
    }

    private void CreateProject()
    {
        RunSafely(() =>
        {
            var created = _workflow.CreateProject(NewProjectCode, NewProjectName, NewProjectDescription, Environment.UserName);
            Projects.Add(created);
            SelectedProject = created;
            NewProjectCode = string.Empty;
            NewProjectName = string.Empty;
            NewProjectDescription = string.Empty;
            SetStatus($"Created project '{created.ProjectCode}'.");
        });
    }

    private void CreateDefaultTemplate()
    {
        if (SelectedProject is null)
        {
            return;
        }

        RunSafely(() =>
        {
            var created = _workflow.CreateDefaultTemplate(SelectedProject.Id, NewTemplateName, Environment.UserName);
            Templates.Add(created);
            SelectedTemplate = created;
            SetStatus($"Created template '{created.TemplateName}' (r{created.LatestRevisionNumber}).");
        });
    }

    private void CreateDocument()
    {
        if (SelectedProject is null)
        {
            return;
        }

        RunSafely(() =>
        {
            var created = _workflow.CreateDocument(SelectedProject.Id, NewDocumentCode, NewDocumentName, null, Environment.UserName);
            Documents.Add(created);
            SelectedDocument = created;
            NewDocumentCode = string.Empty;
            NewDocumentName = string.Empty;
            SetStatus($"Created TCS document '{created.DocumentCode}'.");
        });
    }

    private void CreateConfiguration()
    {
        if (SelectedProject is null)
        {
            return;
        }

        RunSafely(() =>
        {
            var created = _workflow.CreateQuickConfiguration(
                SelectedProject.Id,
                NewConfigName,
                NewConfigAppName,
                NewConfigAppVersion,
                NewConfigTargetName,
                NewConfigAdapterType);

            ReloadConfigurations(created.Id);
            NewConfigName = string.Empty;
            NewConfigAppName = string.Empty;
            SetStatus($"Created test configuration '{created.Name}'.");
        });
    }

    private void BrowseWorkbook()
    {
        var path = _pickWorkbookFile?.Invoke();
        if (!string.IsNullOrWhiteSpace(path))
        {
            SelectedWorkbookPath = path;
        }
    }

    private async Task ImportWorkbookAsync()
    {
        if (SelectedDocument is null || SelectedTemplate is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var docId = SelectedDocument.Id;
            var templateRevId = SelectedTemplate.LatestRevisionId;
            var path = SelectedWorkbookPath;

            var result = await Task.Run(() => _workflow.ImportWorkbook(docId, templateRevId, path, Environment.UserName));

            ImportDiagnostics.Clear();
            foreach (var diag in result.Diagnostics)
            {
                ImportDiagnostics.Add(diag);
            }

            if (result.Succeeded && result.CreatedRevision is not null)
            {
                LoadRevisionsForDocument(result.CreatedRevision.Id);
                SetStatus($"Imported {result.ImportedRowCount} row(s) as TCS Revision r{result.CreatedRevision.RevisionNumber}.");
            }
            else
            {
                SetError($"Import rejected with {result.Diagnostics.Count} diagnostic(s). Review the diagnostics table.");
            }
        }
        catch (Exception ex)
        {
            SetError($"Import failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            RaiseAllCanExecute();
        }
    }

    private void CreateAtcFromSelectedItem()
    {
        if (SelectedTcsRevision is null || SelectedTcsItem is null)
        {
            return;
        }

        RunSafely(() =>
        {
            var step = new AtcStepDefinition(
                Guid.NewGuid().ToString("N"),
                1,
                ActionType.Click.ToString(),
                string.IsNullOrWhiteSpace(NewAtcTargetRef) ? "btn_ok" : NewAtcTargetRef.Trim(),
                ParametersJson: null,
                ExpectedResult: SelectedTcsItem.ExpectedResult ?? "OK",
                TimeoutMs: 5000,
                Description: SelectedTcsItem.Title);

            var atc = _workflow.CreateAtcFromTcsItem(
                SelectedTcsRevision.Id,
                SelectedTcsItem.Id,
                NewAtcKey,
                NewAtcTitle,
                Environment.UserName,
                [step]);

            LoadAtcSelectionList();
            SetStatus($"Created ATC '{atc.AtcKey}' r{atc.RevisionNumber} linked to TCS item '{SelectedTcsItem.TcsKey}'.");
        });
    }

    private void CreateDraftRun()
    {
        if (SelectedProject is null || SelectedConfiguration is null)
        {
            return;
        }

        var selectedAtcIds = AtcSelectionItems
            .Where(i => i.IsSelected)
            .Select(i => i.Atc.Id)
            .ToList();

        RunSafely(() =>
        {
            _activeSession = _workflow.CreateDraftRun(
                SelectedProject.Id,
                SelectedConfiguration.Id,
                NewRunName,
                SelectedFailurePolicy,
                Environment.UserName,
                selectedAtcIds);

            ActiveRunStatus = _activeSession.CurrentStatus;
            ActiveRunOutcome = null;
            ValidationFindings.Clear();
            ExecutionLog.Clear();
            ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] Created Draft Test Run '{_activeSession.PreparationData.RunName}' (#{_activeSession.PreparationData.RunNumber}).");
            OnPropertyChanged(nameof(ActiveRunLabel));
            RefreshTestRuns();
            SetStatus($"Created Draft Test Run '{_activeSession.PreparationData.RunName}'.");
        });
    }

    private void ValidateActiveRun()
    {
        if (_activeSession is null)
        {
            return;
        }

        RunSafely(() =>
        {
            _activeSession = _workflow.ValidateDraftRun(_activeSession);
            ActiveRunStatus = _activeSession.CurrentStatus;
            ValidationFindings.Clear();
            foreach (var f in _activeSession.Findings)
            {
                ValidationFindings.Add(f);
            }

            ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] Validation result → {ActiveRunStatus}.");
            RefreshTestRuns();
            SetStatus(ActiveRunStatus == TestRunStatus.Ready
                ? "Validation passed. Test Run is READY."
                : "Validation failed. Review findings before executing.");
        });
    }

    private async Task ExecuteActiveRunAsync()
    {
        if (_activeSession is null || _isExecuting)
        {
            return;
        }

        _activeControl = new ExecutionControl();
        _isExecuting = true;
        RaiseAllCanExecute();

        try
        {
            var session = _activeSession;
            var control = _activeControl;
            var options = new ExecutionOptions(
                UseRealAdapter: UseRealAdapter,
                TargetUrl: WebTargetUrl,
                Browser: SelectedWebBrowser,
                Headless: WebHeadless,
                CdpEndpointUrl: WebCdpEndpointUrl,
                PreparationMode: UseRealAdapter ? SelectedPreparationMode : null,
                SimulateFailureOnFirstStep: SimulateFailureOnFirstStep);

            var summary = await Task.Run(() => _workflow.ExecuteRunAsync(
                session,
                control,
                options,
                onStatusChanged: status => _dispatchToUi(() =>
                {
                    _activeSession = _activeSession is null ? null : _activeSession with { CurrentStatus = status };
                    ActiveRunStatus = status;
                    RaiseAllCanExecute();
                }),
                onLog: message => _dispatchToUi(() =>
                {
                    ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
                })));

            _activeSession = _activeSession with { CurrentStatus = summary.FinalStatus };
            ActiveRunStatus = summary.FinalStatus;
            ActiveRunOutcome = summary.FinalOutcome;
            RefreshTestRuns(selectRunId: summary.TestRunId);
            SetStatus($"Run finished: {summary.FinalStatus} / {summary.FinalOutcome}.");
        }
        catch (Exception ex)
        {
            SetError($"Execution failed: {ex.Message}");
            ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}");
        }
        finally
        {
            _isExecuting = false;
            _activeControl = null;
            RaiseAllCanExecute();
        }
    }

    private void PauseActiveRun()
    {
        _activeControl?.RequestPause();
        ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] Pause requested (takes effect after current ATC/Attempt finishes).");
        SetStatus("Pausing after current ATC...");
        RaiseAllCanExecute();
    }

    private void ResumeActiveRun()
    {
        _activeControl?.Resume();
        ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] Resume requested.");
        SetStatus("Resuming execution...");
        RaiseAllCanExecute();
    }

    private void StopActiveRun()
    {
        _activeControl?.RequestStop();
        ExecutionLog.Add($"[{DateTime.Now:HH:mm:ss}] Stop requested.");
        SetStatus("Stop requested...");
        RaiseAllCanExecute();
    }

    private void LoadProjectData()
    {
        Templates.Clear();
        Documents.Clear();
        TcsRevisions.Clear();
        TcsItems.Clear();
        Configurations.Clear();
        AtcSelectionItems.Clear();
        TestRuns.Clear();

        if (SelectedProject is null)
        {
            SelectedTemplate = null;
            SelectedDocument = null;
            SelectedConfiguration = null;
            SelectedHistoryRun = null;
            return;
        }

        RunSafely(() =>
        {
            foreach (var t in _workflow.ListTemplates(SelectedProject.Id))
            {
                Templates.Add(t);
            }
            SelectedTemplate = Templates.FirstOrDefault();

            foreach (var d in _workflow.ListDocuments(SelectedProject.Id))
            {
                Documents.Add(d);
            }
            SelectedDocument = Documents.FirstOrDefault();

            ReloadConfigurations();
            LoadAtcSelectionList();
            RefreshTestRuns();
        });
    }

    private void ReloadConfigurations(string? selectId = null)
    {
        Configurations.Clear();
        if (SelectedProject is null)
        {
            return;
        }

        foreach (var c in _workflow.ListConfigurations(SelectedProject.Id))
        {
            Configurations.Add(c);
        }

        SelectedConfiguration = selectId is not null
            ? Configurations.FirstOrDefault(c => c.Id == selectId) ?? Configurations.FirstOrDefault()
            : Configurations.FirstOrDefault();
    }

    private void LoadRevisionsForDocument(string? selectRevisionId = null)
    {
        TcsRevisions.Clear();
        TcsItems.Clear();

        if (SelectedDocument is null)
        {
            SelectedTcsRevision = null;
            return;
        }

        foreach (var r in _workflow.ListRevisions(SelectedDocument.Id).OrderByDescending(r => r.RevisionNumber))
        {
            TcsRevisions.Add(r);
        }

        SelectedTcsRevision = selectRevisionId is not null
            ? TcsRevisions.FirstOrDefault(r => r.Id == selectRevisionId) ?? TcsRevisions.FirstOrDefault()
            : TcsRevisions.FirstOrDefault();
    }

    private void LoadItemsForRevision()
    {
        TcsItems.Clear();
        if (SelectedTcsRevision is null)
        {
            SelectedTcsItem = null;
            return;
        }

        foreach (var item in _workflow.ListItems(SelectedTcsRevision.Id))
        {
            TcsItems.Add(item);
        }

        SelectedTcsItem = TcsItems.FirstOrDefault();
    }

    private void LoadAtcSelectionList()
    {
        AtcSelectionItems.Clear();
        if (SelectedProject is null)
        {
            return;
        }

        foreach (var atc in _workflow.ListAtcRevisionsByProject(SelectedProject.Id))
        {
            AtcSelectionItems.Add(new SelectableAtcItem(atc, RaiseAllCanExecute));
        }

        RaiseAllCanExecute();
    }

    private void RefreshTestRuns(string? selectRunId = null)
    {
        var targetId = selectRunId ?? SelectedHistoryRun?.Id;
        TestRuns.Clear();

        if (SelectedProject is null)
        {
            SelectedHistoryRun = null;
            return;
        }

        foreach (var run in _workflow.ListTestRuns(SelectedProject.Id))
        {
            TestRuns.Add(run);
        }

        SelectedHistoryRun = targetId is not null
            ? TestRuns.FirstOrDefault(r => r.Id == targetId) ?? TestRuns.FirstOrDefault()
            : TestRuns.FirstOrDefault();
    }

    private void LoadSelectedRunTrace()
    {
        TraceAttempts.Clear();
        TraceSteps.Clear();
        TraceFailures.Clear();
        TraceEvidence.Clear();
        SelectedAttempt = null;
        SelectedEvidence = null;

        if (SelectedHistoryRun is null)
        {
            SelectedRunTrace = null;
            return;
        }

        RunSafely(() =>
        {
            SelectedRunTrace = _workflow.GetTestRunTrace(SelectedHistoryRun.Id, maskSensitiveValues: true);
            if (SelectedRunTrace is null)
            {
                return;
            }

            foreach (var attempt in SelectedRunTrace.Attempts)
            {
                TraceAttempts.Add(attempt);
            }

            SelectedAttempt = TraceAttempts.FirstOrDefault();
        });
    }

    private void PopulateAttemptDetails()
    {
        TraceSteps.Clear();
        TraceFailures.Clear();
        TraceEvidence.Clear();
        SelectedEvidence = null;

        if (SelectedAttempt is null)
        {
            return;
        }

        foreach (var step in SelectedAttempt.Steps)
        {
            TraceSteps.Add(step);
        }

        foreach (var failure in SelectedAttempt.Failures)
        {
            TraceFailures.Add(failure);
        }

        foreach (var evidence in SelectedAttempt.Evidence)
        {
            TraceEvidence.Add(evidence);
        }

        SelectedEvidence = TraceEvidence.FirstOrDefault();
    }

    private void VerifySelectedEvidence()
    {
        if (SelectedEvidence is null)
        {
            return;
        }

        RunSafely(() =>
        {
            var valid = _workflow.VerifyEvidenceIntegrity(SelectedEvidence.RelativeFilePath, SelectedEvidence.FileHash);
            EvidenceIntegrityStatus = valid
                ? $"SHA-256 VERIFIED ✓ ({SelectedEvidence.FileHash[..Math.Min(16, SelectedEvidence.FileHash.Length)]}...)"
                : "SHA-256 MISMATCH / FILE MISSING ✗";

            if (valid && SelectedEvidence.RelativeFilePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = _workflow.ReadEvidenceBytes(SelectedEvidence.RelativeFilePath);
                EvidencePreviewText = System.Text.Encoding.UTF8.GetString(bytes);
            }
            else if (valid)
            {
                var bytes = _workflow.ReadEvidenceBytes(SelectedEvidence.RelativeFilePath);
                EvidencePreviewText = $"Binary evidence file ({bytes.Length} bytes). Use 'Open Folder' to inspect.";
            }
            else
            {
                EvidencePreviewText = string.Empty;
            }
        });
    }

    private void OnThemeServiceChanged(object? sender, EventArgs e) =>
        _dispatchToUi(RaiseThemeProperties);

    private void RaiseThemeProperties()
    {
        OnPropertyChanged(nameof(SelectedThemeMode));
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(EffectiveThemeLabel));
        OnPropertyChanged(nameof(ToggleThemeIcon));
    }

    private void RaiseAllCanExecute()
    {
        CreateDefaultTemplateCommand.RaiseCanExecuteChanged();
        CreateDocumentCommand.RaiseCanExecuteChanged();
        CreateConfigurationCommand.RaiseCanExecuteChanged();
        ImportWorkbookCommand.RaiseCanExecuteChanged();
        CreateAtcFromItemCommand.RaiseCanExecuteChanged();
        CreateDraftRunCommand.RaiseCanExecuteChanged();
        ValidateRunCommand.RaiseCanExecuteChanged();
        StartExecutionCommand.RaiseCanExecuteChanged();
        PauseExecutionCommand.RaiseCanExecuteChanged();
        ResumeExecutionCommand.RaiseCanExecuteChanged();
        StopExecutionCommand.RaiseCanExecuteChanged();
        RefreshHistoryCommand.RaiseCanExecuteChanged();
        VerifyEvidenceCommand.RaiseCanExecuteChanged();
    }

    private void RunSafely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private void SetStatus(string message)
    {
        HasError = false;
        StatusMessage = message;
    }

    private void SetError(string message)
    {
        HasError = true;
        StatusMessage = message;
    }

    public void Dispose()
    {
        _themeService.ThemeChanged -= OnThemeServiceChanged;
    }
}
