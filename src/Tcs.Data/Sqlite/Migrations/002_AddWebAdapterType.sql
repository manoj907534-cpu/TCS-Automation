-- TCS Automation — SQLite Migration 002
-- Adds 'WEB' to adapter_type CHECK constraints on object_mappings, test_configurations, and test_runs.
-- Note: SqliteSchemaMigrator disables PRAGMA foreign_keys outside the transaction and runs
-- PRAGMA foreign_key_check before committing so existing databases migrate safely.

-- 1. object_mappings
CREATE TABLE object_mappings_new (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    atc_key             TEXT NOT NULL,
    logical_object_key  TEXT NOT NULL,
    adapter_type        TEXT NOT NULL
                             CHECK (adapter_type IN ('WINDOWS','EMBEDDED_LINUX_QT','WEB')),
    UNIQUE (project_id, atc_key, logical_object_key, adapter_type)
);

INSERT INTO object_mappings_new (id, project_id, atc_key, logical_object_key, adapter_type)
SELECT id, project_id, atc_key, logical_object_key, adapter_type
FROM object_mappings;

DROP TABLE object_mappings;
ALTER TABLE object_mappings_new RENAME TO object_mappings;

CREATE INDEX idx_object_mappings_project ON object_mappings(project_id);
CREATE INDEX idx_object_mappings_lookup  ON object_mappings(project_id, atc_key, adapter_type);

-- 2. test_configurations
CREATE TABLE test_configurations_new (
    id                      TEXT PRIMARY KEY,
    project_id              TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    name                    TEXT NOT NULL,
    description             TEXT,
    application_id          TEXT NOT NULL REFERENCES applications(id) ON DELETE RESTRICT,
    application_version_id  TEXT NOT NULL REFERENCES application_versions(id) ON DELETE RESTRICT,
    target_id               TEXT NOT NULL REFERENCES targets(id) ON DELETE RESTRICT,
    adapter_type            TEXT NOT NULL
                                 CHECK (adapter_type IN ('WINDOWS','EMBEDDED_LINUX_QT','WEB')),
    status                  TEXT NOT NULL DEFAULT 'ACTIVE'
                                 CHECK (status IN ('ACTIVE','RETIRED')),
    UNIQUE (project_id, name)
);

INSERT INTO test_configurations_new (
    id, project_id, name, description, application_id, application_version_id, target_id, adapter_type, status)
SELECT id, project_id, name, description, application_id, application_version_id, target_id, adapter_type, status
FROM test_configurations;

DROP TABLE test_configurations;
ALTER TABLE test_configurations_new RENAME TO test_configurations;

CREATE INDEX idx_test_configurations_project ON test_configurations(project_id);

-- 3. test_runs
CREATE TABLE test_runs_new (
    id                          TEXT PRIMARY KEY,
    project_id                  TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    parent_test_run_id          TEXT REFERENCES test_runs(id) ON DELETE RESTRICT,
    run_name                    TEXT NOT NULL,
    run_number                  INTEGER NOT NULL,
    status                      TEXT NOT NULL DEFAULT 'DRAFT'
                                     CHECK (status IN (
                                         'DRAFT','READY_FOR_VALIDATION','VALIDATION_FAILED',
                                         'READY','RUNNING','PAUSED',
                                         'COMPLETED','STOPPED','INTERRUPTED')),
    outcome                     TEXT
                                     CHECK (outcome IS NULL OR outcome IN (
                                         'PASS','FAIL','BLOCKED','PARTIAL','NOT_EVALUATED')),
    adapter_type                TEXT NOT NULL
                                     CHECK (adapter_type IN ('WINDOWS','EMBEDDED_LINUX_QT','WEB')),
    failure_continuation_policy TEXT NOT NULL DEFAULT 'STOP'
                                     CHECK (failure_continuation_policy IN ('CONTINUE','STOP')),
    created_by                  TEXT NOT NULL,
    started_at                  TEXT,
    completed_at                TEXT,
    pause_requested_at          TEXT,
    pause_effective_at          TEXT,
    archived_at                 TEXT,
    created_at                  TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    UNIQUE (project_id, run_number),
    CONSTRAINT outcome_set_iff_terminal CHECK (
        (status IN ('COMPLETED','STOPPED','INTERRUPTED') AND outcome IS NOT NULL)
        OR
        (status NOT IN ('COMPLETED','STOPPED','INTERRUPTED') AND outcome IS NULL)
    )
);

INSERT INTO test_runs_new (
    id, project_id, parent_test_run_id, run_name, run_number,
    status, outcome, adapter_type, failure_continuation_policy,
    created_by, started_at, completed_at,
    pause_requested_at, pause_effective_at, archived_at, created_at)
SELECT
    id, project_id, parent_test_run_id, run_name, run_number,
    status, outcome, adapter_type, failure_continuation_policy,
    created_by, started_at, completed_at,
    pause_requested_at, pause_effective_at, archived_at, created_at
FROM test_runs;

DROP TABLE test_runs;
ALTER TABLE test_runs_new RENAME TO test_runs;

CREATE INDEX idx_test_runs_project ON test_runs(project_id);
CREATE INDEX idx_test_runs_parent  ON test_runs(parent_test_run_id);
