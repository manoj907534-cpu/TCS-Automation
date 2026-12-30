using System;
using System.IO;
using System.Linq;
using Dapper;
using Microsoft.Data.Sqlite;
using Tcs.Data.Sqlite;
using Xunit;

namespace Tcs.Data.Tests;

public class SqliteSchemaTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteDatabase _db;

    public SqliteSchemaTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tcs_schema_test_{Guid.NewGuid():N}.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
        _db = new SqliteDatabase(connStr);
    }

    [Fact]
    public void Migrate_CreatesAllExpectedTablesAndIsIdempotent()
    {
        var migrator = new SqliteSchemaMigrator(_db);

        var firstRun = migrator.Migrate();
        Assert.Equal(new[] { "001", "002" }, firstRun);

        var secondRun = migrator.Migrate();
        Assert.Empty(secondRun);

        using var conn = _db.OpenConnection();
        var tables = conn.Query<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';")
            .ToHashSet(StringComparer.Ordinal);

        string[] expectedTables =
        [
            "schema_migrations",
            "projects", "project_users",
            "tcs_templates", "tcs_template_revisions",
            "tcs_documents", "tcs_revisions", "tcs_items",
            "atc_revisions", "atc_steps", "atc_datasets",
            "applications", "application_versions",
            "modules", "module_versions",
            "targets",
            "object_mappings", "mapping_revisions",
            "test_configurations", "test_configuration_modules",
            "test_runs", "test_run_validations",
            "test_run_configuration_snapshots", "test_run_module_snapshots",
            "test_run_atcs", "test_run_datasets", "test_run_mapping_resolutions",
            "execution_attempts", "step_results", "failures", "evidence",
            "audit_events", "backup_records"
        ];

        foreach (var table in expectedTables)
        {
            Assert.Contains(table, tables);
        }

        var indexes = conn.Query<string>(
            "SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%';")
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("idx_tcs_documents_project", indexes);
        Assert.Contains("idx_tcs_revisions_document", indexes);
        Assert.Contains("idx_tcs_revisions_template", indexes);
        Assert.Contains("idx_tcs_items_tcs", indexes);
        Assert.Contains("idx_atc_steps_atc", indexes);
        Assert.Contains("uq_application_versions_identity", indexes);
        Assert.Contains("uq_module_versions_identity", indexes);
    }

    [Fact]
    public void TcsDocuments_AllowIndependentRevisionSequencesPerDocument()
    {
        new SqliteSchemaMigrator(_db).Migrate();
        using var conn = _db.OpenConnection();
        SeedProjectAndTemplate(conn);

        // Two distinct TCS documents in the same project
        conn.Execute("""
            INSERT INTO tcs_documents (id, project_id, document_code, name, created_by)
            VALUES ('doc-1', 'proj-1', 'TCS-UI', 'UI Test Cases', 'tester'),
                   ('doc-2', 'proj-1', 'TCS-HW', 'Hardware Test Cases', 'tester');
            """);

        // Each document independently holds revisions 1 and 2 using the same separate template revision
        conn.Execute("""
            INSERT INTO tcs_revisions (id, tcs_document_id, template_revision_id, source_file_name, source_file_hash, revision_number, imported_by)
            VALUES ('tcs-1-1', 'doc-1', 'tpl-rev-1', 'ui_v1.xlsx', 'h1', 1, 'tester'),
                   ('tcs-1-2', 'doc-1', 'tpl-rev-1', 'ui_v2.xlsx', 'h2', 2, 'tester'),
                   ('tcs-2-1', 'doc-2', 'tpl-rev-1', 'hw_v1.xlsx', 'h3', 1, 'tester'),
                   ('tcs-2-2', 'doc-2', 'tpl-rev-1', 'hw_v2.xlsx', 'h4', 2, 'tester');
            """);

        // Duplicate (tcs_document_id, revision_number) must fail
        var exRev = Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO tcs_revisions (id, tcs_document_id, template_revision_id, source_file_name, source_file_hash, revision_number, imported_by)
            VALUES ('tcs-1-dup', 'doc-1', 'tpl-rev-1', 'ui_dup.xlsx', 'h5', 1, 'tester');
            """));
        Assert.Equal(19, exRev.SqliteErrorCode);

        // Duplicate (project_id, document_code) must fail
        var exDoc = Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO tcs_documents (id, project_id, document_code, name, created_by)
            VALUES ('doc-dup', 'proj-1', 'TCS-UI', 'Duplicate UI', 'tester');
            """));
        Assert.Equal(19, exDoc.SqliteErrorCode);

        // ATC revision preserves traceability to the exact TCS revision and stores ordered steps
        conn.Execute("""
            INSERT INTO tcs_items (id, tcs_revision_id, source_row_number, tcs_key, title)
            VALUES ('item-1', 'tcs-1-2', 2, 'TC-001', 'Verify login');
            INSERT INTO atc_revisions (id, tcs_revision_id, source_tcs_item_id, atc_key, revision_number, title, created_by)
            VALUES ('atc-1', 'tcs-1-2', 'item-1', 'ATC-001', 1, 'Verify login', 'tester');
            INSERT INTO atc_steps (id, atc_revision_id, step_sequence, action_type, target_reference, expected_result, timeout_ms)
            VALUES ('step-1', 'atc-1', 1, 'VERIFY_TEXT', 'lbl_status', 'Ready', 5000);
            """);

        var linkedDocId = conn.QuerySingle<string>("""
            SELECT r.tcs_document_id
            FROM atc_revisions a
            JOIN tcs_revisions r ON r.id = a.tcs_revision_id
            WHERE a.id = 'atc-1';
            """);
        Assert.Equal("doc-1", linkedDocId);
    }

    [Fact]
    public void VersionIndexes_RejectDuplicateNullBuildNumbers()
    {
        new SqliteSchemaMigrator(_db).Migrate();
        using var conn = _db.OpenConnection();
        SeedProjectAndTemplate(conn);

        conn.Execute("INSERT INTO applications (id, project_id, name) VALUES ('app-1', 'proj-1', 'SM1');");
        conn.Execute("INSERT INTO application_versions (id, application_id, version, build_number) VALUES ('av-1', 'app-1', '1.0', NULL);");

        var appEx = Assert.Throws<SqliteException>(() =>
            conn.Execute("INSERT INTO application_versions (id, application_id, version, build_number) VALUES ('av-2', 'app-1', '1.0', NULL);"));
        Assert.Equal(19, appEx.SqliteErrorCode);

        conn.Execute("INSERT INTO modules (id, project_id, name, module_code, module_type) VALUES ('mod-1', 'proj-1', 'Card 1', 'C1', 'HARDWARE');");
        conn.Execute("INSERT INTO module_versions (id, module_id, version, build_number) VALUES ('mv-1', 'mod-1', '2.0', NULL);");

        var modEx = Assert.Throws<SqliteException>(() =>
            conn.Execute("INSERT INTO module_versions (id, module_id, version, build_number) VALUES ('mv-2', 'mod-1', '2.0', NULL);"));
        Assert.Equal(19, modEx.SqliteErrorCode);
    }

    [Fact]
    public void TestRunAndExecutionConstraints_EnforceStateAndTargetRules()
    {
        new SqliteSchemaMigrator(_db).Migrate();
        using var conn = _db.OpenConnection();
        SeedExecutionGraph(conn);

        // Non-terminal run cannot have an outcome
        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO test_runs (id, project_id, run_name, run_number, status, outcome, adapter_type, created_by)
            VALUES ('run-bad-1', 'proj-1', 'Bad1', 2, 'RUNNING', 'PASS', 'WINDOWS', 'tester');
            """));

        // Terminal run must have an outcome
        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO test_runs (id, project_id, run_name, run_number, status, outcome, adapter_type, created_by)
            VALUES ('run-bad-2', 'proj-1', 'Bad2', 3, 'COMPLETED', NULL, 'WINDOWS', 'tester');
            """));

        // dataset_or_placeholder check
        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO test_run_datasets (id, test_run_atc_id, dataset_id, is_default_placeholder, dataset_snapshot, sequence_no)
            VALUES ('trd-bad', 'tra-1', NULL, 0, NULL, 2);
            """));

        // mapping resolution uniqueness per (test_run_id, mapping_revision_id)
        conn.Execute("""
            INSERT INTO object_mappings (id, project_id, atc_key, logical_object_key, adapter_type)
            VALUES ('map-1', 'proj-1', 'ATC-001', 'btn_ok', 'WINDOWS');
            INSERT INTO mapping_revisions (id, mapping_id, revision_number, target_locator, identification_method, confidence_state)
            VALUES ('map-rev-1', 'map-1', 1, '{}', 'UIA3', 'CANDIDATE');
            INSERT INTO test_run_mapping_resolutions (id, test_run_id, mapping_id, mapping_revision_id, resolved_confidence, resolved_by)
            VALUES ('res-1', 'run-1', 'map-1', 'map-rev-1', 'MANUAL_CONFIRMED', 'tester');
            """);
        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO test_run_mapping_resolutions (id, test_run_id, mapping_id, mapping_revision_id, resolved_confidence, resolved_by)
            VALUES ('res-2', 'run-1', 'map-1', 'map-rev-1', 'REJECTED', 'tester');
            """));

        // failures must target exactly one of attempt_id / step_result_id
        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO failures (id, attempt_id, step_result_id, category, message)
            VALUES ('f-none', NULL, NULL, 'AUTOMATION_FAILURE', 'no target');
            """));
        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO step_results (id, attempt_id, step_sequence, action_type, result_state)
            VALUES ('sr-chk', 'att-1', 1, 'CLICK', 'FAIL');
            INSERT INTO failures (id, attempt_id, step_result_id, category, message)
            VALUES ('f-both', 'att-1', 'sr-chk', 'TEST_FAILURE', 'both targets');
            """));
    }

    [Fact]
    public void Trigger1_PassRequiresAtLeastOnePassStepAndNoNonPassStep()
    {
        new SqliteSchemaMigrator(_db).Migrate();
        using var conn = _db.OpenConnection();
        SeedExecutionGraph(conn);

        // Zero steps -> PASS rejected
        var zeroStepsEx = Assert.Throws<SqliteException>(() => conn.Execute("""
            UPDATE execution_attempts
            SET status = 'PASS', started_at = '2026-12-22T06:00:00Z'
            WHERE id = 'att-1';
            """));
        Assert.Contains("zero PASS Step Results", zeroStepsEx.Message);

        // Only NOT_EXECUTED step -> PASS rejected
        conn.Execute("""
            INSERT INTO step_results (id, attempt_id, step_sequence, action_type, result_state)
            VALUES ('sr-1', 'att-1', 1, 'VERIFY_TEXT', 'NOT_EXECUTED');
            """);
        Assert.Throws<SqliteException>(() => conn.Execute("""
            UPDATE execution_attempts
            SET status = 'PASS', started_at = '2026-12-22T06:00:00Z'
            WHERE id = 'att-1';
            """));

        // PASS step + FAIL step -> PASS rejected
        conn.Execute("UPDATE step_results SET result_state = 'PASS' WHERE id = 'sr-1';");
        conn.Execute("""
            INSERT INTO step_results (id, attempt_id, step_sequence, action_type, result_state)
            VALUES ('sr-2', 'att-1', 2, 'VERIFY_TEXT', 'FAIL');
            """);
        var mixedEx = Assert.Throws<SqliteException>(() => conn.Execute("""
            UPDATE execution_attempts
            SET status = 'PASS', started_at = '2026-12-22T06:00:00Z'
            WHERE id = 'att-1';
            """));
        Assert.Contains("FAIL/BLOCKED/STOPPED/INTERRUPTED", mixedEx.Message);

        // All executed steps PASS -> allowed
        conn.Execute("UPDATE step_results SET result_state = 'PASS' WHERE id = 'sr-2';");
        conn.Execute("""
            UPDATE execution_attempts
            SET status = 'PASS', started_at = '2026-12-22T06:00:00Z'
            WHERE id = 'att-1';
            """);
        Assert.Equal("PASS", conn.QuerySingle<string>("SELECT status FROM execution_attempts WHERE id = 'att-1';"));

        // Direct INSERT with PASS and zero steps -> rejected by INSERT trigger
        var insertEx = Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO execution_attempts (id, test_run_dataset_id, attempt_number, status, started_at)
            VALUES ('att-direct-pass', 'trd-1', 2, 'PASS', '2026-12-22T06:00:00Z');
            """));
        Assert.Contains("zero PASS Step Results", insertEx.Message);
    }

    [Fact]
    public void Trigger2_PreExecutionBlockedRequiresMappingExceptionAndZeroSteps()
    {
        new SqliteSchemaMigrator(_db).Migrate();
        using var conn = _db.OpenConnection();
        SeedExecutionGraph(conn);

        // No failure row -> rejected
        var noFailureEx = Assert.Throws<SqliteException>(() => conn.Execute("""
            UPDATE execution_attempts SET status = 'BLOCKED' WHERE id = 'att-1';
            """));
        Assert.Contains("MAPPING_EXCEPTION", noFailureEx.Message);

        // Insert MAPPING_EXCEPTION failure + a step -> rejected because step exists
        conn.Execute("""
            INSERT INTO failures (id, attempt_id, category, message)
            VALUES ('fail-map', 'att-1', 'MAPPING_EXCEPTION', 'Unresolved target');
            INSERT INTO step_results (id, attempt_id, step_sequence, action_type, result_state)
            VALUES ('sr-unexpected', 'att-1', 1, 'CLICK', 'NOT_EXECUTED');
            """);
        var withStepEx = Assert.Throws<SqliteException>(() => conn.Execute("""
            UPDATE execution_attempts SET status = 'BLOCKED' WHERE id = 'att-1';
            """));
        Assert.Contains("Step Results exist", withStepEx.Message);

        // Valid write sequence: remove step, keep MAPPING_EXCEPTION, zero steps, started_at NULL
        conn.Execute("DELETE FROM step_results WHERE id = 'sr-unexpected';");
        conn.Execute("UPDATE execution_attempts SET status = 'BLOCKED' WHERE id = 'att-1';");
        Assert.Equal("BLOCKED", conn.QuerySingle<string>("SELECT status FROM execution_attempts WHERE id = 'att-1';"));
    }

    [Fact]
    public void TransactionRollback_AndReopen_PreserveIntegrity()
    {
        new SqliteSchemaMigrator(_db).Migrate();

        using (var conn = _db.OpenConnection())
        {
            using var tx = conn.BeginTransaction();
            conn.Execute("""
                INSERT INTO projects (id, project_code, name, created_by)
                VALUES ('proj-rb', 'RB', 'Rollback Project', 'tester');
                """, transaction: tx);
            tx.Rollback();
        }

        // Reopen database fresh and confirm rolled-back row does not exist
        using (var conn = _db.OpenConnection())
        {
            var count = conn.QuerySingle<int>("SELECT COUNT(*) FROM projects WHERE id = 'proj-rb';");
            Assert.Equal(0, count);
        }
    }

    [Fact]
    public void Migration002_AllowsWebAdapterType_AndRejectsUnknownAdapterType()
    {
        new SqliteSchemaMigrator(_db).Migrate();
        using var conn = _db.OpenConnection();
        SeedProjectAndTemplate(conn);

        conn.Execute("""
            INSERT INTO applications (id, project_id, name) VALUES ('app-web', 'proj-1', 'WebApp');
            INSERT INTO application_versions (id, application_id, version) VALUES ('av-web', 'app-web', '1.0');
            INSERT INTO targets (id, project_id, name, target_type) VALUES ('tgt-web', 'proj-1', 'Browser', 'WEB_BROWSER');
            INSERT INTO object_mappings (id, project_id, atc_key, logical_object_key, adapter_type)
            VALUES ('map-web', 'proj-1', 'ATC-WEB', 'btn_login', 'WEB');
            INSERT INTO test_configurations (id, project_id, name, application_id, application_version_id, target_id, adapter_type)
            VALUES ('cfg-web', 'proj-1', 'Web Config', 'app-web', 'av-web', 'tgt-web', 'WEB');
            INSERT INTO test_runs (id, project_id, run_name, run_number, status, adapter_type, created_by)
            VALUES ('run-web', 'proj-1', 'Web Run', 1, 'DRAFT', 'WEB', 'tester');
            """);

        Assert.Equal("WEB", conn.QuerySingle<string>("SELECT adapter_type FROM object_mappings WHERE id = 'map-web';"));
        Assert.Equal("WEB", conn.QuerySingle<string>("SELECT adapter_type FROM test_configurations WHERE id = 'cfg-web';"));
        Assert.Equal("WEB", conn.QuerySingle<string>("SELECT adapter_type FROM test_runs WHERE id = 'run-web';"));

        Assert.Throws<SqliteException>(() => conn.Execute("""
            INSERT INTO test_runs (id, project_id, run_name, run_number, status, adapter_type, created_by)
            VALUES ('run-bad', 'proj-1', 'Bad Run', 2, 'DRAFT', 'UNKNOWN', 'tester');
            """));

        // Confirm foreign keys remain enforced after migration rebuild
        var fkEnabled = conn.QuerySingle<int>("PRAGMA foreign_keys;");
        Assert.Equal(1, fkEnabled);
    }

    private static void SeedProjectAndTemplate(System.Data.IDbConnection conn)
    {
        conn.Execute("""
            INSERT INTO projects (id, project_code, name, created_by)
            VALUES ('proj-1', 'SM1', 'SM1 Verification', 'tester');
            INSERT INTO tcs_templates (id, project_id, name)
            VALUES ('tpl-1', 'proj-1', 'Default Template');
            INSERT INTO tcs_template_revisions (id, template_id, revision_number, definition, created_by)
            VALUES ('tpl-rev-1', 'tpl-1', 1, '{}', 'tester');
            """);
    }

    private static void SeedExecutionGraph(System.Data.IDbConnection conn)
    {
        SeedProjectAndTemplate(conn);
        conn.Execute("""
            INSERT INTO tcs_documents (id, project_id, document_code, name, created_by)
            VALUES ('doc-1', 'proj-1', 'TCS-1', 'Main TCS', 'tester');
            INSERT INTO tcs_revisions (id, tcs_document_id, template_revision_id, source_file_name, source_file_hash, revision_number, imported_by)
            VALUES ('tcs-rev-1', 'doc-1', 'tpl-rev-1', 'main.xlsx', 'hash', 1, 'tester');
            INSERT INTO atc_revisions (id, tcs_revision_id, atc_key, revision_number, title, created_by)
            VALUES ('atc-1', 'tcs-rev-1', 'ATC-001', 1, 'Sample ATC', 'tester');
            INSERT INTO test_runs (id, project_id, run_name, run_number, status, adapter_type, created_by)
            VALUES ('run-1', 'proj-1', 'Round-1', 1, 'RUNNING', 'WINDOWS', 'tester');
            INSERT INTO test_run_atcs (id, test_run_id, atc_revision_id, sequence_no)
            VALUES ('tra-1', 'run-1', 'atc-1', 1);
            INSERT INTO test_run_datasets (id, test_run_atc_id, dataset_id, is_default_placeholder, dataset_snapshot, sequence_no)
            VALUES ('trd-1', 'tra-1', NULL, 1, NULL, 1);
            INSERT INTO execution_attempts (id, test_run_dataset_id, attempt_number, status)
            VALUES ('att-1', 'trd-1', 1, 'NOT_EXECUTED');
            """);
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
