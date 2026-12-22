# TCS Automation — Implementation Status

**Last Updated:** 2026-12-22
**Branch:** `main`
**Latest Verified Code Commit:** `1154887` (M6)
**Related:** `IMPLEMENTATION_MILESTONES.md` v0.1 / `IMPLEMENTATION_CHECKLISTS.md` v0.1 / `TECHNOLOGY_STACK.md` v0.1

> Status values follow `IMPLEMENTATION_MILESTONES.md` Sec 17: `NOT STARTED`, `IN PROGRESS`, `BLOCKED`, `PASS`, `FAILED`.

## 1. Milestone Status Summary

| ID | Milestone | Status | Key Commit(s) | Automated Verification | Notes |
|---|---|---|---|---|---|
| M0 | Project Setup | **PASS** | `32a5194`, `101e139`, `4beb64c`, `ccad4aa` | CI green (`windows-latest`, .NET 8) | Solution, project references, WPF build fix, and GitHub Actions CI (`checkout@v7`, `setup-dotnet@v6`) are in place. |
| M1 | Database Foundation | **PASS** | `b6c9a27`, `4beb64c`, `02a9f14`, `d2fa58d` | `Tcs.Data.Tests`: 16/16 passed | Per-connection `PRAGMA foreign_keys = ON`, WAL mode, 32-table SQLite DDL (`001_InitialSchema.sql` incl. `tcs_documents`), `SqliteSchemaMigrator`, `SqliteUnitOfWork`, and Dapper repositories (`ProjectRepository`, `TcsDocumentRepository`, `TestRunRepository`). |
| M2 | Domain & State Machine | **PASS** | `c7efd4e` | `Tcs.Core.Tests`: 9/9 passed | Technology-independent enums, `StateTransitionException`, `TestRunStateRules` (v0.4), and `TestRun`/`ExecutionAttempt`/`StepResult` enforcing I-01–I-12. |
| M3 | Adapter Framework | **PASS** | `94b81e3` | `Tcs.Adapters.Tests`: 5/5 passed | `ITestTargetAdapter`, canonical 25-member `ActionType`, `MockTestTargetAdapter`, and `StepOutcomeMapper` (Contract Sec 6.2/7). |
| M4 | Test Execution Engine | **PASS** | `a19b428` | `Tcs.Execution.Tests`: 7/7 passed | `IExecutionStore`, `TestExecutionEngine`, `ExecutionControl`, `SqliteExecutionStore` (config/module/dataset snapshots + SHA-256 hash + zero-dataset placeholder + CAS transitions + re-execution). |
| M5 | Windows Adapter | **NOT STARTED** | — | — | Requires Windows desktop environment to verify real FlaUI / UIA3 interactions. Can be scaffolded (`Tcs.Adapters.Windows`) and tested on Windows. |
| M6 | Evidence, Logs & Results | **PASS** | `1154887` | `Tcs.Evidence.Tests`: 4/4 passed | `IEvidenceStore`, `IEvidenceMetadataStore`, immutable SHA-256 `LocalFileEvidenceStore` (relative paths + traversal protection), `EvidenceRepository`, `ResultHistoryRepository`, `SensitiveValueMasker`, Serilog 4.2 rolling file logging, and safe failure screenshot capture wired into `TestExecutionEngine` (Contract Sec 8.1). |
| M7 | TCS Import & Configuration | **NOT STARTED** | — | — | **Recommended next milestone** (ClosedXML importer & template validation can start with a synthetic test workbook; final column mapping needs a real sample `.xlsx` TCS workbook). |
| M8 | Application UI | **NOT STARTED** | — | — | WPF + MVVM operator UI over already-tested Core/Application services. Best started after M7 (or in parallel once M5/M7 APIs settle). |
| M9 | Embedded Linux/Qt Adapter | **BLOCKED** | — | — | Blocked until the target board's remote communication/object-inspection mechanism is confirmed (no mandatory target agent in V1). |
| M10 | End-to-End Integration | **NOT STARTED** | — | — | Full regression across import, config, execution, evidence, reporting, and restart recovery. |
| M11 | Hardening & V1 Release | **NOT STARTED** | — | — | Packaging/installer, backup/restore verification, performance sanity checks, final docs. |

**Current automated test total:** **41/41 passed** (`Tcs.Core.Tests`: 9, `Tcs.Data.Tests`: 16, `Tcs.Adapters.Tests`: 5, `Tcs.Execution.Tests`: 7, `Tcs.Evidence.Tests`: 4), 0 warnings / 0 errors.

## 2. Release Gates

| Gate | Requirement | Status |
|---|---|---|
| Gate 1 — Architecture Compliance | After M3: adapter boundary respected, Core technology-independent, state machine matches baseline | **PASS** |
| Gate 2 — Functional MVP | After M6/M7: import → prepare → execute, results & evidence persist, mock + real adapter path | **NOT STARTED** |
| Gate 3 — V1 Release | After M11: installer, regression suite, recovery checks, docs match implementation | **NOT STARTED** |

## 3. Recent GitHub Actions Runs (`main`)

| Commit | Description | Run ID | Result |
|---|---|---|---|
| `ccad4aa` | V2 (CI fix + `tcs_documents` docs) | `50986405680` | PASS (`1m21s`) |
| `02a9f14` | M1.2 SQLite DDL, migrator, schema tests | `50988075032` | PASS (`1m18s`) |
| `d2fa58d` | M1.3 Unit of work & Dapper repositories | `50992863739` | PASS (`1m15s`) |
| `c7efd4e` | M2 Domain & State Machine v0.4 | `50993642507` | PASS (`1m23s`) |
| `94b81e3` | M3 Adapter Interface Contract & mock adapter | `50994231529` | PASS (`1m19s`) |
| `a19b428` | M4 Test Execution Engine & SQLite store | `50995234140` | PASS (`1m21s`) |
| `178d5c2` | Docs: Implementation status tracker after M4 | `50995341277` | PASS (`1m19s`) |
| `1154887` | M6 Evidence store, logging, masking & traceability | `51046742732` | IN PROGRESS |

## 4. Where to Start Next

1. **Immediate next step (unblocked on both Linux & Windows):** **M7 — TCS Import & Configuration**
   - Add `ClosedXML` importer against a configurable template definition (`tcs_templates` / `tcs_template_revisions`).
   - Persist `tcs_documents`, `tcs_revisions` (independent per-document revision sequences), `tcs_items`, `atc_revisions`, `atc_steps`, and `atc_datasets` with actionable validation diagnostics.
   - Add test configuration management (`applications`, `application_versions`, `modules`, `module_versions`, `targets`, `test_configurations`, `test_configuration_modules`).
   - Note: start against a synthetic `.xlsx` workbook now, then map final column rules once a real sample workbook is supplied.
2. **Parallel / next when on a Windows machine:** **M5 — Windows Adapter**
   - Create `src/Tcs.Adapters.Windows` using FlaUI / UIA3 implementing `ITestTargetAdapter`.
   - Keep all FlaUI references isolated inside `Tcs.Adapters.Windows`.
   - Validate launch/attach, object identification, actions/verifications, timeouts, health check, and screenshot capture against a real Windows sample app.
3. **Then:** **M8 — WPF Application UI** (built over the already-tested Core/Application services), followed by **M9** once the embedded target interface is confirmed, **M10**, and **M11**.

## 5. Open Decisions & External Inputs Still Needed

| Item | Needed Before | Current Status |
|---|---|---|
| Real sample `.xlsx` TCS workbook (sheets, columns, multi-row mapping) | M7 finalization | Pending user input |
| Embedded Linux/Qt target communication/object-inspection mechanism | M9 | Pending target confirmation |
| Dataset credential encryption at rest (`Domain Model Open Item #11`) | M7 / M11 | Log/view masking implemented (`SensitiveValueMasker`); encryption-at-rest decision still pending |
| PDF reporting library selection (`SRS FR-081`) | Reporting / M10 | Pending decision |
| Backup package format & destination security (`SRS FR-090–092`) | M11 | Pending decision |
| Packaging/installer technology (`TECHNOLOGY_STACK.md Sec 8`) | M11 | Deferred |
| `Microsoft.Extensions.DependencyInjection`/`Configuration` cleanup in `Tcs.Data.csproj` | Cleanup | Minor — currently unused in `Tcs.Data` |
| Missing `test_run_atcs`/`test_run_mapping_resolutions`/audit/backup repositories | M7/M8/M11 | Add incrementally as needed by milestones |
