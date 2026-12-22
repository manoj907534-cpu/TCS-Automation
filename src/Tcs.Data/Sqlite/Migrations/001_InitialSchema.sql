-- TCS Automation — SQLite Initial Schema (Migration 001)
-- Derived from docs/architecture/SQL_SCHEMA.md v0.1, Domain Model v0.3,
-- and Test Run State Machine v0.4.
-- Note: PRAGMA foreign_keys = ON must be enabled per connection (handled by SqliteDatabase.OpenConnection).

-- ============================================================================
-- 1. Project and Template Tables
-- ============================================================================

CREATE TABLE projects (
    id                  TEXT PRIMARY KEY,
    project_code        TEXT NOT NULL UNIQUE,
    name                TEXT NOT NULL,
    description         TEXT,
    status              TEXT NOT NULL DEFAULT 'ACTIVE'
                             CHECK (status IN ('ACTIVE','ARCHIVED')),
    created_by          TEXT NOT NULL,
    created_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    updated_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
);

CREATE TABLE project_users (
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    user_identity       TEXT NOT NULL,
    role                TEXT NOT NULL,
    added_at            TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    PRIMARY KEY (project_id, user_identity)
);

CREATE TABLE tcs_templates (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    name                TEXT NOT NULL,
    status              TEXT NOT NULL DEFAULT 'ACTIVE'
                             CHECK (status IN ('ACTIVE','RETIRED'))
);

CREATE TABLE tcs_template_revisions (
    id                  TEXT PRIMARY KEY,
    template_id         TEXT NOT NULL REFERENCES tcs_templates(id) ON DELETE RESTRICT,
    revision_number     INTEGER NOT NULL,
    definition          TEXT NOT NULL,
    created_by          TEXT NOT NULL,
    created_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    change_summary      TEXT,
    UNIQUE (template_id, revision_number)
);

-- ============================================================================
-- 2. TCS / ATC / Dataset Lineage
-- ============================================================================

CREATE TABLE tcs_documents (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    document_code       TEXT NOT NULL,
    name                TEXT NOT NULL,
    description         TEXT,
    status              TEXT NOT NULL DEFAULT 'ACTIVE'
                             CHECK (status IN ('ACTIVE','ARCHIVED')),
    created_by          TEXT NOT NULL,
    created_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    updated_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    UNIQUE (project_id, document_code)
);

CREATE TABLE tcs_revisions (
    id                    TEXT PRIMARY KEY,
    tcs_document_id       TEXT NOT NULL REFERENCES tcs_documents(id) ON DELETE RESTRICT,
    template_revision_id  TEXT NOT NULL REFERENCES tcs_template_revisions(id) ON DELETE RESTRICT,
    source_file_name      TEXT NOT NULL,
    source_file_hash      TEXT NOT NULL,
    revision_number       INTEGER NOT NULL,
    imported_by           TEXT NOT NULL,
    imported_at           TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    status                TEXT NOT NULL DEFAULT 'ACTIVE'
                               CHECK (status IN ('ACTIVE','RETIRED')),
    UNIQUE (tcs_document_id, revision_number)
);

CREATE TABLE tcs_items (
    id                  TEXT PRIMARY KEY,
    tcs_revision_id     TEXT NOT NULL REFERENCES tcs_revisions(id) ON DELETE RESTRICT,
    source_row_number   INTEGER NOT NULL,
    tcs_key             TEXT NOT NULL,
    requirement_refs    TEXT,
    title               TEXT NOT NULL,
    description         TEXT,
    scenario            TEXT,
    inputs              TEXT,
    expected_result     TEXT,
    observed_result     TEXT,
    raw_row_json        TEXT,
    UNIQUE (tcs_revision_id, tcs_key)
);

CREATE TABLE atc_revisions (
    id                  TEXT PRIMARY KEY,
    tcs_revision_id     TEXT NOT NULL REFERENCES tcs_revisions(id) ON DELETE RESTRICT,
    source_tcs_item_id  TEXT REFERENCES tcs_items(id) ON DELETE RESTRICT,
    atc_key             TEXT NOT NULL,
    revision_number     INTEGER NOT NULL,
    title               TEXT NOT NULL,
    objective           TEXT,
    preconditions       TEXT,
    expected_result     TEXT,
    status              TEXT NOT NULL DEFAULT 'ACTIVE'
                             CHECK (status IN ('ACTIVE','RETIRED')),
    created_by          TEXT NOT NULL,
    created_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    UNIQUE (tcs_revision_id, atc_key, revision_number)
);

CREATE TABLE atc_steps (
    id                  TEXT PRIMARY KEY,
    atc_revision_id     TEXT NOT NULL REFERENCES atc_revisions(id) ON DELETE RESTRICT,
    step_sequence       INTEGER NOT NULL,
    action_type         TEXT NOT NULL,
    target_reference    TEXT,
    parameters          TEXT,
    expected_result     TEXT,
    timeout_ms          INTEGER CHECK (timeout_ms IS NULL OR timeout_ms > 0),
    description         TEXT,
    UNIQUE (atc_revision_id, step_sequence)
);

CREATE TABLE atc_datasets (
    id                  TEXT PRIMARY KEY,
    atc_revision_id     TEXT NOT NULL REFERENCES atc_revisions(id) ON DELETE RESTRICT,
    dataset_key         TEXT NOT NULL,
    name                TEXT NOT NULL,
    parameters          TEXT NOT NULL,
    revision_number     INTEGER NOT NULL,
    status              TEXT NOT NULL DEFAULT 'ACTIVE'
                             CHECK (status IN ('ACTIVE','RETIRED')),
    UNIQUE (atc_revision_id, dataset_key, revision_number)
);

-- ============================================================================
-- 3. Application, Module, Target
-- ============================================================================

CREATE TABLE applications (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    name                TEXT NOT NULL,
    executable_name     TEXT,
    description         TEXT,
    UNIQUE (project_id, name)
);

CREATE TABLE application_versions (
    id                  TEXT PRIMARY KEY,
    application_id      TEXT NOT NULL REFERENCES applications(id) ON DELETE RESTRICT,
    version             TEXT NOT NULL,
    build_number        TEXT,
    artifact_hash       TEXT,
    notes               TEXT
);

CREATE UNIQUE INDEX uq_application_versions_identity
    ON application_versions (application_id, version, COALESCE(build_number, ''));

CREATE TABLE modules (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    parent_module_id    TEXT REFERENCES modules(id) ON DELETE RESTRICT,
    name                TEXT NOT NULL,
    module_code         TEXT NOT NULL,
    module_type         TEXT NOT NULL
                             CHECK (module_type IN ('HARDWARE','FIRMWARE','SOFTWARE')),
    UNIQUE (project_id, module_code)
);

CREATE TABLE module_versions (
    id                  TEXT PRIMARY KEY,
    module_id           TEXT NOT NULL REFERENCES modules(id) ON DELETE RESTRICT,
    version             TEXT NOT NULL,
    build_number        TEXT,
    artifact_hash       TEXT,
    notes               TEXT
);

CREATE UNIQUE INDEX uq_module_versions_identity
    ON module_versions (module_id, version, COALESCE(build_number, ''));

CREATE TABLE targets (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    name                TEXT NOT NULL,
    target_type         TEXT NOT NULL,
    host_identifier     TEXT,
    network_identifier  TEXT,
    notes               TEXT
);

-- ============================================================================
-- 4. Object Mapping
-- ============================================================================

CREATE TABLE object_mappings (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    atc_key             TEXT NOT NULL,
    logical_object_key  TEXT NOT NULL,
    adapter_type        TEXT NOT NULL
                             CHECK (adapter_type IN ('WINDOWS','EMBEDDED_LINUX_QT')),
    UNIQUE (project_id, atc_key, logical_object_key, adapter_type)
);

CREATE TABLE mapping_revisions (
    id                      TEXT PRIMARY KEY,
    mapping_id              TEXT NOT NULL REFERENCES object_mappings(id) ON DELETE RESTRICT,
    revision_number         INTEGER NOT NULL,
    target_locator          TEXT NOT NULL,
    identification_method   TEXT NOT NULL,
    confidence_state        TEXT NOT NULL
                                 CHECK (confidence_state IN
                                     ('STRONG','CANDIDATE','UNRESOLVED','MANUAL_CONFIRMED')),
    application_version_id  TEXT REFERENCES application_versions(id) ON DELETE RESTRICT,
    validation_notes        TEXT,
    validated_by            TEXT,
    validated_at            TEXT,
    UNIQUE (mapping_id, revision_number)
);

-- ============================================================================
-- 5. Test Configuration
-- ============================================================================

CREATE TABLE test_configurations (
    id                      TEXT PRIMARY KEY,
    project_id              TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    name                    TEXT NOT NULL,
    description             TEXT,
    application_id          TEXT NOT NULL REFERENCES applications(id) ON DELETE RESTRICT,
    application_version_id  TEXT NOT NULL REFERENCES application_versions(id) ON DELETE RESTRICT,
    target_id               TEXT NOT NULL REFERENCES targets(id) ON DELETE RESTRICT,
    adapter_type            TEXT NOT NULL
                                 CHECK (adapter_type IN ('WINDOWS','EMBEDDED_LINUX_QT')),
    status                  TEXT NOT NULL DEFAULT 'ACTIVE'
                                 CHECK (status IN ('ACTIVE','RETIRED')),
    UNIQUE (project_id, name)
);

CREATE TABLE test_configuration_modules (
    test_configuration_id   TEXT NOT NULL REFERENCES test_configurations(id) ON DELETE RESTRICT,
    module_id               TEXT NOT NULL REFERENCES modules(id) ON DELETE RESTRICT,
    module_version_id       TEXT NOT NULL REFERENCES module_versions(id) ON DELETE RESTRICT,
    role                    TEXT,
    PRIMARY KEY (test_configuration_id, module_id)
);

-- ============================================================================
-- 6. Test Run — Lifecycle, Lineage, Outcome
-- ============================================================================

CREATE TABLE test_runs (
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
                                     CHECK (adapter_type IN ('WINDOWS','EMBEDDED_LINUX_QT')),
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

CREATE TABLE test_run_validations (
    id                  TEXT PRIMARY KEY,
    test_run_id         TEXT NOT NULL REFERENCES test_runs(id) ON DELETE RESTRICT,
    validated_at        TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    validator_version   TEXT NOT NULL,
    result              TEXT NOT NULL CHECK (result IN ('PASSED','FAILED')),
    findings            TEXT NOT NULL,
    superseded          INTEGER NOT NULL DEFAULT 0 CHECK (superseded IN (0, 1))
);

CREATE TABLE test_run_configuration_snapshots (
    id                            TEXT PRIMARY KEY,
    test_run_id                   TEXT NOT NULL REFERENCES test_runs(id) ON DELETE RESTRICT UNIQUE,
    source_test_configuration_id  TEXT REFERENCES test_configurations(id) ON DELETE RESTRICT,
    source_application_version_id TEXT REFERENCES application_versions(id) ON DELETE RESTRICT,
    source_target_id              TEXT REFERENCES targets(id) ON DELETE RESTRICT,
    application_name              TEXT NOT NULL,
    application_version           TEXT NOT NULL,
    target_snapshot               TEXT NOT NULL,
    adapter_type                  TEXT NOT NULL,
    adapter_version               TEXT,
    environment_snapshot          TEXT,
    created_at                    TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
);

CREATE TABLE test_run_module_snapshots (
    id                  TEXT PRIMARY KEY,
    snapshot_id         TEXT NOT NULL REFERENCES test_run_configuration_snapshots(id) ON DELETE RESTRICT,
    module_id           TEXT REFERENCES modules(id) ON DELETE RESTRICT,
    module_name         TEXT NOT NULL,
    module_version      TEXT NOT NULL,
    role                TEXT
);

-- ============================================================================
-- 7. Test Run Selection — ATCs, Datasets, Mapping Resolutions
-- ============================================================================

CREATE TABLE test_run_atcs (
    id                  TEXT PRIMARY KEY,
    test_run_id         TEXT NOT NULL REFERENCES test_runs(id) ON DELETE RESTRICT,
    atc_revision_id     TEXT NOT NULL REFERENCES atc_revisions(id) ON DELETE RESTRICT,
    sequence_no         INTEGER NOT NULL,
    selection_status    TEXT NOT NULL DEFAULT 'SELECTED'
                             CHECK (selection_status IN ('SELECTED','DESELECTED')),
    UNIQUE (test_run_id, sequence_no)
);

CREATE TABLE test_run_datasets (
    id                      TEXT PRIMARY KEY,
    test_run_atc_id         TEXT NOT NULL REFERENCES test_run_atcs(id) ON DELETE RESTRICT,
    dataset_id              TEXT REFERENCES atc_datasets(id) ON DELETE RESTRICT,
    is_default_placeholder  INTEGER NOT NULL DEFAULT 0 CHECK (is_default_placeholder IN (0, 1)),
    dataset_snapshot        TEXT,
    dataset_snapshot_hash   TEXT,
    sequence_no             INTEGER NOT NULL,
    selection_status        TEXT NOT NULL DEFAULT 'SELECTED'
                                 CHECK (selection_status IN ('SELECTED','DESELECTED')),
    UNIQUE (test_run_atc_id, sequence_no),
    CONSTRAINT dataset_or_placeholder CHECK (
        (is_default_placeholder = 0 AND dataset_id IS NOT NULL AND dataset_snapshot IS NOT NULL)
        OR
        (is_default_placeholder = 1 AND dataset_id IS NULL AND dataset_snapshot IS NULL)
    )
);

CREATE TABLE test_run_mapping_resolutions (
    id                  TEXT PRIMARY KEY,
    test_run_id         TEXT NOT NULL REFERENCES test_runs(id) ON DELETE RESTRICT,
    mapping_id          TEXT NOT NULL REFERENCES object_mappings(id) ON DELETE RESTRICT,
    mapping_revision_id TEXT NOT NULL REFERENCES mapping_revisions(id) ON DELETE RESTRICT,
    resolved_confidence TEXT NOT NULL
                             CHECK (resolved_confidence IN ('MANUAL_CONFIRMED','REJECTED')),
    resolved_by         TEXT NOT NULL,
    resolved_at         TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    resolution_reason   TEXT,
    UNIQUE (test_run_id, mapping_revision_id)
);

-- ============================================================================
-- 8. Execution — Attempts, Steps, Failures, Evidence
-- ============================================================================

CREATE TABLE execution_attempts (
    id                  TEXT PRIMARY KEY,
    test_run_dataset_id TEXT NOT NULL REFERENCES test_run_datasets(id) ON DELETE RESTRICT,
    attempt_number      INTEGER NOT NULL,
    status              TEXT NOT NULL DEFAULT 'NOT_EXECUTED'
                             CHECK (status IN (
                                 'NOT_EXECUTED','EXECUTING','PASS','FAIL',
                                 'BLOCKED','STOPPED','INTERRUPTED')),
    started_at          TEXT,
    completed_at        TEXT,
    executed_by         TEXT,
    execution_mode      TEXT
                             CHECK (execution_mode IS NULL OR execution_mode IN ('AUTOMATIC','MANUAL')),
    failure_summary     TEXT,
    UNIQUE (test_run_dataset_id, attempt_number),
    CONSTRAINT started_at_required_unless_pre_execution_blocked CHECK (
        started_at IS NOT NULL
        OR status IN ('NOT_EXECUTED', 'BLOCKED')
    ),
    CONSTRAINT pass_requires_execution CHECK (
        status != 'PASS' OR started_at IS NOT NULL
    )
);

CREATE TABLE step_results (
    id                  TEXT PRIMARY KEY,
    attempt_id          TEXT NOT NULL REFERENCES execution_attempts(id) ON DELETE RESTRICT,
    step_sequence       INTEGER NOT NULL,
    action_type         TEXT NOT NULL,
    target_reference    TEXT,
    mapping_revision_id TEXT REFERENCES mapping_revisions(id) ON DELETE RESTRICT,
    resolved_confidence TEXT
                             CHECK (resolved_confidence IS NULL OR resolved_confidence IN
                                 ('STRONG','MANUAL_CONFIRMED')),
    expected_result     TEXT,
    actual_result       TEXT,
    result_state        TEXT NOT NULL DEFAULT 'NOT_EXECUTED'
                             CHECK (result_state IN (
                                 'NOT_EXECUTED','PASS','FAIL','BLOCKED','STOPPED','INTERRUPTED')),
    started_at          TEXT,
    completed_at        TEXT,
    error_code          TEXT,
    error_message       TEXT,
    UNIQUE (attempt_id, step_sequence)
);

CREATE TABLE failures (
    id                  TEXT PRIMARY KEY,
    attempt_id          TEXT REFERENCES execution_attempts(id) ON DELETE RESTRICT,
    step_result_id      TEXT REFERENCES step_results(id) ON DELETE RESTRICT,
    category            TEXT NOT NULL
                             CHECK (category IN (
                                 'TEST_FAILURE','AUTOMATION_FAILURE','MAPPING_EXCEPTION',
                                 'COMMUNICATION_FAILURE','CONFIGURATION_FAILURE','ENVIRONMENT_FAILURE')),
    code                TEXT,
    message             TEXT NOT NULL,
    technical_details   TEXT,
    external_defect_ref TEXT,
    resolved            INTEGER NOT NULL DEFAULT 0 CHECK (resolved IN (0, 1)),
    resolution_notes    TEXT,
    CONSTRAINT exactly_one_failure_target CHECK (
        (attempt_id IS NOT NULL AND step_result_id IS NULL)
        OR
        (attempt_id IS NULL AND step_result_id IS NOT NULL)
    )
);

CREATE TABLE evidence (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    test_run_id         TEXT NOT NULL REFERENCES test_runs(id) ON DELETE RESTRICT,
    attempt_id          TEXT NOT NULL REFERENCES execution_attempts(id) ON DELETE RESTRICT,
    step_result_id      TEXT REFERENCES step_results(id) ON DELETE RESTRICT,
    evidence_type       TEXT NOT NULL CHECK (evidence_type IN ('SCREENSHOT','ATTACHMENT')),
    file_path           TEXT NOT NULL,
    file_hash           TEXT NOT NULL,
    captured_at         TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    description         TEXT
);

-- ============================================================================
-- 9. Triggers (State Machine Invariants I-10 and Pre-Execution BLOCKED)
-- ============================================================================

CREATE TRIGGER trg_pass_requires_step_insert
BEFORE INSERT ON execution_attempts
WHEN NEW.status = 'PASS'
BEGIN
    SELECT RAISE(ABORT, 'execution_attempts cannot be PASS with zero PASS Step Results (State Machine I-10)')
    WHERE NOT EXISTS (
        SELECT 1 FROM step_results
        WHERE attempt_id = NEW.id
          AND result_state = 'PASS'
    );
    SELECT RAISE(ABORT, 'execution_attempts cannot be PASS while any Step Result is FAIL/BLOCKED/STOPPED/INTERRUPTED (State Machine I-10)')
    WHERE EXISTS (
        SELECT 1 FROM step_results
        WHERE attempt_id = NEW.id
          AND result_state IN ('FAIL','BLOCKED','STOPPED','INTERRUPTED')
    );
END;

CREATE TRIGGER trg_pass_requires_step_update
BEFORE UPDATE ON execution_attempts
WHEN NEW.status = 'PASS'
BEGIN
    SELECT RAISE(ABORT, 'execution_attempts cannot be PASS with zero PASS Step Results (State Machine I-10)')
    WHERE NOT EXISTS (
        SELECT 1 FROM step_results
        WHERE attempt_id = NEW.id
          AND result_state = 'PASS'
    );
    SELECT RAISE(ABORT, 'execution_attempts cannot be PASS while any Step Result is FAIL/BLOCKED/STOPPED/INTERRUPTED (State Machine I-10)')
    WHERE EXISTS (
        SELECT 1 FROM step_results
        WHERE attempt_id = NEW.id
          AND result_state IN ('FAIL','BLOCKED','STOPPED','INTERRUPTED')
    );
END;

-- BEFORE UPDATE only: failures.attempt_id FKs execution_attempts.id, so an Attempt
-- must be inserted as NOT_EXECUTED before linking a MAPPING_EXCEPTION failure.
CREATE TRIGGER trg_pre_execution_blocked_check
BEFORE UPDATE ON execution_attempts
WHEN NEW.status = 'BLOCKED' AND NEW.started_at IS NULL
BEGIN
    SELECT RAISE(ABORT, 'execution_attempts cannot be pre-execution BLOCKED without a linked MAPPING_EXCEPTION failure (State Machine Sec 5.2)')
    WHERE NOT EXISTS (
        SELECT 1 FROM failures
        WHERE attempt_id = NEW.id
          AND category = 'MAPPING_EXCEPTION'
    );
    SELECT RAISE(ABORT, 'execution_attempts cannot be pre-execution BLOCKED when Step Results exist (State Machine I-03)')
    WHERE EXISTS (
        SELECT 1 FROM step_results
        WHERE attempt_id = NEW.id
    );
END;

-- ============================================================================
-- 10. Audit and Backup
-- ============================================================================

CREATE TABLE audit_events (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    user_identity       TEXT NOT NULL,
    "timestamp"         TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    action              TEXT NOT NULL,
    entity_type         TEXT NOT NULL,
    entity_id           TEXT NOT NULL,
    before_value        TEXT,
    after_value         TEXT,
    details             TEXT
);

CREATE TABLE backup_records (
    id                  TEXT PRIMARY KEY,
    project_id          TEXT NOT NULL REFERENCES projects(id) ON DELETE RESTRICT,
    backup_type         TEXT NOT NULL CHECK (backup_type IN ('MANUAL','SCHEDULED')),
    file_path           TEXT NOT NULL,
    file_hash           TEXT NOT NULL,
    created_by          TEXT NOT NULL,
    created_at          TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    restore_status      TEXT CHECK (restore_status IS NULL OR restore_status IN
                             ('NOT_RESTORED','RESTORED','RESTORE_FAILED')),
    notes               TEXT
);

-- ============================================================================
-- 11. Indexes
-- ============================================================================

CREATE INDEX idx_tcs_templates_project        ON tcs_templates(project_id);
CREATE INDEX idx_tcs_documents_project        ON tcs_documents(project_id);
CREATE INDEX idx_applications_project         ON applications(project_id);
CREATE INDEX idx_modules_project              ON modules(project_id);
CREATE INDEX idx_targets_project              ON targets(project_id);
CREATE INDEX idx_object_mappings_project      ON object_mappings(project_id);
CREATE INDEX idx_test_configurations_project  ON test_configurations(project_id);
CREATE INDEX idx_test_runs_project            ON test_runs(project_id);
CREATE INDEX idx_evidence_project             ON evidence(project_id);
CREATE INDEX idx_audit_events_project         ON audit_events(project_id);
CREATE INDEX idx_backup_records_project       ON backup_records(project_id);

CREATE INDEX idx_tcs_revisions_document       ON tcs_revisions(tcs_document_id);
CREATE INDEX idx_tcs_revisions_template       ON tcs_revisions(template_revision_id);
CREATE INDEX idx_tcs_items_tcs                ON tcs_items(tcs_revision_id);
CREATE INDEX idx_atc_revisions_tcs            ON atc_revisions(tcs_revision_id);
CREATE INDEX idx_atc_steps_atc                ON atc_steps(atc_revision_id);
CREATE INDEX idx_atc_datasets_atc             ON atc_datasets(atc_revision_id);

CREATE INDEX idx_test_run_validations_run     ON test_run_validations(test_run_id);
CREATE INDEX idx_test_run_mapping_res_run     ON test_run_mapping_resolutions(test_run_id);
CREATE INDEX idx_test_run_atcs_run            ON test_run_atcs(test_run_id);
CREATE INDEX idx_evidence_run                 ON evidence(test_run_id);

CREATE INDEX idx_test_runs_parent             ON test_runs(parent_test_run_id);

CREATE INDEX idx_step_results_attempt         ON step_results(attempt_id);
CREATE INDEX idx_evidence_attempt             ON evidence(attempt_id);
CREATE INDEX idx_failures_attempt             ON failures(attempt_id);
CREATE INDEX idx_failures_step_result         ON failures(step_result_id);

CREATE INDEX idx_application_versions_app     ON application_versions(application_id);
CREATE INDEX idx_module_versions_module       ON module_versions(module_id);

CREATE INDEX idx_object_mappings_lookup       ON object_mappings(project_id, atc_key, adapter_type);

CREATE INDEX idx_audit_events_entity          ON audit_events(entity_type, entity_id);
CREATE INDEX idx_audit_events_user            ON audit_events(user_identity);
CREATE INDEX idx_audit_events_time            ON audit_events("timestamp");
