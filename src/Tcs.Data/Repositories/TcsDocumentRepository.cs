using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using Tcs.Data.Models;

namespace Tcs.Data.Repositories;

public sealed class TcsDocumentRepository
{
    private const string DocumentColumns = """
        id AS Id,
        project_id AS ProjectId,
        document_code AS DocumentCode,
        name AS Name,
        description AS Description,
        status AS Status,
        created_by AS CreatedBy,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private const string RevisionColumns = """
        id AS Id,
        tcs_document_id AS TcsDocumentId,
        template_revision_id AS TemplateRevisionId,
        source_file_name AS SourceFileName,
        source_file_hash AS SourceFileHash,
        revision_number AS RevisionNumber,
        imported_by AS ImportedBy,
        imported_at AS ImportedAt,
        status AS Status
        """;

    private readonly IDbConnection _connection;
    private readonly IDbTransaction? _transaction;

    public TcsDocumentRepository(IDbConnection connection, IDbTransaction? transaction = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _transaction = transaction;
    }

    public void InsertDocument(TcsDocumentRecord document)
    {
        ArgumentNullException.ThrowIfNull(document);

        _connection.Execute(
            """
            INSERT INTO tcs_documents (id, project_id, document_code, name, description, status, created_by)
            VALUES (@Id, @ProjectId, @DocumentCode, @Name, @Description, @Status, @CreatedBy);
            """,
            document,
            _transaction);
    }

    public TcsDocumentRecord? GetDocumentById(string id) =>
        _connection.QuerySingleOrDefault<TcsDocumentRecord>(
            $"SELECT {DocumentColumns} FROM tcs_documents WHERE id = @Id;",
            new { Id = id },
            _transaction);

    public TcsDocumentRecord? GetDocumentByCode(string projectId, string documentCode) =>
        _connection.QuerySingleOrDefault<TcsDocumentRecord>(
            $"SELECT {DocumentColumns} FROM tcs_documents WHERE project_id = @ProjectId AND document_code = @DocumentCode;",
            new { ProjectId = projectId, DocumentCode = documentCode },
            _transaction);

    public IReadOnlyList<TcsDocumentRecord> ListDocumentsByProject(string projectId) =>
        _connection.Query<TcsDocumentRecord>(
            $"SELECT {DocumentColumns} FROM tcs_documents WHERE project_id = @ProjectId ORDER BY document_code;",
            new { ProjectId = projectId },
            _transaction).ToList();

    public bool UpdateDocumentStatus(string id, string status) =>
        _connection.Execute(
            """
            UPDATE tcs_documents
            SET status = @Status,
                updated_at = strftime('%Y-%m-%dT%H:%M:%fZ','now')
            WHERE id = @Id;
            """,
            new { Id = id, Status = status },
            _transaction) == 1;

    public void InsertRevision(TcsRevisionRecord revision)
    {
        ArgumentNullException.ThrowIfNull(revision);

        _connection.Execute(
            """
            INSERT INTO tcs_revisions (
                id, tcs_document_id, template_revision_id,
                source_file_name, source_file_hash, revision_number,
                imported_by, status)
            VALUES (
                @Id, @TcsDocumentId, @TemplateRevisionId,
                @SourceFileName, @SourceFileHash, @RevisionNumber,
                @ImportedBy, @Status);
            """,
            revision,
            _transaction);
    }

    public TcsRevisionRecord? GetRevisionById(string id) =>
        _connection.QuerySingleOrDefault<TcsRevisionRecord>(
            $"SELECT {RevisionColumns} FROM tcs_revisions WHERE id = @Id;",
            new { Id = id },
            _transaction);

    public TcsRevisionRecord? GetLatestRevision(string tcsDocumentId) =>
        _connection.QuerySingleOrDefault<TcsRevisionRecord>(
            $"""
            SELECT {RevisionColumns}
            FROM tcs_revisions
            WHERE tcs_document_id = @TcsDocumentId
            ORDER BY revision_number DESC
            LIMIT 1;
            """,
            new { TcsDocumentId = tcsDocumentId },
            _transaction);

    public IReadOnlyList<TcsRevisionRecord> ListRevisionsByDocument(string tcsDocumentId) =>
        _connection.Query<TcsRevisionRecord>(
            $"""
            SELECT {RevisionColumns}
            FROM tcs_revisions
            WHERE tcs_document_id = @TcsDocumentId
            ORDER BY revision_number ASC;
            """,
            new { TcsDocumentId = tcsDocumentId },
            _transaction).ToList();

    public int GetNextRevisionNumber(string tcsDocumentId) =>
        _connection.QuerySingle<int>(
            """
            SELECT COALESCE(MAX(revision_number), 0) + 1
            FROM tcs_revisions
            WHERE tcs_document_id = @TcsDocumentId;
            """,
            new { TcsDocumentId = tcsDocumentId },
            _transaction);
}
