using System;
using System.IO;
using Dapper;
using Microsoft.Data.Sqlite;
using Tcs.Data.Models;
using Tcs.Data.Repositories;
using Tcs.Data.Sqlite;
using Xunit;

namespace Tcs.Data.Tests;

public class SqliteRepositoryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteDatabase _db;

    public SqliteRepositoryTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tcs_repo_test_{Guid.NewGuid():N}.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
        _db = new SqliteDatabase(connStr);
        new SqliteSchemaMigrator(_db).Migrate();
    }

    [Fact]
    public void ProjectRepository_CrudAndStatusUpdateWork()
    {
        using var uow = new SqliteUnitOfWork(_db);
        var repo = new ProjectRepository(uow.Connection);

        repo.Insert(new ProjectRecord
        {
            Id = "proj-1",
            ProjectCode = "SM1",
            Name = "SM1 Verification",
            Description = "Initial project",
            CreatedBy = "tester"
        });

        var byId = repo.GetById("proj-1");
        var byCode = repo.GetByCode("SM1");
        Assert.NotNull(byId);
        Assert.NotNull(byCode);
        Assert.Equal("SM1 Verification", byId!.Name);
        Assert.Equal("ACTIVE", byId.Status);
        Assert.Equal(byId.Id, byCode!.Id);

        Assert.True(repo.UpdateStatus("proj-1", "ARCHIVED"));
        Assert.False(repo.UpdateStatus("missing", "ARCHIVED"));
        Assert.Equal("ARCHIVED", repo.GetById("proj-1")!.Status);

        var all = repo.List();
        Assert.Single(all);
    }

    [Fact]
    public void TcsDocumentRepository_ManagesIndependentPerDocumentRevisions()
    {
        using var uow = new SqliteUnitOfWork(_db);
        var projects = new ProjectRepository(uow.Connection);
        var docs = new TcsDocumentRepository(uow.Connection);

        projects.Insert(new ProjectRecord
        {
            Id = "proj-1",
            ProjectCode = "SM1",
            Name = "SM1 Verification",
            CreatedBy = "tester"
        });
        SeedTemplateRevision(uow, "tpl-1", "proj-1", "tpl-rev-1");

        docs.InsertDocument(new TcsDocumentRecord
        {
            Id = "doc-a",
            ProjectId = "proj-1",
            DocumentCode = "TCS-A",
            Name = "UI Suite",
            CreatedBy = "tester"
        });
        docs.InsertDocument(new TcsDocumentRecord
        {
            Id = "doc-b",
            ProjectId = "proj-1",
            DocumentCode = "TCS-B",
            Name = "Embedded Suite",
            CreatedBy = "tester"
        });

        Assert.Equal(1, docs.GetNextRevisionNumber("doc-a"));
        Assert.Equal(1, docs.GetNextRevisionNumber("doc-b"));
        Assert.Null(docs.GetLatestRevision("doc-a"));

        docs.InsertRevision(new TcsRevisionRecord
        {
            Id = "rev-a1",
            TcsDocumentId = "doc-a",
            TemplateRevisionId = "tpl-rev-1",
            SourceFileName = "a_v1.xlsx",
            SourceFileHash = "ha1",
            RevisionNumber = docs.GetNextRevisionNumber("doc-a"),
            ImportedBy = "tester"
        });
        docs.InsertRevision(new TcsRevisionRecord
        {
            Id = "rev-a2",
            TcsDocumentId = "doc-a",
            TemplateRevisionId = "tpl-rev-1",
            SourceFileName = "a_v2.xlsx",
            SourceFileHash = "ha2",
            RevisionNumber = docs.GetNextRevisionNumber("doc-a"),
            ImportedBy = "tester"
        });
        docs.InsertRevision(new TcsRevisionRecord
        {
            Id = "rev-b1",
            TcsDocumentId = "doc-b",
            TemplateRevisionId = "tpl-rev-1",
            SourceFileName = "b_v1.xlsx",
            SourceFileHash = "hb1",
            RevisionNumber = docs.GetNextRevisionNumber("doc-b"),
            ImportedBy = "tester"
        });

        Assert.Equal(3, docs.GetNextRevisionNumber("doc-a"));
        Assert.Equal(2, docs.GetNextRevisionNumber("doc-b"));
        Assert.Equal("rev-a2", docs.GetLatestRevision("doc-a")!.Id);
        Assert.Equal("rev-b1", docs.GetLatestRevision("doc-b")!.Id);
        Assert.Equal(2, docs.ListRevisionsByDocument("doc-a").Count);
        Assert.Single(docs.ListRevisionsByDocument("doc-b"));
        Assert.Equal(2, docs.ListDocumentsByProject("proj-1").Count);
        Assert.Equal("doc-b", docs.GetDocumentByCode("proj-1", "TCS-B")!.Id);

        Assert.True(docs.UpdateDocumentStatus("doc-b", "ARCHIVED"));
        Assert.Equal("ARCHIVED", docs.GetDocumentById("doc-b")!.Status);
    }

    [Fact]
    public void UnitOfWork_RollsBackOnDisposeWithoutCommit_AndPersistsOnCommit()
    {
        // Uncommitted transaction rolls back on Dispose
        using (var uow = new SqliteUnitOfWork(_db))
        {
            uow.BeginTransaction();
            new ProjectRepository(uow.Connection, uow.Transaction).Insert(new ProjectRecord
            {
                Id = "proj-rollback",
                ProjectCode = "RB",
                Name = "Should Rollback",
                CreatedBy = "tester"
            });
        }

        // Committed multi-repository transaction persists
        using (var uow = new SqliteUnitOfWork(_db))
        {
            uow.BeginTransaction();
            new ProjectRepository(uow.Connection, uow.Transaction).Insert(new ProjectRecord
            {
                Id = "proj-commit",
                ProjectCode = "CM",
                Name = "Should Commit",
                CreatedBy = "tester"
            });
            new TcsDocumentRepository(uow.Connection, uow.Transaction).InsertDocument(new TcsDocumentRecord
            {
                Id = "doc-commit",
                ProjectId = "proj-commit",
                DocumentCode = "TCS-CM",
                Name = "Committed TCS",
                CreatedBy = "tester"
            });
            uow.Commit();
        }

        using var verify = new SqliteUnitOfWork(_db);
        var projects = new ProjectRepository(verify.Connection);
        var docs = new TcsDocumentRepository(verify.Connection);
        Assert.Null(projects.GetById("proj-rollback"));
        Assert.NotNull(projects.GetById("proj-commit"));
        Assert.NotNull(docs.GetDocumentById("doc-commit"));
    }

    [Fact]
    public void TestRunRepository_SupportsAtomicCasTransitions_PreExecutionBlocked_AndPassFlow()
    {
        using var uow = new SqliteUnitOfWork(_db);
        uow.BeginTransaction();

        var projects = new ProjectRepository(uow.Connection, uow.Transaction);
        var docs = new TcsDocumentRepository(uow.Connection, uow.Transaction);
        var runs = new TestRunRepository(uow.Connection, uow.Transaction);

        projects.Insert(new ProjectRecord
        {
            Id = "proj-1",
            ProjectCode = "SM1",
            Name = "SM1 Verification",
            CreatedBy = "tester"
        });
        SeedTemplateRevision(uow, "tpl-1", "proj-1", "tpl-rev-1");
        docs.InsertDocument(new TcsDocumentRecord
        {
            Id = "doc-1",
            ProjectId = "proj-1",
            DocumentCode = "TCS-1",
            Name = "Main",
            CreatedBy = "tester"
        });
        docs.InsertRevision(new TcsRevisionRecord
        {
            Id = "tcs-rev-1",
            TcsDocumentId = "doc-1",
            TemplateRevisionId = "tpl-rev-1",
            SourceFileName = "main.xlsx",
            SourceFileHash = "h1",
            RevisionNumber = 1,
            ImportedBy = "tester"
        });
        uow.Connection.Execute("""
            INSERT INTO atc_revisions (id, tcs_revision_id, atc_key, revision_number, title, created_by)
            VALUES ('atc-1', 'tcs-rev-1', 'ATC-001', 1, 'Verify', 'tester');
            """, transaction: uow.Transaction);

        runs.InsertTestRun(new TestRunRecord
        {
            Id = "run-1",
            ProjectId = "proj-1",
            RunName = "Round-1",
            RunNumber = 1,
            Status = "DRAFT",
            AdapterType = "WINDOWS",
            FailureContinuationPolicy = "CONTINUE",
            CreatedBy = "tester"
        });

        // Atomic CAS succeeds for expected state, rejects stale state without overwriting
        Assert.True(runs.TryUpdateTestRunStatus("run-1", "DRAFT", "READY"));
        Assert.False(runs.TryUpdateTestRunStatus("run-1", "DRAFT", "RUNNING"));
        Assert.True(runs.TryUpdateTestRunStatus("run-1", "READY", "RUNNING", startedAt: "2026-12-22T06:15:00Z"));
        Assert.Equal("RUNNING", runs.GetTestRunById("run-1")!.Status);

        uow.Connection.Execute("""
            INSERT INTO test_run_atcs (id, test_run_id, atc_revision_id, sequence_no)
            VALUES ('tra-1', 'run-1', 'atc-1', 1);
            INSERT INTO test_run_datasets (id, test_run_atc_id, dataset_id, is_default_placeholder, dataset_snapshot, sequence_no)
            VALUES ('trd-1', 'tra-1', NULL, 1, NULL, 1);
            """, transaction: uow.Transaction);

        // Attempt 1: pre-execution BLOCKED via required 3-step sequence
        runs.InsertAttempt(new ExecutionAttemptRecord
        {
            Id = "att-1",
            TestRunDatasetId = "trd-1",
            AttemptNumber = 1,
            Status = "NOT_EXECUTED"
        });
        runs.InsertFailure(new FailureRecord
        {
            Id = "fail-1",
            AttemptId = "att-1",
            Category = "MAPPING_EXCEPTION",
            Message = "Object unresolved",
            ExternalDefectRef = "MANTIS-42",
            Resolved = true,
            ResolutionNotes = "Updated mapping in next attempt"
        });
        Assert.True(runs.TryUpdateAttemptStatus("att-1", "NOT_EXECUTED", "BLOCKED", completedAt: "2026-12-22T06:15:10Z"));

        var savedFailure = Assert.Single(runs.ListFailuresByAttempt("att-1"));
        Assert.Equal("MANTIS-42", savedFailure.ExternalDefectRef);
        Assert.True(savedFailure.Resolved);

        // Attempt 2: executed PASS flow
        runs.InsertAttempt(new ExecutionAttemptRecord
        {
            Id = "att-2",
            TestRunDatasetId = "trd-1",
            AttemptNumber = 2,
            Status = "NOT_EXECUTED"
        });
        Assert.True(runs.TryUpdateAttemptStatus("att-2", "NOT_EXECUTED", "EXECUTING", startedAt: "2026-12-22T06:16:00Z"));
        runs.InsertStepResult(new StepResultRecord
        {
            Id = "sr-1",
            AttemptId = "att-2",
            StepSequence = 1,
            ActionType = "VERIFY_TEXT",
            ResultState = "PASS",
            ExpectedResult = "OK",
            ActualResult = "OK"
        });
        Assert.True(runs.TryUpdateAttemptStatus("att-2", "EXECUTING", "PASS", completedAt: "2026-12-22T06:16:05Z"));
        Assert.False(runs.TryUpdateAttemptStatus("att-2", "EXECUTING", "FAIL"));

        Assert.True(runs.TryUpdateTestRunStatus("run-1", "RUNNING", "COMPLETED", outcome: "BLOCKED", completedAt: "2026-12-22T06:16:06Z"));
        uow.Commit();

        using var verify = new SqliteUnitOfWork(_db);
        var verifyRuns = new TestRunRepository(verify.Connection);
        Assert.Equal(2, verifyRuns.ListAttemptsByTestRun("run-1").Count);
        Assert.Single(verifyRuns.ListStepResultsByAttempt("att-2"));
        Assert.Single(verifyRuns.ListTestRunsByProject("proj-1"));
        Assert.Equal("COMPLETED", verifyRuns.GetTestRunById("run-1")!.Status);
        Assert.Equal("BLOCKED", verifyRuns.GetTestRunById("run-1")!.Outcome);
    }

    private static void SeedTemplateRevision(SqliteUnitOfWork uow, string templateId, string projectId, string templateRevisionId)
    {
        uow.Connection.Execute("""
            INSERT INTO tcs_templates (id, project_id, name)
            VALUES (@TemplateId, @ProjectId, 'Default Template');
            INSERT INTO tcs_template_revisions (id, template_id, revision_number, definition, created_by)
            VALUES (@TemplateRevisionId, @TemplateId, 1, '{}', 'tester');
            """,
            new { TemplateId = templateId, ProjectId = projectId, TemplateRevisionId = templateRevisionId },
            uow.Transaction);
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
            if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal");
            if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm");
        }
        catch { }
    }
}
