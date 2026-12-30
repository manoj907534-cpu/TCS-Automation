# TCS Automation — Implementation Status

**Last Updated:** 2026-12-30
**Branch:** `main`
**Latest Verified Code Commit:** `6105bf8` (M5b)
**Related:** `IMPLEMENTATION_MILESTONES.md` v0.1 / `IMPLEMENTATION_CHECKLISTS.md` v0.1 / `TECHNOLOGY_STACK.md` v0.2

> Status values follow `IMPLEMENTATION_MILESTONES.md` Sec 17: `NOT STARTED`, `IN PROGRESS`, `BLOCKED`, `PASS`, `FAILED`.

## 1. Milestone Status Summary

| ID | Milestone | Status | Key Commit(s) | Automated Verification | Notes |
|---|---|---|---|---|---|
| M0 | Project Setup | **PASS** | `32a5194`, `101e139`, `4beb64c`, `ccad4aa` | CI green (`windows-latest`, .NET 8) | Solution, project references, WPF build fix, and GitHub Actions CI (`checkout@v7`, `setup-dotnet@v6`) are in place. |
| M1 | Database Foundation | **PASS** | `b6c9a27`, `4beb64c`, `02a9f14`, `d2fa58d`, `6105bf8` | `Tcs.Data.Tests`: 17/17 passed | Per-connection `PRAGMA foreign_keys = ON`, WAL mode, 32-table SQLite DDL (`001_InitialSchema.sql` incl. `tcs_documents` + `002_AddWebAdapterType.sql`), `SqliteSchemaMigrator` (safe table-rebuild FK check), `SqliteUnitOfWork`, and Dapper repositories. |
| M2 | Domain & State Machine | **PASS** | `c7efd4e` | `Tcs.Core.Tests`: 9/9 passed | Technology-independent enums, `StateTransitionException`, `TestRunStateRules` (v0.4), and `TestRun`/`ExecutionAttempt`/`StepResult` enforcing I-01–I-12. |
| M3 | Adapter Framework | **PASS** | `94b81e3`, `b642d6c` | `Tcs.Adapters.Tests`: 5/5 passed | `ITestTargetAdapter`, canonical 26-member `ActionType` (incl. `Navigate`), `MockTestTargetAdapter`, and `StepOutcomeMapper` (Contract Sec 6.2/7; unverified `MATCH` fixed in #5). |
| M4 | Test Execution Engine | **PASS** | `a19b428`, `b642d6c` | `Tcs.Execution.Tests`: 10/10 passed | `IExecutionStore`, `TestExecutionEngine`, `ExecutionControl`, `SqliteExecutionStore` (snapshots + SHA-256 hash + zero-dataset placeholder + CAS + re-execution). Review fixes #2 (pause/resume/I-12), #3 (`Candidate` gate), #4 (atomic `InterruptRun`) closed. |
| M5 | Windows Adapter | **NOT STARTED** | — | — | **Next milestone (on Windows PC)** — implement `Tcs.Adapters.Windows` using FlaUI / UIA3 against a real Windows sample app to complete **Gate 2**. |
| M5b | Web Adapter | **PASS** | `1e397cf`, `6105bf8` | `Tcs.Adapters.Web.Tests`: 20/20 passed; CI green | Isolated `Tcs.Adapters.Web` (`Microsoft.Playwright` `1.49.0`), `WebLocator`, `WebAdapterOptions`, `PlaywrightWebAdapter` (`AUTOMATIC`/`ALREADY_RUNNING` CDP/`MANUAL`, PNG screenshots, no CAPTCHA bypass), `002_AddWebAdapterType.sql` migration, and docs updated (`SRS v1.3`, `Architecture v0.3`, `SQL Schema v0.2`, `Adapter Contract v0.2`, `Tech Stack v0.2`). |
| M6 | Evidence, Logs & Results | **PASS** | `1154887` | `Tcs.Evidence.Tests`: 4/4 passed | `IEvidenceStore`, `IEvidenceMetadataStore`, immutable SHA-256 `LocalFileEvidenceStore` (relative paths + traversal protection), `EvidenceRepository`, `ResultHistoryRepository`, `SensitiveValueMasker`, Serilog 4.2 rolling file logging, and safe failure screenshot capture wired into `TestExecutionEngine`. |
| M7 | TCS Import & Configuration | **PASS** | `d167bd4` | `Tcs.Import.Tests`: 6/6 passed | `ClosedXML` `0.104.2` template-driven `.xlsx` parser, `TcsImportService`, `SqliteTcsImportStore`, `SqliteTestConfigurationStore`, independent per-document revisions, ATC/dataset traceability, and end-to-end preparation into `TestExecutionEngine`. Issue #1 closed. Final real-workbook column mapping can be loaded as a template JSON revision when supplied. |
| M8 | Application UI | **PASS** | `f43298d`, `6e9ea3f` | `Tcs.UiWorkflow.Tests`: 3/3 passed; WPF build green on `windows-latest` CI | Zero-dependency WPF + MVVM operator console (`Tcs.Ui`), `IOperatorWorkspaceStore`, `SqliteOperatorWorkspaceStore` (incl. `EnsureStrongObjectMapping`), `OperatorWorkflowService`, `TcsWorkspaceContext`, and live **Light / Dark / System** theme support (persisted `ui-settings.json` + DWM title-bar sync). Issue #6 closed. Perform visual smoke check when launching on Windows PC. |
| M9 | Embedded Linux/Qt Adapter | **BLOCKED** | — | — | Blocked until the target board's remote communication/object-inspection mechanism is confirmed (no mandatory target agent in V1). |
| M10 | End-to-End Integration | **NOT STARTED** | — | — | Full regression across import, config, execution, evidence, reporting, and restart recovery. |
| M11 | Hardening & V1 Release | **NOT STARTED** | — | — | Packaging/installer, backup/restore verification, performance sanity checks, final docs. |

**Current automated test total:** **74/74 passed** (`Tcs.Core.Tests`: 9, `Tcs.Data.Tests`: 17, `Tcs.Adapters.Tests`: 5, `Tcs.Adapters.Web.Tests`: 20, `Tcs.Execution.Tests`: 10, `Tcs.Evidence.Tests`: 4, `Tcs.Import.Tests`: 6, `Tcs.UiWorkflow.Tests`: 3), 0 warnings / 0 errors.

## 2. Release Gates

| Gate | Requirement | Status |
|---|---|---|
| Gate 1 — Architecture Compliance | After M3: adapter boundary respected, Core technology-independent, state machine matches baseline | **PASS** |
| Gate 2 — Functional MVP | After M6/M7: import → prepare → execute, results & evidence persist, mock + real adapter path | **IN PROGRESS** (import → prepare → execute + evidence persist + WPF UI + Web adapter foundation all PASS; real Windows adapter **M5** still remaining) |
| Gate 3 — V1 Release | After M11: installer, regression suite, recovery checks, docs match implementation | **NOT STARTED** |

## 3. Recent GitHub Actions Runs (`main`)

| Commit | Description | Run ID | Result |
|---|---|---|---|
| `b642d6c` | Fix code review issues #2, #3, #4, #5 | `51050633837` | PASS (`1m26s`) |
| `d167bd4` | M7 ClosedXML import, template validation & config stores | `51338732067` | PASS (`1m30s`) |
| `2a9bb6e` | Docs: Update implementation status after M7 | `51339088456` | PASS |
| `f43298d` | M8 WPF MVVM operator workflow & themes (missing using + lambda) | `51342220896` | FAIL (`1m08s`, fixed in `6e9ea3f`) |
| `6e9ea3f` | M8 Fix MainViewModel compile errors on Windows CI | `51342610511` | PASS (`1m35s`) |
| `9918010` | Docs: Update implementation status after M8 | `51343318345` | PASS |
| `6105bf8` | M5b Playwright Web Adapter, WEB schema migration & tests | `52695808502` | PASS (`1m40s`) |

## 4. Where to Start Next

1. **M5 — Windows Adapter (next, on Windows PC):**
   - Create `src/Tcs.Adapters.Windows` (`net8.0-windows`) using FlaUI / UIA3 implementing `ITestTargetAdapter`.
   - Keep all FlaUI references isolated inside `Tcs.Adapters.Windows` (Core/Application must never reference FlaUI).
   - Implement and verify launch/attach, object identification, required actions/verifications, timeouts, health check, reconnect where supported, screenshot evidence capture, and Adapter Contract error/fact translation.
   - Visually smoke-test `Tcs.Ui` on Windows (including Light / Dark / System mode and title bar) and wire real adapter execution (`Windows` and `Web` Playwright) alongside `MockTestTargetAdapter` to complete **Gate 2**.
2. **Then:** **M9** (once the embedded target interface is confirmed), **M10**, and **M11**.

## 5. Open Decisions & External Inputs Still Needed

| Item | Needed Before | Current Status |
|---|---|---|
| Real sample `.xlsx` TCS workbook (exact sheet/column names) | Production template config | Pending user input (parser supports arbitrary `TcsTemplateDefinition` JSON) |
| Embedded Linux/Qt target communication/object-inspection mechanism | M9 | Pending target confirmation |
| Dataset credential encryption at rest (`Domain Model Open Item #11`) | M11 | Log/view masking implemented (`SensitiveValueMasker`); encryption-at-rest decision still pending |
| PDF reporting library selection (`SRS FR-081`) | Reporting / M10 | Pending decision |
| Backup package format & destination security (`SRS FR-090–092`) | M11 | Pending decision |
| Packaging/installer technology (`TECHNOLOGY_STACK.md Sec 8`) | M11 | Deferred |
| `Microsoft.Extensions.DependencyInjection`/`Configuration` cleanup in `Tcs.Data.csproj` | Cleanup | Minor — currently unused in `Tcs.Data` |
| Audit/backup repositories | M8 / M11 | Add incrementally as needed by milestones |
