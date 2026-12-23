using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Tcs.Core.Configuration;
using Tcs.Core.Diagnostics;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Core.Persistence;

namespace Tcs.Application.Import;

/// <summary>
/// Orchestrates `.xlsx` TCS validation/import, immutable per-document revision creation,
/// ATC/dataset traceability, and Test Run preparation from saved Test Configurations.
/// </summary>
public sealed class TcsImportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ITcsWorkbookParser _parser;
    private readonly ITcsImportStore _importStore;
    private readonly ITestConfigurationStore? _configurationStore;
    private readonly IExecutionLogger _logger;

    public TcsImportService(
        ITcsWorkbookParser parser,
        ITcsImportStore importStore,
        ITestConfigurationStore? configurationStore = null,
        IExecutionLogger? logger = null)
    {
        _parser = parser ?? throw new ArgumentNullException(nameof(parser));
        _importStore = importStore ?? throw new ArgumentNullException(nameof(importStore));
        _configurationStore = configurationStore;
        _logger = logger ?? NullExecutionLogger.Instance;
    }

    public TcsImportResult ImportWorkbook(
        string tcsDocumentId,
        string templateRevisionId,
        string filePath,
        string importedBy)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return FailResult("MISSING_FILE_PATH", "Workbook file path must not be empty.");
        }

        if (!File.Exists(filePath))
        {
            return FailResult("FILE_NOT_FOUND", $"Workbook file '{Path.GetFileName(filePath)}' was not found.");
        }

        using var stream = File.OpenRead(filePath);
        return ImportWorkbook(tcsDocumentId, templateRevisionId, stream, Path.GetFileName(filePath), importedBy);
    }

    public TcsImportResult ImportWorkbook(
        string tcsDocumentId,
        string templateRevisionId,
        Stream stream,
        string sourceFileName,
        string importedBy)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var document = _importStore.GetDocument(tcsDocumentId);
        if (document is null)
        {
            return FailResult("TCS_DOCUMENT_NOT_FOUND", $"TCS document '{tcsDocumentId}' was not found.");
        }

        var templateRevision = _importStore.GetTemplateRevision(templateRevisionId);
        if (templateRevision is null)
        {
            return FailResult("TEMPLATE_REVISION_NOT_FOUND", $"Template revision '{templateRevisionId}' was not found.");
        }

        TcsTemplateDefinition? template;
        try
        {
            template = JsonSerializer.Deserialize<TcsTemplateDefinition>(templateRevision.DefinitionJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            return FailResult("INVALID_TEMPLATE_DEFINITION", $"Template definition JSON is invalid: {ex.Message}");
        }

        if (template is null)
        {
            return FailResult("INVALID_TEMPLATE_DEFINITION", "Template definition JSON deserialized to null.");
        }

        var parsed = _parser.Parse(stream, sourceFileName, template);
        if (!parsed.IsValid)
        {
            SafeLog(LogEventLevel.Warning, "TCS workbook import rejected", new Dictionary<string, string?>
            {
                ["TcsDocumentId"] = tcsDocumentId,
                ["TemplateRevisionId"] = templateRevisionId,
                ["SourceFileName"] = parsed.SourceFileName,
                ["ErrorCount"] = parsed.Diagnostics.Count(d => d.Severity == ImportDiagnosticSeverity.Error).ToString()
            });

            return new TcsImportResult(false, null, 0, parsed.Diagnostics);
        }

        var revision = _importStore.SaveTcsRevisionWithItems(
            tcsDocumentId,
            templateRevisionId,
            parsed.SourceFileName,
            parsed.SourceFileHashSha256,
            importedBy,
            parsed.Rows);

        SafeLog(LogEventLevel.Information, "TCS workbook imported", new Dictionary<string, string?>
        {
            ["TcsDocumentId"] = tcsDocumentId,
            ["TcsRevisionId"] = revision.Id,
            ["RevisionNumber"] = revision.RevisionNumber.ToString(),
            ["RowCount"] = parsed.Rows.Count.ToString()
        });

        return new TcsImportResult(true, revision, parsed.Rows.Count, parsed.Diagnostics);
    }

    public TestRunPreparationData PrepareTestRunFromConfiguration(
        string testRunId,
        string testConfigurationId,
        string runName,
        int runNumber,
        FailureContinuationPolicy failureContinuationPolicy,
        string createdBy,
        IReadOnlyList<(string AtcRevisionId, IReadOnlyCollection<string>? SelectedDatasetIds)> atcSelections,
        string? environmentSnapshotJson = null,
        string? parentTestRunId = null)
    {
        if (_configurationStore is null)
        {
            throw new InvalidOperationException("ITestConfigurationStore is required to prepare a Test Run from a configuration.");
        }

        ArgumentNullException.ThrowIfNull(atcSelections);
        if (atcSelections.Count == 0)
        {
            throw new ArgumentException("At least one ATC revision must be selected for a Test Run.", nameof(atcSelections));
        }

        var config = _configurationStore.GetTestConfiguration(testConfigurationId)
            ?? throw new InvalidOperationException($"Test configuration '{testConfigurationId}' was not found.");

        var snapshot = _configurationStore.BuildConfigurationSnapshot(testConfigurationId, environmentSnapshotJson)
            ?? throw new InvalidOperationException($"Failed to build configuration snapshot for '{testConfigurationId}'.");

        var loadedAtcs = new List<ExecutionAtcSelection>(atcSelections.Count);
        for (var i = 0; i < atcSelections.Count; i++)
        {
            var (atcRevisionId, datasetIds) = atcSelections[i];
            var selection = _importStore.LoadAtcSelection(atcRevisionId, sequenceNo: i + 1, datasetIds)
                ?? throw new InvalidOperationException($"ATC revision '{atcRevisionId}' was not found.");
            loadedAtcs.Add(selection);
        }

        return new TestRunPreparationData(
            testRunId,
            config.ProjectId,
            runName,
            runNumber,
            config.AdapterType,
            failureContinuationPolicy,
            createdBy,
            snapshot,
            loadedAtcs,
            parentTestRunId);
    }

    private static TcsImportResult FailResult(string code, string message) =>
        new(false, null, 0, [new ImportDiagnostic(ImportDiagnosticSeverity.Error, code, message)]);

    private void SafeLog(
        LogEventLevel level,
        string message,
        IReadOnlyDictionary<string, string?> properties)
    {
        try
        {
            _logger.Log(level, message, properties);
        }
        catch
        {
            // Logging failures must never interrupt import workflows.
        }
    }
}
