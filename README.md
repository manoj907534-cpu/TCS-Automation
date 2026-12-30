# TCS Automation

An extensible V&V test automation framework intended to automate structured Test Cases (TCS) across multiple application technologies and deployment environments.

## Target Environments

- Windows desktop applications
- Websites and web applications (browser adapter / Playwright)
- Qt Widgets applications
- Qt QML / Qt Quick applications
- Embedded Qt / Qt QML applications running on target hardware

## Project Principles

- Test-case technology independence
- Deterministic and auditable execution
- Adapter-based architecture
- Requirement-to-test traceability
- Evidence-driven V&V reporting
- Incremental development with documented baselines

## Documentation

- `docs/requirements/SRS.md` — Software Requirements Specification (v1.2)
- `docs/architecture/` — System architecture, domain model, SQL schema, state machine, and adapter contract
- `docs/implementation/` — Technology stack, milestones, checklists, and [`IMPLEMENTATION_STATUS.md`](docs/implementation/IMPLEMENTATION_STATUS.md)
- `docs/change-management/` — Revision and change history

## Current Baseline

- **Requirements & Design:** SRS v1.3, System Architecture v0.3, Domain Model v0.3, Test Run State Machine v0.4, SQL Schema v0.2, Adapter Interface Contract v0.2
- **Implementation:** Technology Stack v0.2, Implementation Milestones v0.1, Checklists v0.1 — **M0–M4, M5b & M6–M8 PASS** (Gate 1 passed, Gate 2 in progress; next: **M5** Windows Adapter on Windows PC)

This project is being developed milestone-by-milestone against documented baselines.
