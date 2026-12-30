# TCS Automation — Change Log

## Rev 0.2 — 2026-12-30

### Added & Updated
- Added **Web / Browser Adapter (`WEB`)** support using **`Microsoft.Playwright`** (isolated inside `Tcs.Adapters.Web`, milestone **M5b**):
  - `docs/requirements/SRS.md` (**v1.2 → v1.3**) — Web scope, `Navigate` action, `Automatic` / `Already Running` / `Manual` browser modes, no CAPTCHA/bot-check bypass, updated **Deployment Topology diagram (Sec 5.3)**, and revision history.
  - `docs/architecture/SYSTEM_ARCHITECTURE.md` (**v0.2 → v0.3**) — updated **High-Level Architecture diagram (Sec 3)**, added **Sec 4.12a Web Adapter**, `Navigate` capability, traceability row, and revision history.
  - `docs/architecture/ADAPTER_INTERFACE_CONTRACT.md` (**v0.1 → v0.2**) — `WEB` adapter type, lifecycle modes, updated baseline references, and revision history.
  - `docs/architecture/SQL_SCHEMA.md` (**v0.1 → v0.2**) — `'WEB'` in `adapter_type` `CHECK` constraints for `object_mappings`, `test_configurations`, and `test_runs` (`002_AddWebAdapterType.sql`).
  - `docs/implementation/TECHNOLOGY_STACK.md` (**v0.1 → v0.2**) — approved `Microsoft.Playwright` (`1.x`) and isolation boundary.
  - `docs/implementation/IMPLEMENTATION_MILESTONES.md`, `IMPLEMENTATION_CHECKLISTS.md`, `IMPLEMENTATION_STATUS.md` — added **M5b — Web Adapter** (`PASS`, 77/77 tests).
- Resolved review issues **#7, #8, #9**:
  - `docs/architecture/TEST_RUN_STATE_MACHINE.md` (**v0.4 → v0.5**) — clarified `RUNNING → PAUSED` takes effect at the next **Attempt boundary** so active Attempts finish atomically and I-12 holds strictly (**#7**).
  - Separated external `CancellationToken` (`INTERRUPTED`) from deliberate `StopRequested` (`STOPPED`) in `TestExecutionEngine` (**#8**).
  - Clarified `PlaywrightWebAdapter.RequestCancel()` step-boundary semantics, added `ResetCancel()`, and guarded `WEB_CANCELED` during Stop (**#9**).

## Rev 0.1 — 2026-08-17

### Added
- Official project name established as **TCS Automation**.
- Initial project README created.
- Initial SRS Rev 0.1 created as a draft for discussion.
- Defined four target application environments:
  - Windows applications
  - Qt Widgets applications
  - Qt QML / Qt Quick applications
  - Embedded Qt / Qt QML applications on target hardware
- Established the initial technology-independent, adapter-based architecture concept.
- Established initial functional requirements FR-001 through FR-015.

### Status
**Draft — under review.**

No requirements or architecture items are considered baselined yet.
