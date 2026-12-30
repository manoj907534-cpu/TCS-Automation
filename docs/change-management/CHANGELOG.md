# TCS Automation — Change Log

## Rev 0.2 — 2026-12-30

### Added
- Added **Web / Browser Adapter (`WEB`)** support using **`Microsoft.Playwright`** (isolated inside `Tcs.Adapters.Web`) across:
  - `docs/requirements/SRS.md` (Web scope, `Navigate` action, `Automatic` / `Already Running` / `Manual` browser modes, no CAPTCHA/bot-check bypass)
  - `docs/architecture/SYSTEM_ARCHITECTURE.md` (Sec 4.12a Web Adapter, `Navigate` capability, traceability)
  - `docs/architecture/ADAPTER_INTERFACE_CONTRACT.md` (`WEB` adapter type and lifecycle modes)
  - `docs/architecture/SQL_SCHEMA.md` (`'WEB'` in `adapter_type` `CHECK` constraints for `object_mappings`, `test_configurations`, `test_runs`)
  - `docs/implementation/TECHNOLOGY_STACK.md` (bumped to **v0.2**)
  - `docs/implementation/IMPLEMENTATION_MILESTONES.md` & `IMPLEMENTATION_CHECKLISTS.md` (**M5b — Web Adapter**)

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
