# Formal Verification Discovery Models (`origin/main` @ `ea384eeb8`)

This directory contains the audited findings report ([`FINDINGS.md`](FINDINGS.md)) and four runnable TLA+/TLC models built to explore untouched areas of `microsoft/fhir-server` (excluding deprecated Cosmos DB, `SqlQueryGenerator` in PR `#6111`, `SearchParameterDefinitionManager` startup batching, and Models 1-12 in `docs/formal/sql-concurrency/`).

## Summary

- **Targets modeled:** 4 (selected from 18 candidates across 6 domains)
- **TLC runs:** 107 configurations, 174,551,016 generated / 57,175,364 distinct states, 22/22 mutations caught (0 mismatches)
- **Audited findings:** 27 `CONFIRMED_BUG` (4 High, 16 Medium, 7 Low), 3 `DESIGN_RISK_NEEDS_LIVE_SQL` (1 High, 2 Medium), 6 rejected `MODELING_ARTIFACT`

See [`FINDINGS.md`](FINDINGS.md) for every finding, exact code citations, counterexamples, minimal fixes, and the ranked 14-target roadmap.

## Models

| Directory | Spec | Configs | Command |
|---|---|---:|---|
| [`bundle-orchestrator-barrier/`](bundle-orchestrator-barrier/) | `BundleOrchestratorBarrier.tla` | 46 | `bash docs/formal/discovery/bundle-orchestrator-barrier/run.sh` |
| [`patient-everything-cursor-provenance/`](patient-everything-cursor-provenance/) | `PatientEverythingCursor.tla` | 20 | `bash docs/formal/discovery/patient-everything-cursor-provenance/run.sh` |
| [`capability-statement-cache-lifecycle/`](capability-statement-cache-lifecycle/) | `CapabilityStatementCacheLifecycle.tla` | 20 | `bash docs/formal/discovery/capability-statement-cache-lifecycle/run.sh` |
| [`resource-version-delete-invisible-history-lifecycle/`](resource-version-delete-invisible-history-lifecycle/) | `Model.tla`, `Probe.tla` | 21 | `bash docs/formal/discovery/resource-version-delete-invisible-history-lifecycle/run.sh` |

## Prerequisites

- JDK 17+ on `PATH` (or set `JAVA=/path/to/java`)
- `curl` and `sha256sum` / `shasum` on first run (automatically downloads SHA-256-verified `tla2tools.jar` `v1.8.0` into `docs/formal/discovery/.tools/`; or override with `TLA2TOOLS=/path/to/tla2tools.jar`)

Run a single configuration from any model by passing its config name as an argument, for example:

```bash
bash docs/formal/discovery/bundle-orchestrator-barrier/run.sh Baseline_H1_TxAtomicity
bash docs/formal/discovery/patient-everything-cursor-provenance/run.sh C01_Baseline_Prov_NoRange
bash docs/formal/discovery/resource-version-delete-invisible-history-lifecycle/run.sh Baseline_PagingDesc
```
