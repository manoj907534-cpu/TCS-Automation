using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dapper;
using Tcs.Core.Domain;
using Tcs.Core.Import;
using Tcs.Core.Persistence;
using Tcs.Data.Models;
using Tcs.Data.Repositories;

namespace Tcs.Data.Sqlite;

/// <summary>
/// SQLite + Dapper implementation of <see cref="ITcsImportStore"/>.
/// Preserves independent per-document TCS revision sequences and keeps template revisions separate.
/// </summary>
public sealed class SqliteTcsImportStore : ITcsImportStore
{
    private readonly SqliteDatabase _database;

    public SqliteTcsImportStore(SqliteDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void CreateTemplate(TcsTemplateEntity template)
    {
        ArgumentNullException.ThrowIfNull(template);

        using var uow = new SqliteUnitOfWork(_database);
        uow.Connection.Execute(
            """
            INSERT INTO tcs_templates (id, project_id, name, status)
            VALUES (@Id, @ProjectId, @Name, @Status);
            """,
            new
            {
                template.Id,
                template.ProjectId,
                template.Name,
                Status = ToSql(template.Status)
            });
    }

    public TcsTemplateRevisionEntity CreateTemplateRevision(
        string templateId,
        string definitionJson,
        string createdBy,
        string? changeSummary = null)
    {
        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var nextRev = uow.Connection.QuerySingle<int>(
            """
            SELECT COALESCE(MAX(revision_number), 0) + 1
            FROM tcs_template_revisions
            WHERE template_id = @TemplateId;
            """,
            new { TemplateId = templateId },
            uow.Transaction);

        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        uow.Connection.Execute(
            """
            INSERT INTO tcs_template_revisions (
                id, template_id, revision_number, definition, created_by, created_at, change_summary)
            VALUES (
                @Id, @TemplateId, @RevisionNumber, @Definition, @CreatedBy, @CreatedAt, @ChangeSummary);
            """,
            new
            {
                Id = id,
                TemplateId = templateId,
                RevisionNumber = nextRev,
                Definition = definitionJson,
                CreatedBy = createdBy,
                CreatedAt = now.ToString("O"),
                ChangeSummary = changeSummary
            },
            uow.Transaction);

        uow.Commit();
        return new TcsTemplateRevisionEntity(id, templateId, nextRev, definitionJson, createdBy, now, changeSummary);
    }

    public TcsTemplateRevisionEntity? GetTemplateRevision(string templateRevisionId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var row = uow.Connection.QuerySingleOrDefault<TemplateRevisionRow>(
            """
            SELECT id AS Id,
                   template_id AS TemplateId,
                   revision_number AS RevisionNumber,
                   definition AS Definition,
                   created_by AS CreatedBy,
                   created_at AS CreatedAt,
                   change_summary AS ChangeSummary
            FROM tcs_template_revisions
            WHERE id = @Id;
            """,
            new { Id = templateRevisionId });

        return row is null ? null : MapTemplateRevision(row);
    }

    public TcsTemplateRevisionEntity? GetLatestTemplateRevision(string templateId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var row = uow.Connection.QuerySingleOrDefault<TemplateRevisionRow>(
            """
            SELECT id AS Id,
                   template_id AS TemplateId,
                   revision_number AS RevisionNumber,
                   definition AS Definition,
                   created_by AS CreatedBy,
                   created_at AS CreatedAt,
                   change_summary AS ChangeSummary
            FROM tcs_template_revisions
            WHERE template_id = @TemplateId
            ORDER BY revision_number DESC
            LIMIT 1;
            """,
            new { TemplateId = templateId });

        return row is null ? null : MapTemplateRevision(row);
    }

    public void CreateDocument(TcsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        using var uow = new SqliteUnitOfWork(_database);
        new TcsDocumentRepository(uow.Connection).InsertDocument(new TcsDocumentRecord
        {
            Id = document.Id,
            ProjectId = document.ProjectId,
            DocumentCode = document.DocumentCode,
            Name = document.Name,
            Description = document.Description,
            Status = ToSql(document.Status),
            CreatedBy = document.CreatedBy
        });
    }

    public TcsDocument? GetDocument(string tcsDocumentId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var record = new TcsDocumentRepository(uow.Connection).GetDocumentById(tcsDocumentId);
        return record is null ? null : MapDocument(record);
    }

    public IReadOnlyList<TcsDocument> ListDocumentsByProject(string projectId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        return new TcsDocumentRepository(uow.Connection)
            .ListDocumentsByProject(projectId)
            .Select(MapDocument)
            .ToList();
    }

    public TcsRevision SaveTcsRevisionWithItems(
        string tcsDocumentId,
        string templateRevisionId,
        string sourceFileName,
        string sourceFileHashSha256,
        string importedBy,
        IReadOnlyList<ImportedTcsRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var docRepo = new TcsDocumentRepository(uow.Connection, uow.Transaction);
        var nextRev = docRepo.GetNextRevisionNumber(tcsDocumentId);
        var revisionId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        docRepo.InsertRevision(new TcsRevisionRecord
        {
            Id = revisionId,
            TcsDocumentId = tcsDocumentId,
            TemplateRevisionId = templateRevisionId,
            SourceFileName = sourceFileName,
            SourceFileHash = sourceFileHashSha256,
            RevisionNumber = nextRev,
            ImportedBy = importedBy,
            Status = "ACTIVE"
        });

        foreach (var row in rows)
        {
            uow.Connection.Execute(
                """
                INSERT INTO tcs_items (
                    id, tcs_revision_id, source_row_number, tcs_key, requirement_refs,
                    title, description, scenario, inputs, expected_result, observed_result, raw_row_json)
                VALUES (
                    @Id, @TcsRevisionId, @SourceRowNumber, @TcsKey, @RequirementRefs,
                    @Title, @Description, @Scenario, @Inputs, @ExpectedResult, @ObservedResult, @RawRowJson);
                """,
                new
                {
                    Id = Guid.NewGuid().ToString("N"),
                    TcsRevisionId = revisionId,
                    row.SourceRowNumber,
                    row.TcsKey,
                    row.RequirementRefs,
                    row.Title,
                    row.Description,
                    row.Scenario,
                    row.Inputs,
                    row.ExpectedResult,
                    row.ObservedResult,
                    row.RawRowJson
                },
                uow.Transaction);
        }

        uow.Commit();

        return new TcsRevision(
            revisionId,
            tcsDocumentId,
            templateRevisionId,
            sourceFileName,
            sourceFileHashSha256,
            nextRev,
            importedBy,
            now,
            RevisionStatus.Active);
    }

    public IReadOnlyList<TcsRevision> ListRevisionsByDocument(string tcsDocumentId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        return new TcsDocumentRepository(uow.Connection)
            .ListRevisionsByDocument(tcsDocumentId)
            .Select(r => new TcsRevision(
                r.Id,
                r.TcsDocumentId,
                r.TemplateRevisionId,
                r.SourceFileName,
                r.SourceFileHash,
                r.RevisionNumber,
                r.ImportedBy,
                ParseTimestamp(r.ImportedAt),
                ParseRevisionStatus(r.Status)))
            .ToList();
    }

    public IReadOnlyList<TcsItemEntity> ListItemsByRevision(string tcsRevisionId)
    {
        using var uow = new SqliteUnitOfWork(_database);
        return uow.Connection.Query<TcsItemRow>(
            """
            SELECT id AS Id,
                   tcs_revision_id AS TcsRevisionId,
                   source_row_number AS SourceRowNumber,
                   tcs_key AS TcsKey,
                   requirement_refs AS RequirementRefs,
                   title AS Title,
                   description AS Description,
                   scenario AS Scenario,
                   inputs AS Inputs,
                   expected_result AS ExpectedResult,
                   observed_result AS ObservedResult,
                   raw_row_json AS RawRowJson
            FROM tcs_items
            WHERE tcs_revision_id = @TcsRevisionId
            ORDER BY source_row_number ASC;
            """,
            new { TcsRevisionId = tcsRevisionId })
            .Select(r => new TcsItemEntity(
                r.Id,
                r.TcsRevisionId,
                r.SourceRowNumber,
                r.TcsKey,
                r.RequirementRefs,
                r.Title,
                r.Description,
                r.Scenario,
                r.Inputs,
                r.ExpectedResult,
                r.ObservedResult,
                r.RawRowJson))
            .ToList();
    }

    public AtcRevision CreateAtcRevision(AtcCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var uow = new SqliteUnitOfWork(_database);
        uow.BeginTransaction();

        var nextRev = uow.Connection.QuerySingle<int>(
            """
            SELECT COALESCE(MAX(revision_number), 0) + 1
            FROM atc_revisions
            WHERE tcs_revision_id = @TcsRevisionId
              AND atc_key = @AtcKey;
            """,
            new { request.TcsRevisionId, request.AtcKey },
            uow.Transaction);

        var now = DateTimeOffset.UtcNow;
        uow.Connection.Execute(
            """
            INSERT INTO atc_revisions (
                id, tcs_revision_id, source_tcs_item_id, atc_key, revision_number,
                title, objective, preconditions, expected_result, status, created_by, created_at)
            VALUES (
                @Id, @TcsRevisionId, @SourceTcsItemId, @AtcKey, @RevisionNumber,
                @Title, @Objective, @Preconditions, @ExpectedResult, 'ACTIVE', @CreatedBy, @CreatedAt);
            """,
            new
            {
                request.Id,
                request.TcsRevisionId,
                request.SourceTcsItemId,
                request.AtcKey,
                RevisionNumber = nextRev,
                request.Title,
                request.Objective,
                request.Preconditions,
                request.ExpectedResult,
                request.CreatedBy,
                CreatedAt = now.ToString("O")
            },
            uow.Transaction);

        foreach (var step in request.Steps.OrderBy(s => s.StepSequence))
        {
            uow.Connection.Execute(
                """
                INSERT INTO atc_steps (
                    id, atc_revision_id, step_sequence, action_type, target_reference,
                    parameters, expected_result, timeout_ms, description)
                VALUES (
                    @Id, @AtcRevisionId, @StepSequence, @ActionType, @TargetReference,
                    @Parameters, @ExpectedResult, @TimeoutMs, @Description);
                """,
                new
                {
                    step.Id,
                    AtcRevisionId = request.Id,
                    step.StepSequence,
                    step.ActionType,
                    step.TargetReference,
                    Parameters = step.ParametersJson,
                    step.ExpectedResult,
                    step.TimeoutMs,
                    step.Description
                },
                uow.Transaction);
        }

        foreach (var dataset in request.Datasets)
        {
            uow.Connection.Execute(
                """
                INSERT INTO atc_datasets (
                    id, atc_revision_id, dataset_key, name, parameters, revision_number, status)
                VALUES (
                    @Id, @AtcRevisionId, @DatasetKey, @Name, @Parameters, @RevisionNumber, @Status);
                """,
                new
                {
                    dataset.Id,
                    AtcRevisionId = request.Id,
                    dataset.DatasetKey,
                    dataset.Name,
                    Parameters = dataset.ParametersJson,
                    dataset.RevisionNumber,
                    Status = ToSql(dataset.Status)
                },
                uow.Transaction);
        }

        uow.Commit();

        return new AtcRevision(
            request.Id,
            request.TcsRevisionId,
            request.AtcKey,
            nextRev,
            request.Title,
            request.CreatedBy,
            now,
            request.SourceTcsItemId,
            request.Objective,
            request.Preconditions,
            request.ExpectedResult,
            RevisionStatus.Active);
    }

    public ExecutionAtcSelection? LoadAtcSelection(
        string atcRevisionId,
        int sequenceNo,
        IReadOnlyCollection<string>? selectedDatasetIds = null)
    {
        using var uow = new SqliteUnitOfWork(_database);
        var atcRow = uow.Connection.QuerySingleOrDefault<AtcRow>(
            """
            SELECT id AS Id, atc_key AS AtcKey
            FROM atc_revisions
            WHERE id = @Id;
            """,
            new { Id = atcRevisionId });

        if (atcRow is null)
        {
            return null;
        }

        var stepRows = uow.Connection.Query<StepRow>(
            """
            SELECT step_sequence AS StepSequence,
                   action_type AS ActionType,
                   target_reference AS TargetReference,
                   parameters AS Parameters,
                   expected_result AS ExpectedResult,
                   timeout_ms AS TimeoutMs
            FROM atc_steps
            WHERE atc_revision_id = @AtcRevisionId
            ORDER BY step_sequence ASC;
            """,
            new { AtcRevisionId = atcRevisionId }).ToList();

        var datasetRows = uow.Connection.Query<DatasetRow>(
            """
            SELECT id AS Id, parameters AS Parameters
            FROM atc_datasets
            WHERE atc_revision_id = @AtcRevisionId
              AND status = 'ACTIVE'
            ORDER BY dataset_key ASC, revision_number DESC;
            """,
            new { AtcRevisionId = atcRevisionId }).ToList();

        if (selectedDatasetIds is not null)
        {
            var filter = selectedDatasetIds.ToHashSet(StringComparer.Ordinal);
            datasetRows = datasetRows.Where(d => filter.Contains(d.Id)).ToList();
        }

        var datasets = datasetRows
            .Select((d, idx) => new ExecutionDatasetSelection(
                d.Id,
                IsDefaultPlaceholder: false,
                DatasetSnapshotJson: d.Parameters,
                SequenceNo: idx + 1))
            .ToList();

        var steps = stepRows
            .Select(s => new ExecutionStepDefinition(
                s.StepSequence,
                s.ActionType,
                s.TargetReference,
                ParseParameters(s.Parameters),
                s.ExpectedResult,
                s.TimeoutMs))
            .ToList();

        return new ExecutionAtcSelection(atcRow.Id, atcRow.AtcKey, sequenceNo, datasets, steps);
    }

    private static IReadOnlyDictionary<string, string>? ParseParameters(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
    }

    private static TcsDocument MapDocument(TcsDocumentRecord r) =>
        new(
            r.Id,
            r.ProjectId,
            r.DocumentCode,
            r.Name,
            r.CreatedBy,
            r.Status == "ARCHIVED" ? TcsDocumentStatus.Archived : TcsDocumentStatus.Active,
            r.Description);

    private static TcsTemplateRevisionEntity MapTemplateRevision(TemplateRevisionRow row) =>
        new(
            row.Id,
            row.TemplateId,
            row.RevisionNumber,
            row.Definition,
            row.CreatedBy,
            ParseTimestamp(row.CreatedAt),
            row.ChangeSummary);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.UtcNow;

    private static RevisionStatus ParseRevisionStatus(string value) =>
        value == "RETIRED" ? RevisionStatus.Retired : RevisionStatus.Active;

    private static string ToSql(RevisionStatus status) =>
        status == RevisionStatus.Retired ? "RETIRED" : "ACTIVE";

    private static string ToSql(TcsDocumentStatus status) =>
        status == TcsDocumentStatus.Archived ? "ARCHIVED" : "ACTIVE";

    private sealed record TemplateRevisionRow
    {
        public string Id { get; init; } = string.Empty;
        public string TemplateId { get; init; } = string.Empty;
        public int RevisionNumber { get; init; }
        public string Definition { get; init; } = string.Empty;
        public string CreatedBy { get; init; } = string.Empty;
        public string CreatedAt { get; init; } = string.Empty;
        public string? ChangeSummary { get; init; }
    }

    private sealed record AtcRow
    {
        public string Id { get; init; } = string.Empty;
        public string AtcKey { get; init; } = string.Empty;
    }

    private sealed record StepRow
    {
        public int StepSequence { get; init; }
        public string ActionType { get; init; } = string.Empty;
        public string? TargetReference { get; init; }
        public string? Parameters { get; init; }
        public string? ExpectedResult { get; init; }
        public int? TimeoutMs { get; init; }
    }

    private sealed record DatasetRow
    {
        public string Id { get; init; } = string.Empty;
        public string Parameters { get; init; } = string.Empty;
    }

    private sealed record TcsItemRow
    {
        public string Id { get; init; } = string.Empty;
        public string TcsRevisionId { get; init; } = string.Empty;
        public int SourceRowNumber { get; init; }
        public string TcsKey { get; init; } = string.Empty;
        public string? RequirementRefs { get; init; }
        public string Title { get; init; } = string.Empty;
        public string? Description { get; init; }
        public string? Scenario { get; init; }
        public string? Inputs { get; init; }
        public string? ExpectedResult { get; init; }
        public string? ObservedResult { get; init; }
        public string? RawRowJson { get; init; }
    }
}
