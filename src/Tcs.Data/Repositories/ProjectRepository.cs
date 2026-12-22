using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using Tcs.Data.Models;

namespace Tcs.Data.Repositories;

public sealed class ProjectRepository
{
    private const string SelectColumns = """
        id AS Id,
        project_code AS ProjectCode,
        name AS Name,
        description AS Description,
        status AS Status,
        created_by AS CreatedBy,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private readonly IDbConnection _connection;
    private readonly IDbTransaction? _transaction;

    public ProjectRepository(IDbConnection connection, IDbTransaction? transaction = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _transaction = transaction;
    }

    public void Insert(ProjectRecord project)
    {
        ArgumentNullException.ThrowIfNull(project);

        _connection.Execute(
            """
            INSERT INTO projects (id, project_code, name, description, status, created_by)
            VALUES (@Id, @ProjectCode, @Name, @Description, @Status, @CreatedBy);
            """,
            project,
            _transaction);
    }

    public ProjectRecord? GetById(string id) =>
        _connection.QuerySingleOrDefault<ProjectRecord>(
            $"SELECT {SelectColumns} FROM projects WHERE id = @Id;",
            new { Id = id },
            _transaction);

    public ProjectRecord? GetByCode(string projectCode) =>
        _connection.QuerySingleOrDefault<ProjectRecord>(
            $"SELECT {SelectColumns} FROM projects WHERE project_code = @ProjectCode;",
            new { ProjectCode = projectCode },
            _transaction);

    public IReadOnlyList<ProjectRecord> List() =>
        _connection.Query<ProjectRecord>(
            $"SELECT {SelectColumns} FROM projects ORDER BY project_code;",
            transaction: _transaction).ToList();

    public bool UpdateStatus(string id, string status) =>
        _connection.Execute(
            """
            UPDATE projects
            SET status = @Status,
                updated_at = strftime('%Y-%m-%dT%H:%M:%fZ','now')
            WHERE id = @Id;
            """,
            new { Id = id, Status = status },
            _transaction) == 1;
}
