# TCS Automation — Implementation Status

**Last Updated:** 2026-12-23
**Branch:** `main`
**Latest Verified Code Commit:** `d167bd4` (M7)
**Related:** `IMPLEMENTATION_MILESTONES.md` v0.1 / `IMPLEMENTATION_CHECKLISTS.md` v0.1 / `TECHNOLOGY_STACK.md` v0.1

> Status values follow `IMPLEMENTATION_MILESTONES.md` Sec 17: `NOT STARTED`, `IN PROGRESS`, `BLOCKED`, `PASS`, `FAILED`.

## 1. Milestone Status Summary

| ID | Milestone | Status | Key Commit(s) | Automated Verification | Notes |
|---|---|---|---|---|---|
| M0 | Project Setup | **PASS** | `32a5194`, `101e139`, `4beb64c`, `ccad4aa` | CI green (`windows-latest`, .NET 8) | Solution, project references, WPF build fix, and GitHub Actions CI (`checkout@v7`, `setup-dotnet@v6`) are in place. |
| M1 | Database Foundation | **PASS** | `b6c9a27`, `4beb64c`, `02a9f14`, `d2fa58d` | `Tcs.Data.Tests`: 16/16 passed | Per-connection `PRAGMA foreign_keys = ON`, WAL mode, 32-table SQLite DDL (`001_InitialSchema.sql` incl. `tcs_documents`), `SqliteSchemaMigrator`, `SqliteUnitOfWork`, and Dapper repositories (`ProjectRepository`, `TcsDocumentRepository`, `TestRunRepository`). |
| M2 | Domain & State Machine | **PASS** | `c7efd4e` | `Tcs.Core.Tests`: 9/9 passed | Technology-independent enums, `StateTransitionException`, `TestRunStateRules` (v0.4), and `TestRun`/`ExecutionAttempt`/`StepResult` enforcing I-01–I-12. |
| M3 | Adapter Framework | **PASS** | `94b81e3`, `b642d6c` | `Tcs.Adapters.Tests`: 5/5 passed | `ITestTargetAdapter`, canonical 25-member `ActionType`, `MockTestTargetAdapter`, and `StepOutcomeMapper` (Contract Sec 6.2/7; unverified `MATCH` fixed in #5). |
| M4 | Test Execution Engine | **PASS** | `a19b428`, `b642d6c` | `Tcs.Execution.Tests`: 10/10 passed | `IExecutionStore`, `TestExecutionEngine`, `ExecutionControl`, `SqliteExecutionStore` (snapshots + SHA-256 hash + zero-dataset placeholder + CAS + re-execution). Review fixes #2 (pause/resume/I-12), #3 (`Candidate` gate), #4 (atomic `InterruptRun`) closed. |
| M5 | Windows Adapter | **NOT STARTED** | — | — | Requires Windows desktop environment to verify real FlaUI / UIA3 interactions. Can be scaffolded (`Tcs.Adapters.Windows`) and verified on Windows. |
| M6 | Evidence, Logs & Results | **PASS** | `1154887` | `Tcs.Evidence.Tests`: 4/4 passed | `IEvidenceStore`, `IEvidenceMetadataStore`, immutable SHA-256 `LocalFileEvidenceStore` (relative paths + traversal protection), `EvidenceRepository`, `ResultHistoryRepository`, `SensitiveValueMasker`, Serilog 4.2 rolling file logging, and safe failure screenshot capture wired into `TestExecutionEngine`. |
| M7 | TCS Import & Configuration | **PASS** | `d167bd4` | `Tcs.Import.Tests`: 6/6 passed | `ClosedXML` `0.104.2` template-driven `.xlsx` parser, `TcsImportService`, `SqliteTcsImportStore`, `SqliteTestConfigurationStore`, independent per-document revisions, ATC/dataset traceability, and end-to-end preparation into `TestExecutionEngine`. Issue #1 closed. Final real-workbook column mapping can be loaded as a template JSON revision when supplied. |
| M8 | Application UI | **NOT STARTED** | — | — | **Next milestone (Issue #6)** — WPF + MVVM operator UI over already-tested Core/Application services. |
| M9 | Embedded Linux/Qt Adapter | **BLOCKED** | — | — | Blocked until the target board's remote communication/object-inspection mechanism is confirmed (no mandatory target agent in V1). |
| M10 | End-to-End Integration | **NOT STARTED** | — | — | Full regression across import, config, execution, evidence, reporting, and restart recovery. |
| M11 | Hardening & V1 Release | **NOT STARTED** | — | — | Packaging/installer, backup/restore verification, performance sanity checks, final docs. |

**Current automated test total:** **50/50 passed** (`Tcs.Core.Tests`: 9, `Tcs.Data.Tests`: 16, `Tcs.Adapters.Tests`: 5, `Tcs.Execution.Tests`: 10, `Tcs.Evidence.Tests`: 4, `Tcs.Import.Tests`: 6), 0 warnings / 0 errors.

## 2. Release Gates

| Gate | Requirement | Status |
|---|---|---|
| Gate 1 — Architecture Compliance | After M3: adapter boundary respected, Core technology-independent, state machine matches baseline | **PASS** |
| Gate 2 — Functional MVP | After M6/M7: import → prepare → execute, results & evidence persist, mock + real adapter path | **IN PROGRESS** (import → prepare → execute + evidence persist all PASS via `MockTestTargetAdapter`; real Windows adapter **M5** still remaining) |
| Gate 3 — V1 Release | After M11: installer, regression suite, recovery checks, docs match implementation | **NOT STARTED** |

## 3. Recent GitHub Actions Runs (`main`)

| Commit | Description | Run ID | Result |
|---|---|---|---|
| `a19b428` | M4 Test Execution Engine & SQLite store | `50995234140` | PASS (`1m21s`) |
| `178d5c2` | Docs: Implementation status tracker after M4 | `50995341277` | PASS (`1m19s`) |
| `1154887` | M6 Evidence store, logging, masking & traceability | `51046742732` | PASS (`1m21s`) |
| `fadd9f2` | Docs: Update implementation status after M6 | `51046875644` | PASS (`1m16s`) |
| `b642d6c` | Fix code review issues #2, #3, #4, #5 | `51050633837` | PASS (`1m26s`) |
| `d167bd4` | M7 ClosedXML import, template validation & config stores | `51338732067` | PASS (`1m30s`) |

## 4. Where to Start Next

1. **M8 — WPF Application UI (Issue #6):**
   - Build MVVM ViewModels/Views in `Tcs.Ui` over already-tested Core/Application services (project/document/config selection, `.xlsx` import with diagnostics, Test Run validation/control including Pause/Resume/Stop, live status, results/evidence viewer).
   - Keep business/state-machine logic outside UI code-behind.
2. **M5 — Windows Adapter (on a Windows machine):**
   - Create `src/Tcs.Adapters.Windows` using FlaUI / UIA3 implementing `ITestTargetAdapter`.
   - Keep all FlaUI references isolated inside `Tcs.Adapters.Windows`.
   - Validate launch/attach, object identification, actions/verifications, timeouts, health check, and screenshot capture against a real Windows sample app to complete **Gate 2**.
3. **Then:** **M9** (once the embedded target interface is confirmed), **M10**, and **M11**.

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
