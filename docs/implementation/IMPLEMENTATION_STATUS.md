# TCS Automation — Implementation Status

**Last Updated:** 2027-01-02
**Branch:** `main`
**Latest Verified Code Commit:** `d3d9b12` (before this M5b end-to-end wiring commit)
**Related:** `IMPLEMENTATION_MILESTONES.md` v0.1 / `IMPLEMENTATION_CHECKLISTS.md` v0.1 / `TECHNOLOGY_STACK.md` v0.2

> Status values follow `IMPLEMENTATION_MILESTONES.md` Sec 17: `NOT STARTED`, `IN PROGRESS`, `BLOCKED`, `PASS`, `FAILED`.

## 1. Milestone Status Summary

| ID | Milestone | Status | Key Commit(s) | Automated Verification | Notes |
|---|---|---|---|---|---|
| M0 | Project Setup | **PASS** | `32a5194`, `101e139`, `4beb64c`, `ccad4aa` | CI green (`windows-latest`, .NET 8) | Solution, project references, WPF build fix, and GitHub Actions CI (`checkout@v7`, `setup-dotnet@v6`) are in place. |
| M1 | Database Foundation | **PASS** | `b6c9a27`, `4beb64c`, `02a9f14`, `d2fa58d`, `6105bf8` | `Tcs.Data.Tests`: 17/17 passed | Per-connection `PRAGMA foreign_keys = ON`, WAL mode, 32-table SQLite DDL (`001_InitialSchema.sql` incl. `tcs_documents` + `002_AddWebAdapterType.sql`), `SqliteSchemaMigrator` (safe table-rebuild FK check), `SqliteUnitOfWork`, and Dapper repositories. |
| M2 | Domain & State Machine | **PASS** | `c7efd4e` | `Tcs.Core.Tests`: 9/9 passed | Technology-independent enums, `StateTransitionException`, `TestRunStateRules` (v0.5), and `TestRun`/`ExecutionAttempt`/`StepResult` enforcing I-01–I-12. Issue #7 clarified (Attempt-boundary pause). |
| M3 | Adapter Framework | **PASS** | `94b81e3`, `b642d6c` | `Tcs.Adapters.Tests`: 5/5 passed | `ITestTargetAdapter`, canonical 26-member `ActionType` (incl. `Navigate`), `MockTestTargetAdapter`, and `StepOutcomeMapper` (Contract Sec 6.2/7; unverified `MATCH` fixed in #5). |
| M4 | Test Execution Engine | **PASS** | `a19b428`, `b642d6c`, `41ea83d` | `Tcs.Execution.Tests`: 13/13 passed | `IExecutionStore`, `TestExecutionEngine`, `ExecutionControl`, `SqliteExecutionStore` (snapshots + SHA-256 hash + zero-dataset placeholder + CAS + re-execution). Issues #2, #3, #4, #7, #8 closed. |
| M5 | Windows Adapter | **IN PROGRESS** | *(pending CI run)* | Built cleanly (0 warnings/errors, `-p:EnableWindowsTargeting=true`); `Tcs.Adapters.Windows.Tests` pending Windows runtime execution | Isolated `src/Tcs.Adapters.Windows` (`net8.0-windows`, `FlaUI.UIA3` `4.0.0`) registered in `TcsWorkspaceBootstrap` (`net8.0-windows` TFM of multi-targeted `Tcs.Infrastructure`), optional Windows options in `OperatorWorkflowService`, plus `test/Tcs.Adapters.Windows.SampleApp` and `test/Tcs.Adapters.Windows.Tests`. Run on Windows / `windows-latest` CI + complete `Tcs.Ui` visual smoke check to close **Gate 2**. |
| M5b | Web Adapter | **PASS** | `1e397cf`, `6105bf8`, `41ea83d`, `1612048` | `Tcs.Adapters.Web.Tests`: 20/20; `Tcs.UiWorkflow.Tests`: 5/5 (incl. live headless Chrome) | Isolated `Tcs.Adapters.Web` (`Microsoft.Playwright` `1.49.0`) wired at `Tcs.Infrastructure` composition root into `OperatorWorkflowService` & `Tcs.Ui` (`Use real adapter`, URL/browser/mode/headless/CDP options, optional `executablePath`), `002_AddWebAdapterType.sql` migration, live Chrome PASS/FAIL + PNG SHA-256 evidence verified, Issue #9 closed. |
| M6 | Evidence, Logs & Results | **PASS** | `1154887` | `Tcs.Evidence.Tests`: 4/4 passed | `IEvidenceStore`, `IEvidenceMetadataStore`, immutable SHA-256 `LocalFileEvidenceStore` (relative paths + traversal protection), `EvidenceRepository`, `ResultHistoryRepository`, `SensitiveValueMasker`, Serilog 4.2 rolling file logging, and safe failure screenshot capture wired into `TestExecutionEngine`. |
| M7 | TCS Import & Configuration | **PASS** | `d167bd4` | `Tcs.Import.Tests`: 6/6 passed | `ClosedXML` `0.104.2` template-driven `.xlsx` parser, `TcsImportService`, `SqliteTcsImportStore`, `SqliteTestConfigurationStore`, independent per-document revisions, ATC/dataset traceability, and end-to-end preparation into `TestExecutionEngine`. Issue #1 closed. Final real-workbook column mapping can be loaded as a template JSON revision when supplied. |
| M8 | Application UI | **PASS** | `f43298d`, `6e9ea3f`, `d3d9b12` | `Tcs.UiWorkflow.Tests`: 5/5 passed; WPF build green on `windows-latest` CI | Zero-dependency WPF + MVVM operator console (`Tcs.Ui`), `IOperatorWorkspaceStore`, `SqliteOperatorWorkspaceStore` (incl. `EnsureStrongObjectMapping`), `OperatorWorkflowService`, `TcsWorkspaceContext`, real Web execution controls alongside Mock mode, and live **Light / Dark / System** theme support (persisted `ui-settings.json` + DWM title-bar sync). Issue #6 closed. Perform visual smoke check when launching on Windows PC. |
| M9 | Embedded Linux/Qt Adapter | **BLOCKED** | — | — | Blocked until the target board's remote communication/object-inspection mechanism is confirmed (no mandatory target agent in V1). |
| M10 | End-to-End Integration | **NOT STARTED** | — | — | Full regression across import, config, execution, evidence, reporting, and restart recovery. |
| M11 | Hardening & V1 Release | **NOT STARTED** | — | — | Packaging/installer, backup/restore verification, performance sanity checks, final docs. |

**Current automated test total:** **80/80 passed on Linux (`net8.0`)** (`Tcs.Core.Tests`: 9, `Tcs.Data.Tests`: 17, `Tcs.Adapters.Tests`: 5, `Tcs.Adapters.Web.Tests`: 20, `Tcs.Execution.Tests`: 13, `Tcs.Evidence.Tests`: 4, `Tcs.Import.Tests`: 6, `Tcs.UiWorkflow.Tests`: 6), 0 warnings / 0 errors across all 19 projects (`-p:EnableWindowsTargeting=true`). `Tcs.Adapters.Windows.Tests` (`net8.0-windows`, 16 test cases incl. 3 live `SampleApp` UIA3 integration tests) is compiled and awaiting execution on Windows / `windows-latest` CI.

## 2. Release Gates

| Gate | Requirement | Status |
|---|---|---|
| Gate 1 — Architecture Compliance | After M3: adapter boundary respected, Core technology-independent, state machine matches baseline | **PASS** |
| Gate 2 — Functional MVP | After M6/M7: import → prepare → execute, results & evidence persist, mock + real adapter path | **IN PROGRESS** (`Tcs.Adapters.Windows` implemented & compile-verified; awaiting `Tcs.Adapters.Windows.Tests` execution on Windows / `windows-latest` CI and `Tcs.Ui` visual smoke check on Windows) |
| Gate 3 — V1 Release | After M11: installer, regression suite, recovery checks, docs match implementation | **NOT STARTED** |

## 3. Recent GitHub Actions Runs (`main`)

| Commit | Description | Run ID | Result |
|---|---|---|---|
| `2a9bb6e` | Docs: Update implementation status after M7 | `51339088456` | PASS |
| `f43298d` | M8 WPF MVVM operator workflow & themes (missing using + lambda) | `51342220896` | FAIL (`1m08s`, fixed in `6e9ea3f`) |
| `6e9ea3f` | M8 Fix MainViewModel compile errors on Windows CI | `51342610511` | PASS (`1m35s`) |
| `9918010` | Docs: Update implementation status after M8 | `51343318345` | PASS |
| `6105bf8` | M5b Playwright Web Adapter, WEB schema migration & tests | `52695808502` | PASS (`1m40s`) |
| `8b8b63c` | Docs: Bump versions, diagrams & sync M5b status | `52696774515` | PASS |
| `41ea83d` | Fix #8 and #9: Cancel -> INTERRUPTED & Web cancel docs | `52700839610` | PASS |
| `d3d9b12` | Docs: Clarify Attempt-boundary pause (State Machine v0.5) & UI text | `52702487894` | PASS |

## 4. Where to Start Next

1. **Complete M5 verification (on Windows PC / `windows-latest` CI):**
   - Run `dotnet test test/Tcs.Adapters.Windows.Tests/Tcs.Adapters.Windows.Tests.csproj --configuration Release` on Windows (or push a branch/commit to trigger `windows-latest` GitHub Actions CI) to verify all contract tests and real `SampleApp` FlaUI / UIA3 integration tests (launch, attach, reconnect, actions, verifications, timeout, cancellation, PNG screenshot evidence, and `TestExecutionEngine` persistence).
   - Launch `Tcs.Ui` on Windows to perform the visual smoke check (Light / Dark / System mode, DWM title bar sync, and a live Web run).
   - Once both pass, mark **M5** and **Gate 2** as **PASS** in this file.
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
