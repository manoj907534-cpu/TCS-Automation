using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using ClosedXML.Excel;
using Tcs.Core.Import;

namespace Tcs.Infrastructure.Import;

/// <summary>
/// ClosedXML-backed `.xlsx` TCS workbook parser and structural validator (SRS FR-001 to FR-006).
/// </summary>
public sealed class ClosedXmlTcsWorkbookParser : ITcsWorkbookParser
{
    public TcsWorkbookParseResult Parse(string filePath, TcsTemplateDefinition template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return InvalidResult(
                string.Empty,
                string.Empty,
                "MISSING_FILE_PATH",
                "Workbook file path must not be empty.");
        }

        var fileName = Path.GetFileName(filePath);
        if (!File.Exists(filePath))
        {
            return InvalidResult(fileName, string.Empty, "FILE_NOT_FOUND", $"Workbook file '{fileName}' was not found.");
        }

        using var stream = File.OpenRead(filePath);
        return Parse(stream, fileName, template);
    }

    public TcsWorkbookParseResult Parse(Stream stream, string sourceFileName, TcsTemplateDefinition template)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(template);

        var fileName = string.IsNullOrWhiteSpace(sourceFileName) ? "workbook.xlsx" : Path.GetFileName(sourceFileName);
        var diagnostics = new List<ImportDiagnostic>();

        if (!string.Equals(Path.GetExtension(fileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new ImportDiagnostic(
                ImportDiagnosticSeverity.Error,
                "UNSUPPORTED_FORMAT",
                $"Only .xlsx workbooks are supported in V1 (received '{fileName}')."));
            return new TcsWorkbookParseResult(fileName, string.Empty, [], diagnostics);
        }

        if (string.IsNullOrWhiteSpace(template.SheetName) || template.HeaderRowNumber < 1)
        {
            diagnostics.Add(new ImportDiagnostic(
                ImportDiagnosticSeverity.Error,
                "INVALID_TEMPLATE",
                "Template must specify a non-empty sheet name and a header row number >= 1."));
            return new TcsWorkbookParseResult(fileName, string.Empty, [], diagnostics);
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var hashHex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        buffer.Position = 0;

        XLWorkbook workbook;
        try
        {
            workbook = new XLWorkbook(buffer);
        }
        catch (Exception ex)
        {
            diagnostics.Add(new ImportDiagnostic(
                ImportDiagnosticSeverity.Error,
                "INVALID_WORKBOOK",
                $"Unable to open '{fileName}' as a valid .xlsx workbook: {ex.Message}"));
            return new TcsWorkbookParseResult(fileName, hashHex, [], diagnostics);
        }

        using (workbook)
        {
            var worksheet = workbook.Worksheets.FirstOrDefault(
                ws => string.Equals(ws.Name.Trim(), template.SheetName.Trim(), StringComparison.OrdinalIgnoreCase));

            if (worksheet is null)
            {
                diagnostics.Add(new ImportDiagnostic(
                    ImportDiagnosticSeverity.Error,
                    "MISSING_WORKSHEET",
                    $"Required worksheet '{template.SheetName}' was not found in '{fileName}'.",
                    SheetName: template.SheetName));
                return new TcsWorkbookParseResult(fileName, hashHex, [], diagnostics);
            }

            var usedRange = worksheet.RangeUsed();
            if (usedRange is null)
            {
                diagnostics.Add(new ImportDiagnostic(
                    ImportDiagnosticSeverity.Error,
                    "EMPTY_WORKSHEET",
                    $"Worksheet '{template.SheetName}' contains no data.",
                    SheetName: template.SheetName));
                return new TcsWorkbookParseResult(fileName, hashHex, [], diagnostics);
            }

            var lastRow = usedRange.LastRow().RowNumber();
            var lastColumn = usedRange.LastColumn().ColumnNumber();
            if (template.HeaderRowNumber > lastRow)
            {
                diagnostics.Add(new ImportDiagnostic(
                    ImportDiagnosticSeverity.Error,
                    "MISSING_HEADER_ROW",
                    $"Header row {template.HeaderRowNumber} exceeds worksheet row count ({lastRow}).",
                    SheetName: template.SheetName,
                    RowNumber: template.HeaderRowNumber));
                return new TcsWorkbookParseResult(fileName, hashHex, [], diagnostics);
            }

            var headerToCol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var colToHeader = new Dictionary<int, string>();

            for (var col = 1; col <= lastColumn; col++)
            {
                var headerText = worksheet.Cell(template.HeaderRowNumber, col).GetFormattedString().Trim();
                if (string.IsNullOrEmpty(headerText))
                {
                    continue;
                }

                if (!headerToCol.TryAdd(headerText, col))
                {
                    diagnostics.Add(new ImportDiagnostic(
                        ImportDiagnosticSeverity.Warning,
                        "DUPLICATE_HEADER",
                        $"Duplicate column header '{headerText}' found in column {col}; keeping first occurrence.",
                        SheetName: template.SheetName,
                        RowNumber: template.HeaderRowNumber,
                        ColumnName: headerText));
                    continue;
                }

                colToHeader[col] = headerText;
            }

            // Map logical fields to physical column indexes and validate required columns exist.
            var fieldToCol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fieldToHeader = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (logicalField, expectedHeader) in template.ColumnMappings)
            {
                fieldToHeader[logicalField] = expectedHeader;
                if (headerToCol.TryGetValue(expectedHeader.Trim(), out var colIndex))
                {
                    fieldToCol[logicalField] = colIndex;
                }
            }

            var missingRequiredColumns = false;
            foreach (var requiredField in template.RequiredFields)
            {
                if (!fieldToCol.ContainsKey(requiredField))
                {
                    var expectedHeader = fieldToHeader.TryGetValue(requiredField, out var h) ? h : requiredField;
                    diagnostics.Add(new ImportDiagnostic(
                        ImportDiagnosticSeverity.Error,
                        "MISSING_COLUMN",
                        $"Mandatory column '{expectedHeader}' (field '{requiredField}') is missing.",
                        SheetName: template.SheetName,
                        RowNumber: template.HeaderRowNumber,
                        ColumnName: expectedHeader));
                    missingRequiredColumns = true;
                }
            }

            if (missingRequiredColumns)
            {
                return new TcsWorkbookParseResult(fileName, hashHex, [], diagnostics);
            }

            var rows = new List<ImportedTcsRow>();
            var seenKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (var rowNum = template.HeaderRowNumber + 1; rowNum <= lastRow; rowNum++)
            {
                var rawRow = new Dictionary<string, string>(StringComparer.Ordinal);
                var hasAnyValue = false;

                foreach (var (col, header) in colToHeader)
                {
                    var value = ReadCell(worksheet, rowNum, col);
                    if (value is not null)
                    {
                        hasAnyValue = true;
                        rawRow[header] = value;
                    }
                    else
                    {
                        rawRow[header] = string.Empty;
                    }
                }

                if (!hasAnyValue)
                {
                    continue;
                }

                var rowHasError = false;
                foreach (var requiredField in template.RequiredFields)
                {
                    var col = fieldToCol[requiredField];
                    if (ReadCell(worksheet, rowNum, col) is null)
                    {
                        var header = fieldToHeader.TryGetValue(requiredField, out var h) ? h : requiredField;
                        diagnostics.Add(new ImportDiagnostic(
                            ImportDiagnosticSeverity.Error,
                            "MISSING_REQUIRED_VALUE",
                            $"Row {rowNum} is missing mandatory value for '{header}'.",
                            SheetName: template.SheetName,
                            RowNumber: rowNum,
                            ColumnName: header));
                        rowHasError = true;
                    }
                }

                var tcsKey = ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.TcsKey) ?? string.Empty;
                var title = ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.Title) ?? string.Empty;

                if (!string.IsNullOrEmpty(tcsKey))
                {
                    if (seenKeys.TryGetValue(tcsKey, out var firstRow))
                    {
                        var keyHeader = fieldToHeader.TryGetValue(TcsTemplateFields.TcsKey, out var kh) ? kh : TcsTemplateFields.TcsKey;
                        diagnostics.Add(new ImportDiagnostic(
                            ImportDiagnosticSeverity.Error,
                            "DUPLICATE_TCS_KEY",
                            $"Duplicate TCS key '{tcsKey}' on row {rowNum} (first seen on row {firstRow}).",
                            SheetName: template.SheetName,
                            RowNumber: rowNum,
                            ColumnName: keyHeader));
                        rowHasError = true;
                    }
                    else
                    {
                        seenKeys[tcsKey] = rowNum;
                    }
                }

                if (rowHasError)
                {
                    continue;
                }

                rows.Add(new ImportedTcsRow(
                    SourceRowNumber: rowNum,
                    TcsKey: tcsKey,
                    RequirementRefs: ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.RequirementRefs),
                    Title: title,
                    Description: ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.Description),
                    Scenario: ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.Scenario),
                    Inputs: ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.Inputs),
                    ExpectedResult: ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.ExpectedResult),
                    ObservedResult: ReadMappedField(worksheet, rowNum, fieldToCol, TcsTemplateFields.ObservedResult),
                    RawRowJson: JsonSerializer.Serialize(rawRow)));
            }

            if (rows.Count == 0 && diagnostics.All(d => d.Severity != ImportDiagnosticSeverity.Error))
            {
                diagnostics.Add(new ImportDiagnostic(
                    ImportDiagnosticSeverity.Error,
                    "NO_DATA_ROWS",
                    $"Worksheet '{template.SheetName}' contains no importable TCS rows.",
                    SheetName: template.SheetName));
            }

            return new TcsWorkbookParseResult(fileName, hashHex, rows, diagnostics);
        }
    }

    private static string? ReadMappedField(
        IXLWorksheet worksheet,
        int rowNumber,
        IReadOnlyDictionary<string, int> fieldToCol,
        string fieldName) =>
        fieldToCol.TryGetValue(fieldName, out var col)
            ? ReadCell(worksheet, rowNumber, col)
            : null;

    private static string? ReadCell(IXLWorksheet worksheet, int rowNumber, int colNumber)
    {
        var text = worksheet.Cell(rowNumber, colNumber).GetFormattedString().Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static TcsWorkbookParseResult InvalidResult(
        string fileName,
        string hash,
        string code,
        string message) =>
        new(fileName, hash, [], [new ImportDiagnostic(ImportDiagnosticSeverity.Error, code, message)]);
}
