using System;
using System.IO;
using Serilog;
using Tcs.Adapters.Web;
#if NET8_0_WINDOWS
using Tcs.Adapters.Windows;
#endif
using Tcs.Application.Execution;
using Tcs.Application.Import;
using Tcs.Application.Workspace;
using Tcs.Core.Domain;
using Tcs.Data.Sqlite;
using Tcs.Evidence;
using Tcs.Infrastructure.Import;
using Tcs.Infrastructure.Logging;

namespace Tcs.Infrastructure.Composition;

/// <summary>
/// Single composition root for the desktop application so Tcs.Ui stays decoupled from
/// SQLite, Dapper, ClosedXML, Serilog, Playwright, FlaUI/UIA3, and filesystem evidence internals.
/// </summary>
public sealed class TcsWorkspaceContext : IDisposable
{
    private readonly ILogger? _serilogLogger;

    public TcsWorkspaceContext(
        string workspaceDirectory,
        string databasePath,
        string evidenceDirectory,
        string logDirectory,
        OperatorWorkflowService workflowService,
        ILogger? serilogLogger)
    {
        WorkspaceDirectory = workspaceDirectory;
        DatabasePath = databasePath;
        EvidenceDirectory = evidenceDirectory;
        LogDirectory = logDirectory;
        WorkflowService = workflowService;
        _serilogLogger = serilogLogger;
    }

    public string WorkspaceDirectory { get; }

    public string DatabasePath { get; }

    public string EvidenceDirectory { get; }

    public string LogDirectory { get; }

    public OperatorWorkflowService WorkflowService { get; }

    public static TcsWorkspaceContext InitializeDefault()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(localAppData, "TCSAutomation");
        return Initialize(root);
    }

    public static TcsWorkspaceContext Initialize(string workspaceDirectory)
    {
        if (string.IsNullOrWhiteSpace(workspaceDirectory))
        {
            throw new ArgumentException("Workspace directory must not be empty.", nameof(workspaceDirectory));
        }

        Directory.CreateDirectory(workspaceDirectory);

        var dbPath = Path.Combine(workspaceDirectory, "tcs-automation.db");
        var evidenceDir = Path.Combine(workspaceDirectory, "evidence");
        var logDir = Path.Combine(workspaceDirectory, "logs");

        Directory.CreateDirectory(evidenceDir);
        Directory.CreateDirectory(logDir);

        var database = new SqliteDatabase($"Data Source={dbPath};");
        new SqliteSchemaMigrator(database).Migrate();

        var serilogLogger = SerilogExecutionLogger.CreateFileLogger(logDir);
        var executionLogger = new SerilogExecutionLogger(serilogLogger);

        var evidenceStore = new LocalFileEvidenceStore(evidenceDir);
        var evidenceMetadataStore = new SqliteEvidenceMetadataStore(database);
        var executionStore = new SqliteExecutionStore(database);
        var importStore = new SqliteTcsImportStore(database);
        var configurationStore = new SqliteTestConfigurationStore(database);
        var workspaceStore = new SqliteOperatorWorkspaceStore(database);
        var workbookParser = new ClosedXmlTcsWorkbookParser();

        var importService = new TcsImportService(
            workbookParser,
            importStore,
            configurationStore,
            executionLogger);

        var executionEngine = new TestExecutionEngine(
            executionStore,
            evidenceStore: evidenceStore,
            evidenceMetadataStore: evidenceMetadataStore,
            logger: executionLogger);

        var workflowService = new OperatorWorkflowService(
            workspaceStore,
            importStore,
            configurationStore,
            importService,
            executionEngine,
            evidenceStore,
            adapterFactory: adapterType => adapterType switch
            {
                AdapterType.Web => new PlaywrightWebAdapter(),
#if NET8_0_WINDOWS
                AdapterType.Windows => new WindowsUia3Adapter(),
#endif
                _ => null
            });

        return new TcsWorkspaceContext(
            workspaceDirectory,
            dbPath,
            evidenceDir,
            logDir,
            workflowService,
            serilogLogger);
    }

    public void Dispose()
    {
        if (_serilogLogger is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
