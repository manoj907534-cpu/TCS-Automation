using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Abstractions.Testing;
using Tcs.Application.Execution;
using Tcs.Application.Import;
using Tcs.Core.Configuration;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Core.Persistence;
using Tcs.Core.Workspace;

namespace Tcs.Application.Workspace;

public sealed record ValidationFinding(
    string Severity,
    string Code,
    string Message,
    string? Target = null);

public sealed record PreparedRunSession(
    TestRunPreparationData PreparationData,
    TestRunStatus CurrentStatus,
    IReadOnlyList<ValidationFinding> Findings);

public sealed record ExecutionOptions(
    bool UseRealAdapter = false,
    string? TargetUrl = null,
    string Browser = "chromium",
    bool Headless = true,
    string? CdpEndpointUrl = null,
    PreparationMode? PreparationMode = null,
    int TimeoutMs = 10_000,
    bool SimulateFailureOnFirstStep = false,
    string? BrowserExecutablePath = null,
    string? WindowsExecutablePath = null,
    string? WindowsArguments = null,
    string? WindowsProcessName = null,
    string? WindowsWindowTitle = null);

/// <summary>
/// Coordinates the primary M8 operator workflow over existing Core and Application services
/// without exposing SQLite, Dapper, Playwright, or state-machine transition rules to the WPF layer.
/// </summary>
public sealed class OperatorWorkflowService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IOperatorWorkspaceStore _workspaceStore;
    private readonly ITcsImportStore _importStore;
    private readonly ITestConfigurationStore _configurationStore;
    private readonly TcsImportService _importService;
    private readonly TestExecutionEngine _executionEngine;
    private readonly IEvidenceStore _evidenceStore;
    private readonly Func<AdapterType, ITestTargetAdapter?>? _adapterFactory;

    public OperatorWorkflowService(
        IOperatorWorkspaceStore workspaceStore,
        ITcsImportStore importStore,
        ITestConfigurationStore configurationStore,
        TcsImportService importService,
        TestExecutionEngine executionEngine,
        IEvidenceStore evidenceStore,
        Func<AdapterType, ITestTargetAdapter?>? adapterFactory = null)
    {
        _workspaceStore = workspaceStore ?? throw new ArgumentNullException(nameof(workspaceStore));
        _importStore = importStore ?? throw new ArgumentNullException(nameof(importStore));
        _configurationStore = configurationStore ?? throw new ArgumentNullException(nameof(configurationStore));
        _importService = importService ?? throw new ArgumentNullException(nameof(importService));
        _executionEngine = executionEngine ?? throw new ArgumentNullException(nameof(executionEngine));
        _evidenceStore = evidenceStore ?? throw new ArgumentNullException(nameof(evidenceStore));
        _adapterFactory = adapterFactory;
    }

    public bool HasRealAdapter(AdapterType adapterType)
    {
        if (_adapterFactory is null)
        {
            return false;
        }

        // Only probe known wired adapters without leaking resources.
        var adapter = _adapterFactory(adapterType);
        if (adapter is null)
        {
            return false;
        }

        if (adapter is IDisposable d)
        {
            d.Dispose();
        }
        else if (adapter is IAsyncDisposable ad)
        {
            ad.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        return true;
    }

    public IReadOnlyList<ProjectSummary> ListProjects() => _workspaceStore.ListProjects();

    public ProjectSummary CreateProject(string projectCode, string name, string? description, string createdBy)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
        {
            throw new ArgumentException("Project code is required.", nameof(projectCode));
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Project name is required.", nameof(name));
        }

        var id = Guid.NewGuid().ToString("N");
        var code = projectCode.Trim();
        var trimmedName = name.Trim();
        var desc = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        var actor = string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy.Trim();

        _workspaceStore.CreateProject(new Project(id, code, trimmedName, actor, ProjectStatus.Active, desc));
        return new ProjectSummary(id, code, trimmedName, desc, ProjectStatus.Active, actor);
    }

    public IReadOnlyList<TemplateOption> ListTemplates(string projectId) =>
        _workspaceStore.ListTemplatesByProject(projectId);

    public TemplateOption CreateDefaultTemplate(string projectId, string templateName, string createdBy)
    {
        if (string.IsNullOrWhiteSpace(templateName))
        {
            throw new ArgumentException("Template name is required.", nameof(templateName));
        }

        var templateId = Guid.NewGuid().ToString("N");
        var trimmedName = templateName.Trim();
        var actor = string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy.Trim();

        _importStore.CreateTemplate(new TcsTemplateEntity(templateId, projectId, trimmedName, RevisionStatus.Active));

        var definitionJson = JsonSerializer.Serialize(TcsTemplateDefinition.CreateDefault(), JsonOptions);
        var rev = _importStore.CreateTemplateRevision(templateId, definitionJson, actor, "Initial default template");

        return new TemplateOption(templateId, trimmedName, rev.Id, rev.RevisionNumber, rev.DefinitionJson);
    }

    public IReadOnlyList<TcsDocument> ListDocuments(string projectId) =>
        _importStore.ListDocumentsByProject(projectId);

    public TcsDocument CreateDocument(
        string projectId,
        string documentCode,
        string name,
        string? description,
        string createdBy)
    {
        if (string.IsNullOrWhiteSpace(documentCode))
        {
            throw new ArgumentException("Document code is required.", nameof(documentCode));
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Document name is required.", nameof(name));
        }

        var doc = new TcsDocument(
            Guid.NewGuid().ToString("N"),
            projectId,
            documentCode.Trim(),
            name.Trim(),
            string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy.Trim(),
            TcsDocumentStatus.Active,
            string.IsNullOrWhiteSpace(description) ? null : description.Trim());

        _importStore.CreateDocument(doc);
        return doc;
    }

    public TcsImportResult ImportWorkbook(
        string tcsDocumentId,
        string templateRevisionId,
        string filePath,
        string importedBy)
    {
        var actor = string.IsNullOrWhiteSpace(importedBy) ? Environment.UserName : importedBy.Trim();
        return _importService.ImportWorkbook(tcsDocumentId, templateRevisionId, filePath, actor);
    }

    public IReadOnlyList<TcsRevision> ListRevisions(string tcsDocumentId) =>
        _importStore.ListRevisionsByDocument(tcsDocumentId);

    public IReadOnlyList<TcsItemEntity> ListItems(string tcsRevisionId) =>
        _importStore.ListItemsByRevision(tcsRevisionId);

    public IReadOnlyList<AtcRevisionOption> ListAtcRevisionsByProject(string projectId) =>
        _workspaceStore.ListAtcRevisionsByProject(projectId);

    public IReadOnlyList<AtcRevisionOption> ListAtcRevisionsByTcsRevision(string tcsRevisionId) =>
        _workspaceStore.ListAtcRevisionsByTcsRevision(tcsRevisionId);

    public IReadOnlyList<DatasetOption> ListDatasets(string atcRevisionId) =>
        _workspaceStore.ListDatasetsByAtcRevision(atcRevisionId);

    public AtcRevision CreateAtcFromTcsItem(
        string tcsRevisionId,
        string sourceTcsItemId,
        string atcKey,
        string title,
        string createdBy,
        IReadOnlyList<AtcStepDefinition>? steps = null,
        IReadOnlyList<AtcDatasetDefinition>? datasets = null)
    {
        var effectiveSteps = steps is { Count: > 0 }
            ? steps
            :
            [
                new AtcStepDefinition(
                    Guid.NewGuid().ToString("N"),
                    1,
                    ActionType.Click.ToString(),
                    "btn_ok",
                    ParametersJson: null,
                    ExpectedResult: "Control clicked successfully",
                    TimeoutMs: 5000,
                    Description: "Default smoke step")
            ];

        var actor = string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy.Trim();
        return _importStore.CreateAtcRevision(new AtcCreateRequest(
            Guid.NewGuid().ToString("N"),
            tcsRevisionId,
            sourceTcsItemId,
            atcKey.Trim(),
            title.Trim(),
            actor,
            effectiveSteps,
            datasets ?? []));
    }

    public IReadOnlyList<TestConfigurationSummary> ListConfigurations(string projectId) =>
        _workspaceStore.ListTestConfigurationSummariesByProject(projectId);

    public TestConfigurationEntity CreateQuickConfiguration(
        string projectId,
        string configName,
        string applicationName,
        string applicationVersion,
        string targetName,
        AdapterType adapterType,
        string? hostIdentifier = null)
    {
        if (string.IsNullOrWhiteSpace(configName))
        {
            throw new ArgumentException("Configuration name is required.", nameof(configName));
        }

        if (string.IsNullOrWhiteSpace(applicationName))
        {
            throw new ArgumentException("Application name is required.", nameof(applicationName));
        }

        if (string.IsNullOrWhiteSpace(applicationVersion))
        {
            throw new ArgumentException("Application version is required.", nameof(applicationVersion));
        }

        if (string.IsNullOrWhiteSpace(targetName))
        {
            throw new ArgumentException("Target name is required.", nameof(targetName));
        }

        var appId = Guid.NewGuid().ToString("N");
        var appVersionId = Guid.NewGuid().ToString("N");
        var targetId = Guid.NewGuid().ToString("N");
        var configId = Guid.NewGuid().ToString("N");

        _configurationStore.CreateApplication(new ApplicationEntity(appId, projectId, applicationName.Trim()));
        _configurationStore.CreateApplicationVersion(new ApplicationVersionEntity(appVersionId, appId, applicationVersion.Trim()));
        _configurationStore.CreateTarget(new TargetEntity(
            targetId,
            projectId,
            targetName.Trim(),
            adapterType switch
            {
                AdapterType.Windows => "WINDOWS_DESKTOP",
                AdapterType.EmbeddedLinuxQt => "EMBEDDED_LINUX_QT",
                AdapterType.Web => "WEB_BROWSER",
                _ => throw new ArgumentOutOfRangeException(nameof(adapterType), adapterType, null)
            },
            string.IsNullOrWhiteSpace(hostIdentifier) ? null : hostIdentifier.Trim()));

        var config = new TestConfigurationEntity(
            configId,
            projectId,
            configName.Trim(),
            appId,
            appVersionId,
            targetId,
            adapterType,
            []);

        _configurationStore.CreateTestConfiguration(config);
        return config;
    }

    public PreparedRunSession CreateDraftRun(
        string projectId,
        string testConfigurationId,
        string runName,
        FailureContinuationPolicy failureContinuationPolicy,
        string createdBy,
        IReadOnlyList<string> atcRevisionIds)
    {
        if (string.IsNullOrWhiteSpace(runName))
        {
            throw new ArgumentException("Run name is required.", nameof(runName));
        }

        if (atcRevisionIds is null || atcRevisionIds.Count == 0)
        {
            throw new ArgumentException("Select at least one ATC revision before creating a Draft Test Run.", nameof(atcRevisionIds));
        }

        var runNumber = _workspaceStore.GetNextRunNumber(projectId);
        var testRunId = Guid.NewGuid().ToString("N");
        var actor = string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy.Trim();

        var selections = atcRevisionIds
            .Select(id => (AtcRevisionId: id, SelectedDatasetIds: (IReadOnlyCollection<string>?)null))
            .ToList();

        var prepData = _importService.PrepareTestRunFromConfiguration(
            testRunId,
            testConfigurationId,
            runName.Trim(),
            runNumber,
            failureContinuationPolicy,
            actor,
            selections);

        _executionEngine.CreateDraft(prepData);

        return new PreparedRunSession(prepData, TestRunStatus.Draft, []);
    }

    public PreparedRunSession ValidateDraftRun(PreparedRunSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var findings = EvaluateRunFindings(session.PreparationData);
        var hasBlocking = findings.Any(f => string.Equals(f.Severity, "ERROR", StringComparison.OrdinalIgnoreCase));
        var findingsJson = JsonSerializer.Serialize(findings, JsonOptions);

        var result = _executionEngine.ValidateRun(
            session.CurrentStatus,
            session.PreparationData.TestRunId,
            hasBlocking,
            findingsJson);

        var nextStatus = result == ValidationResult.Passed
            ? TestRunStatus.Ready
            : TestRunStatus.ValidationFailed;

        return session with { CurrentStatus = nextStatus, Findings = findings };
    }

    public Task<TestRunExecutionSummary> ExecuteWithMockAdapterAsync(
        PreparedRunSession session,
        ExecutionControl control,
        CancellationToken cancellationToken = default,
        Action<TestRunStatus>? onStatusChanged = null,
        Action<string>? onLog = null,
        ITestTargetAdapter? adapterOverride = null,
        bool simulateFailureOnFirstStep = false) =>
        ExecuteRunAsync(
            session,
            control,
            new ExecutionOptions(UseRealAdapter: false, SimulateFailureOnFirstStep: simulateFailureOnFirstStep),
            cancellationToken,
            onStatusChanged,
            onLog,
            adapterOverride);

    public async Task<TestRunExecutionSummary> ExecuteRunAsync(
        PreparedRunSession session,
        ExecutionControl control,
        ExecutionOptions? options = null,
        CancellationToken cancellationToken = default,
        Action<TestRunStatus>? onStatusChanged = null,
        Action<string>? onLog = null,
        ITestTargetAdapter? adapterOverride = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(control);

        var opts = options ?? new ExecutionOptions();
        var ownsAdapter = adapterOverride is null;
        ITestTargetAdapter adapter;

        if (adapterOverride is not null)
        {
            adapter = adapterOverride;
        }
        else if (opts.UseRealAdapter)
        {
            adapter = _adapterFactory?.Invoke(session.PreparationData.AdapterType)
                ?? throw new NotSupportedException(
                    $"No real adapter is registered yet for '{session.PreparationData.AdapterType}'. Use Mock mode or implement the adapter first.");
        }
        else
        {
            adapter = CreateConfiguredMockAdapter(session.PreparationData, opts.SimulateFailureOnFirstStep);
        }

        try
        {
            var adapterKind = session.PreparationData.AdapterType switch
            {
                AdapterType.Windows => AdapterKind.Windows,
                AdapterType.EmbeddedLinuxQt => AdapterKind.EmbeddedLinuxQt,
                AdapterType.Web => AdapterKind.Web,
                _ => throw new ArgumentOutOfRangeException(nameof(session.PreparationData.AdapterType))
            };

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? hostIdentifier;
            string? appExecutable;

            if (opts.UseRealAdapter && adapterKind == AdapterKind.Web)
            {
                hostIdentifier = string.IsNullOrWhiteSpace(opts.TargetUrl) ? null : opts.TargetUrl.Trim();
                appExecutable = hostIdentifier;
                props["browser"] = string.IsNullOrWhiteSpace(opts.Browser) ? "chromium" : opts.Browser.Trim();
                props["headless"] = opts.Headless ? "true" : "false";
                props["timeoutMs"] = Math.Max(500, opts.TimeoutMs).ToString();
                if (!string.IsNullOrWhiteSpace(opts.CdpEndpointUrl))
                {
                    props["cdpUrl"] = opts.CdpEndpointUrl.Trim();
                }

                if (!string.IsNullOrWhiteSpace(opts.BrowserExecutablePath))
                {
                    props["executablePath"] = opts.BrowserExecutablePath.Trim();
                }
            }
            else if (opts.UseRealAdapter && adapterKind == AdapterKind.Windows)
            {
                var exePath = !string.IsNullOrWhiteSpace(opts.WindowsExecutablePath)
                    ? opts.WindowsExecutablePath.Trim()
                    : null;
                hostIdentifier = exePath ?? (string.IsNullOrWhiteSpace(opts.WindowsWindowTitle) ? null : opts.WindowsWindowTitle.Trim());
                appExecutable = exePath;
                props["timeoutMs"] = Math.Max(500, opts.TimeoutMs).ToString();

                if (exePath is not null)
                {
                    props["executablePath"] = exePath;
                }

                if (!string.IsNullOrWhiteSpace(opts.WindowsArguments))
                {
                    props["arguments"] = opts.WindowsArguments.Trim();
                }

                if (!string.IsNullOrWhiteSpace(opts.WindowsProcessName))
                {
                    props["processName"] = opts.WindowsProcessName.Trim();
                }

                if (!string.IsNullOrWhiteSpace(opts.WindowsWindowTitle))
                {
                    props["windowTitle"] = opts.WindowsWindowTitle.Trim();
                }
            }
            else
            {
                hostIdentifier = "local-mock";
                appExecutable = session.PreparationData.ConfigurationSnapshot.ApplicationVersion;
            }

            var connectionInfo = new ConnectionInfo(
                HostIdentifier: hostIdentifier,
                NetworkIdentifier: adapterKind.ToString(),
                Properties: props);

            var appInfo = new ApplicationInfo(
                session.PreparationData.ConfigurationSnapshot.ApplicationName,
                appExecutable,
                opts.UseRealAdapter && adapterKind == AdapterKind.Windows && !string.IsNullOrWhiteSpace(opts.WindowsArguments)
                    ? opts.WindowsArguments.Trim()
                    : null);

            var preparationMode = opts.PreparationMode ??
                (adapterKind == AdapterKind.EmbeddedLinuxQt ? PreparationMode.AlreadyRunning : PreparationMode.Automatic);

            var modeLabel = opts.UseRealAdapter ? "REAL" : "MOCK";
            var idMethod = adapterKind == AdapterKind.Web ? "CSS" : "UIA3";

            onLog?.Invoke($"Starting Test Run '{session.PreparationData.RunName}' ({session.PreparationData.AdapterType}, {modeLabel} adapter, {preparationMode}).");

            var summary = await _executionEngine.ExecuteAsync(
                session.PreparationData,
                adapter,
                connectionInfo,
                appInfo,
                preparationMode,
                mappingLookup: (step, atc) =>
                {
                    var logicalKey = string.IsNullOrWhiteSpace(step.TargetReference)
                        ? $"control-{step.StepSequence}"
                        : step.TargetReference;

                    return _workspaceStore.EnsureStrongObjectMapping(
                        session.PreparationData.ProjectId,
                        atc.AtcKey,
                        logicalKey,
                        session.PreparationData.AdapterType,
                        logicalKey,
                        idMethod);
                },
                control: control,
                cancellationToken: cancellationToken,
                onStatusChanged: status =>
                {
                    onLog?.Invoke($"Run status → {status}");
                    onStatusChanged?.Invoke(status);
                }).ConfigureAwait(false);

            onLog?.Invoke($"Completed with status {summary.FinalStatus}, outcome {summary.FinalOutcome} ({summary.Attempts.Count} attempt(s)).");
            return summary;
        }
        finally
        {
            if (ownsAdapter)
            {
                if (adapter is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else if (adapter is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }

    public IReadOnlyList<TestRunSummary> ListTestRuns(string projectId) =>
        _workspaceStore.ListTestRunsByProject(projectId);

    public IReadOnlyList<TestRunValidationSummary> ListValidations(string testRunId) =>
        _workspaceStore.ListValidationsByTestRun(testRunId);

    public TestRunTraceSummary? GetTestRunTrace(string testRunId, bool maskSensitiveValues = true) =>
        _workspaceStore.GetTestRunTrace(testRunId, maskSensitiveValues);

    public bool VerifyEvidenceIntegrity(string relativeFilePath, string expectedSha256Hex) =>
        _evidenceStore.VerifyIntegrity(relativeFilePath, expectedSha256Hex);

    public byte[] ReadEvidenceBytes(string relativeFilePath) =>
        _evidenceStore.Read(relativeFilePath);

    private static IReadOnlyList<ValidationFinding> EvaluateRunFindings(TestRunPreparationData data)
    {
        var findings = new List<ValidationFinding>();

        if (data.AtcSelections.Count == 0)
        {
            findings.Add(new ValidationFinding("ERROR", "NO_ATC_SELECTED", "At least one ATC revision must be selected."));
        }

        foreach (var atc in data.AtcSelections)
        {
            if (atc.Steps.Count == 0)
            {
                findings.Add(new ValidationFinding(
                    "ERROR",
                    "ATC_NO_STEPS",
                    $"ATC '{atc.AtcKey}' has no executable steps.",
                    atc.AtcKey));
                continue;
            }

            foreach (var step in atc.Steps)
            {
                if (string.IsNullOrWhiteSpace(step.ActionType))
                {
                    findings.Add(new ValidationFinding(
                        "ERROR",
                        "STEP_MISSING_ACTION",
                        $"ATC '{atc.AtcKey}' step {step.StepSequence} has no action type.",
                        $"{atc.AtcKey}#{step.StepSequence}"));
                }
            }
        }

        if (data.ConfigurationSnapshot.Modules.Count == 0)
        {
            findings.Add(new ValidationFinding(
                "WARNING",
                "NO_MODULES_CONFIGURED",
                "Test Configuration has no hardware/firmware/software module versions attached."));
        }

        if (findings.Count == 0)
        {
            findings.Add(new ValidationFinding("INFO", "VALIDATION_OK", "All pre-execution checks passed."));
        }

        return findings;
    }

    private static MockTestTargetAdapter CreateConfiguredMockAdapter(
        TestRunPreparationData data,
        bool simulateFailureOnFirstStep)
    {
        var adapterKind = data.AdapterType switch
        {
            AdapterType.Windows => AdapterKind.Windows,
            AdapterType.EmbeddedLinuxQt => AdapterKind.EmbeddedLinuxQt,
            AdapterType.Web => AdapterKind.Web,
            _ => throw new ArgumentOutOfRangeException(nameof(data.AdapterType))
        };

        var adapter = new MockTestTargetAdapter(adapterKind);
        var isFirstStep = true;

        foreach (var atc in data.AtcSelections)
        {
            var datasetCount = Math.Max(1, atc.Datasets.Count);
            for (var d = 0; d < datasetCount; d++)
            {
                foreach (var step in atc.Steps)
                {
                    adapter.EnqueueIdentificationResult(new IdentificationResult(
                        Outcome: IdentificationOutcome.Found,
                        MatchedObjectRef: new ObjectRef(step.TargetReference ?? $"control-{step.StepSequence}"),
                        CandidateDetails: "Resolved by MockTestTargetAdapter"));

                    if (simulateFailureOnFirstStep && isFirstStep)
                    {
                        adapter.EnqueueStepResult(new StepExecutionResult(
                            Outcome: StepOutcome.Mismatch,
                            VerificationPerformed: true,
                            DurationMs: 25,
                            ActualResult: "Unexpected mock value",
                            Failure: new FailureInfo(
                                FailureCategoryHint.TestFailure,
                                "Simulated assertion mismatch on first step.",
                                Code: "MOCK_MISMATCH")));
                    }
                    else
                    {
                        adapter.EnqueueStepResult(new StepExecutionResult(
                            Outcome: StepOutcome.Match,
                            VerificationPerformed: true,
                            DurationMs: 25,
                            ActualResult: step.ExpectedResult ?? "OK"));
                    }

                    isFirstStep = false;
                }
            }
        }

        return adapter;
    }
}
