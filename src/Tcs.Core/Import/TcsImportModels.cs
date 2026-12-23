using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tcs.Core.Domain;
using Tcs.Core.Persistence;

namespace Tcs.Core.Import;

public static class TcsTemplateFields
{
    public const string TcsKey = "TcsKey";
    public const string RequirementRefs = "RequirementRefs";
    public const string Title = "Title";
    public const string Description = "Description";
    public const string Scenario = "Scenario";
    public const string Inputs = "Inputs";
    public const string ExpectedResult = "ExpectedResult";
    public const string ObservedResult = "ObservedResult";
}

/// <summary>
/// Project-configured `.xlsx` TCS template definition stored as JSON in <c>tcs_template_revisions.definition</c>.
/// </summary>
public sealed record TcsTemplateDefinition(
    string SheetName,
    int HeaderRowNumber,
    IReadOnlyDictionary<string, string> ColumnMappings,
    IReadOnlyList<string> RequiredFields)
{
    public static TcsTemplateDefinition CreateDefault(string sheetName = "TCS") =>
        new(
            sheetName,
            HeaderRowNumber: 1,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [TcsTemplateFields.TcsKey] = "Test Case ID",
                [TcsTemplateFields.RequirementRefs] = "Requirement ID",
                [TcsTemplateFields.Title] = "Title",
                [TcsTemplateFields.Description] = "Description",
                [TcsTemplateFields.Scenario] = "Scenario",
                [TcsTemplateFields.Inputs] = "Inputs",
                [TcsTemplateFields.ExpectedResult] = "Expected Result",
                [TcsTemplateFields.ObservedResult] = "Observed Result"
            },
            [TcsTemplateFields.TcsKey, TcsTemplateFields.Title]);
}

public enum ImportDiagnosticSeverity
{
    Warning,
    Error
}

public sealed record ImportDiagnostic(
    ImportDiagnosticSeverity Severity,
    string Code,
    string Message,
    string? SheetName = null,
    int? RowNumber = null,
    string? ColumnName = null);

public sealed record ImportedTcsRow(
    int SourceRowNumber,
    string TcsKey,
    string? RequirementRefs,
    string Title,
    string? Description,
    string? Scenario,
    string? Inputs,
    string? ExpectedResult,
    string? ObservedResult,
    string RawRowJson);

public sealed record TcsWorkbookParseResult(
    string SourceFileName,
    string SourceFileHashSha256,
    IReadOnlyList<ImportedTcsRow> Rows,
    IReadOnlyList<ImportDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.All(d => d.Severity != ImportDiagnosticSeverity.Error);
}

public sealed record TcsImportResult(
    bool Succeeded,
    TcsRevision? CreatedRevision,
    int ImportedRowCount,
    IReadOnlyList<ImportDiagnostic> Diagnostics);

public sealed record TcsTemplateEntity(
    string Id,
    string ProjectId,
    string Name,
    RevisionStatus Status = RevisionStatus.Active);

public sealed record TcsTemplateRevisionEntity(
    string Id,
    string TemplateId,
    int RevisionNumber,
    string DefinitionJson,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? ChangeSummary = null);

public sealed record TcsItemEntity(
    string Id,
    string TcsRevisionId,
    int SourceRowNumber,
    string TcsKey,
    string? RequirementRefs,
    string Title,
    string? Description,
    string? Scenario,
    string? Inputs,
    string? ExpectedResult,
    string? ObservedResult,
    string? RawRowJson);

public sealed record AtcStepDefinition(
    string Id,
    int StepSequence,
    string ActionType,
    string? TargetReference,
    string? ParametersJson,
    string? ExpectedResult,
    int? TimeoutMs,
    string? Description = null);

public sealed record AtcDatasetDefinition(
    string Id,
    string DatasetKey,
    string Name,
    string ParametersJson,
    int RevisionNumber = 1,
    RevisionStatus Status = RevisionStatus.Active);

public sealed record AtcCreateRequest(
    string Id,
    string TcsRevisionId,
    string? SourceTcsItemId,
    string AtcKey,
    string Title,
    string CreatedBy,
    IReadOnlyList<AtcStepDefinition> Steps,
    IReadOnlyList<AtcDatasetDefinition> Datasets,
    string? Objective = null,
    string? Preconditions = null,
    string? ExpectedResult = null);

/// <summary>
/// Parses and validates `.xlsx` TCS workbooks against a configured template definition.
/// </summary>
public interface ITcsWorkbookParser
{
    TcsWorkbookParseResult Parse(string filePath, TcsTemplateDefinition template);

    TcsWorkbookParseResult Parse(Stream stream, string sourceFileName, TcsTemplateDefinition template);
}

/// <summary>
/// Technology-independent persistence port for TCS templates, documents, revisions, items, ATCs, and datasets.
/// </summary>
public interface ITcsImportStore
{
    void CreateTemplate(TcsTemplateEntity template);

    TcsTemplateRevisionEntity CreateTemplateRevision(
        string templateId,
        string definitionJson,
        string createdBy,
        string? changeSummary = null);

    TcsTemplateRevisionEntity? GetTemplateRevision(string templateRevisionId);

    TcsTemplateRevisionEntity? GetLatestTemplateRevision(string templateId);

    void CreateDocument(TcsDocument document);

    TcsDocument? GetDocument(string tcsDocumentId);

    IReadOnlyList<TcsDocument> ListDocumentsByProject(string projectId);

    TcsRevision SaveTcsRevisionWithItems(
        string tcsDocumentId,
        string templateRevisionId,
        string sourceFileName,
        string sourceFileHashSha256,
        string importedBy,
        IReadOnlyList<ImportedTcsRow> rows);

    IReadOnlyList<TcsRevision> ListRevisionsByDocument(string tcsDocumentId);

    IReadOnlyList<TcsItemEntity> ListItemsByRevision(string tcsRevisionId);

    AtcRevision CreateAtcRevision(AtcCreateRequest request);

    ExecutionAtcSelection? LoadAtcSelection(
        string atcRevisionId,
        int sequenceNo,
        IReadOnlyCollection<string>? selectedDatasetIds = null);
}
