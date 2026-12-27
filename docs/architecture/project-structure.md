# Project Structure

**Status:** Active
**Owner:** Core Team
**Reviewed:** 2026-12-21

Meridian uses a standard repository layout organized around source projects,
tests, automation, docs, design-system assets, and generated artifacts.

## Active Source

| Area | Classification | Purpose |
| --- | --- | --- |
| `src/Meridian/` | Active source code | Main CLI and desktop-local API host |
| `src/Meridian.Launcher/` | Active source code | Installed Windows `Meridian.exe` entry point that verifies startup outcomes from the supervisor |
| `src/Meridian.LifecycleSupervisor/` | Active source code | Persistent per-user ownership of installed host/database startup, readiness, browser opening, and shutdown |
| `src/Meridian.Setup/` | Active source code | Consumer executable payload installation, repair, and uninstall |
| `src/Meridian.Application/` | Active source code | Application workflows, commands, orchestration, configuration |
| `src/Meridian.Contracts/` | Active source code | Shared DTOs, API routes, workstation payloads, accounting/private-capital records, Security Master typed schedules, open-lot factor-paydown instructions, report-pack/report-writer contracts, and identity-facing payloads |
| `src/Meridian.Contracts.Workflows/` | Active source code | Links the contract files under `src/Meridian.Contracts/` that only accounting, reporting, application, and UI projects use |
| `src/Meridian.Connectivity.Fix/` | Active source code | Read-only FIX 4.4 drop copy on QuickFIX/n: admits execution reports, journals them and serves fills to the brokerage activity seam |
| `src/Meridian.Core/` | Active source code | Core config, exceptions, logging, serialization |
| `src/Meridian.Domain/` | Active source code | Domain events, collectors, market abstractions |
| `src/Meridian.Infrastructure*/` | Active source code | Provider and infrastructure adapters |
| `src/Meridian.Storage/` | Active source code | WAL, sinks, archival, packaging, lineage |
| `src/Meridian.Storage.Accounting/` | Active source code | PostgreSQL business persistence adapters, linked legacy source paths and unchanged migration outputs |
| `src/Meridian.ProviderSdk/` | Active source code | Provider-facing interfaces |
| `src/Meridian.Execution*/` | Active source code | Execution and broker gateway seams |
| `src/Meridian.Risk/` | Active source code | Pre-trade risk rules |
| `src/Meridian.Strategies/` | Active source code | Strategy lifecycle and run read models |
| `src/Meridian.Backtesting*/` | Active source code | Replay, backtesting, and strategy SDK support |
| `src/Meridian.Identity/` | Active source code | Identity, scoped access, role profiles, fund-account authorization traversal, and company-scoped user account/profile state |
| `src/Meridian.Ledger/`, `src/Meridian.FSharp.Ledger/` | Active source code | Ledger, accounting, private-capital fund-event reconstruction, capital-account subledger impact, and F# ledger domain support |
| `src/Meridian.FinancialOperations/` | Active source code | Close, reconciliation, accounting-basis workflows, and governed ledger-instruction preparation, including the composed factor-paydown preparation service awaiting an operator route |
| `src/Meridian.Instruments/` | Active source code | Instrument economics, Security Master-keyed Asset Operations, cash-flow projections, and factor-paydown projections |
| `src/Meridian.ReferenceData/` | Active source code | Asset-class/instrument-kind mapping, profile catalog contracts, and seeded approved asset-profile templates |
| `src/Meridian.Reporting/` | Active source code | Governed report packs, report-writer grid rendering, saved filters, formulas, lineage, publication, restatement, and report generation |
| `src/Meridian.Reporting.ReadModels/` | Active source code | Leaf reporting read models shared by both workstations (income comparisons, report access evaluation, journal-backed tax projections, partners-capital reads, ledger-population replay); extracted from `Meridian.Ui.Shared` with type forwarding and no UI or host references |
| `src/Meridian.FSharp*/` | Active source code | F# domain models, operations, direct-lending, trading, pricing, and functional workflow support; the [F# project family](../integrations/fsharp-integration.md#f-project-family) lists each project |
| `src/Meridian.FSharp.Pricing/` | Active source code | Pure F# option and fixed-income valuation (Black–Scholes, American binomial tree, volatility surface, bond revaluation and curve discounting) shared by Instruments, the backtesting SDK, risk models and the synthetic provider |
| `src/Meridian.QuantScript/` | Active source code | QuantScript parsing, compilation, and charting support |
| `src/Meridian.Mcp/` | Active source code | MCP host and tool surfaces |
| `src/Meridian.Audit/` | Active source code | Evidence packets, immutable audit hashes, compliance policy checks, access-review records, retained manifests, lineage, and export-verification ownership |
| `src/Meridian.DataIntegration/` | Active source code | Scoped provider credential storage, rotation and verification, external GL provider wiring, and OAuth token ownership |
| `src/Meridian.Documents/` | Active source code | Retained document evidence, manifests, report rendering, and Evidence Vault storage-quota policy and reservations |
| `src/Meridian.Entities/` | Active source code | Organizations, funds, accounts, entities, assignments, and hierarchy ownership |
| `src/Meridian.PortfolioRecords/` | Active source code | Portfolio records, positions, activity, holdings, fund-account balances, statement intake, reconciliation runs, sync history, and margin snapshots |
| `src/Meridian.Workflow/` | Active source code | Workflow definitions, operator actions, presets, runbook execution, environment design, and continuity paths |
| `src/Meridian.Optimization/` | Active source code | HiGHS solver wrapper (LP, MIP, convex QP) with explicit outcomes and independent verification |
| `src/Meridian.Platform/` | Active source code | Platform coordination: per-execution lease acquisition, renewal, and guarded actions; result and error codes; runtime mode resolution; scheduling; tracing setup; diagnostics; fund-operations persistence seams |
| `src/Meridian.ProcessIsolation/` | Active source code | Contained process trees with aggregate memory, CPU, and process-count ceilings (hard limits via Windows Job Objects) |
| `src/Meridian.QuantScript.Worker/` | Active source code | Isolated QuantScript worker process and the sidecar targets that copy or publish it next to its hosts |
| `src/Meridian.IbApi.SmokeStub/` | Active source code | Local Interactive Brokers API stub used by the IB adapter smoke build |
| `src/Meridian.Ui/dashboard/` | Active source code | Browser operator workstation for the canonical seven roots and W1-W5 accounting, reporting, private-capital, and multi-asset operational-record workflows |
| `src/Meridian.Ui.Services/`, `src/Meridian.Ui.Shared/` | Active source code | Shared UI services, endpoints, and read models for accounting configuration, private-capital drill-through, report packs, auth/session adapters, and browser/WPF workflow parity |
| `src/Meridian.Workstation.Abstractions/` | Active source code | ASP.NET-free workstation seams (DTOs, the tenant-context interface, shared JSON contexts) used by `Meridian.Ui.Shared`, the domain services extracted from it, and the WPF host; Phase 1a of the [UI shared decomposition plan](../engineering/plans/ui-shared-decomposition-plan.md) |
| `src/Meridian.Wpf/` | Active source code | Active desktop shell for operator workflows, Accounting Configure, shared private-capital ledger evidence, report-pack readiness, and multi-asset operational-record views |

### Browser Workstation Folder

`src/Meridian.Ui/` is a folder, not a .NET project. It has no project file and is not in
`Meridian.sln`. It holds two things:

- `dashboard/` - the browser workstation source (npm/Vite).
- `wwwroot/workstation/` - the bundle the dashboard build writes. It is gitignored; CI builds it
  from `dashboard/`.

The `src/Meridian/` host serves that bundle. `Meridian.csproj` links `..\Meridian.Ui\wwwroot\**`
as content and copies it beside the executable; `UiServer.cs` and `WorkstationAssetTree.cs` in
`src/Meridian/` serve it. `Meridian.Ui.Services` and `Meridian.Ui.Shared` are real projects in
sibling folders.

### Project Consolidation

Some small projects have few consumers. Do not open a change only to merge them. Merge one when a
change already touches it and the merge keeps that change simple.

| Project | Source projects that reference it | When touched |
| --- | --- | --- |
| `src/Meridian.ProcessIsolation/` | `Meridian.QuantScript`, `Meridian.Backtesting` | Keep. Two projects that do not reference each other share its one file, so folding it into either would add a dependency between them. |
| `src/Meridian.Audit/` | `Meridian`, `Meridian.Ui.Shared` | Design module; see below. |
| `src/Meridian.Entities/` | `Meridian.Application`, `Meridian.FinancialOperations`, `Meridian.Workflow`, `Meridian.Ui.Shared` | Design module; see below. |
| `src/Meridian.ReferenceData/` | `Meridian.Application`, `Meridian.Ui.Shared` | Design module; see below. |

`Meridian.Audit`, `Meridian.Entities`, and `Meridian.ReferenceData` are design-document modules.
[Design module conformance](design-module-conformance.md) requires a physical project for each, and
its registry plans to move more code into them. Merging one away changes that contract: update
`design-module-conformance.yml`, the conformance document, the module's source README and registry
entry, and `tests/Meridian.DesignModules.Tests` in the same change.

## Tests And Validation

| Area | Classification | Purpose |
| --- | --- | --- |
| `tests/` | Active test code | Unit, integration, UI-service, MCP, F#, and WPF tests |
| `benchmarks/` | Active performance code | BenchmarkDotNet suites |
| `.github/workflows/` | Active CI/CD | Build, test, docs, security, release, screenshot, and maintenance workflows |

## Automation, Scripts, And Configuration

| Area | Classification | Purpose |
| --- | --- | --- |
| `build/scripts/` | Active script | Build, docs, install, publish, hooks, and validation automation |
| `scripts/dev/` | Active script | Desktop/web workflow capture, local runners, and smoke probes |
| `scripts/*.py`, `scripts/ai/` | Active script | CI-invoked status, coverage, and benchmark helpers plus AI maintenance runners; paths are referenced by workflows and retained evidence, so keep them in place |
| `tools/` | Active script | Python packages for roadmap, source-doc, schema-control, and Codex tooling |
| `make/`, `Makefile` | Active script | Make targets for environments where `make` is installed |
| `config/` | Active configuration | Sample/schema/local configuration entry points |
| `Directory.*.props`, `global.json`, `NuGet.Config` | Active configuration | SDK, build, and package management |

## Docs, Design, Archive, Generated Output

| Area | Classification | Purpose |
| --- | --- | --- |
| `docs/` | Active documentation | Maintained architecture, development, operations, status, plans, and references |
| `docs/prompts/` | Active documentation | Maintained prompt, agent, and automation guidance indexes |
| `Meridian Design System/` | Active design-system assets | Local source of truth for visual foundations, previews, governance tests, and icons |
| `docs/generated/` | Generated documentation | Regenerate by script; do not hand edit generated sections |
| `docs/docfx/api/` | Generated documentation | DocFX API metadata output; regenerate before publishing docs |
| `src/Meridian.Ui/wwwroot/workstation/` | Generated/build output | Vite build output for the browser workstation |
| `.artifacts/`, `artifacts/`, `.tools/`, `bin/`, `obj/`, `TestResults/`, `coverage/`, `node_modules/`, `src/Meridian.Ui/dashboard/artifacts/` | Generated/build output | Local outputs, publish products, caches, and restored dependencies that should not be committed |

## Cleanup Classification Rules

- Safe to delete: ignored `bin/`, `obj/`, `node_modules/`, `TestResults/`,
  `coverage/`, local logs, local publish output, dashboard automation artifacts,
  `.artifacts/`, `.tools/` tool caches, local smoke artifacts, and backup/process
  sidecars such as `*.bak`, `*.backup-*`, `*.pid`, and `*.exitcode`.
- Safe to consolidate: duplicate generated indexes, stale one-off reports, and
  documentation that repeats command lists already covered by `docs/HELP.md`.
- Needs review: tracked generated API metadata, archived code, and agent/skill prompt copies.
  The workstation bundle is not tracked; it is a gitignored build output.
- Should retain: active source, tests, CI workflows, canonical docs, design-system
  assets, and archive material with traceability value.

## Known Layout Follow-ups

These are recorded rather than done because each touches CI, hash-pinned manifests, or retained
evidence paths and needs an owner decision:

- `Meridian Design System/` contains spaces, which complicates shell tooling. Renaming it touches
  about 2,500 internal references, hash-pinned release manifests, the design-system workflow, CodeQL
  and gitleaks configuration, so it should be a dedicated change.
- `database/manifest/*.json` (about 35 MB, the largest tracked files) and the design-system
  `api/*.json` bundles are candidates for Git LFS or build-time generation.
- `src/Meridian.Storage.Accounting/` owns a few files of its own (portable ledger packaging and
  ledger export extensions) and compiles most of its PostgreSQL adapters as links to
  `src/Meridian.Storage/` subfolders such as `AssetOperations/`, `Banking/`, and `DirectLending/`.
  Physically moving those linked sources into the project is still open; it touches migration
  manifests, so do it as a dedicated change.
- `tests/Meridian.Execution.Tests/` and `tests/Meridian.Storage.Tests/` intentionally hold no
  sources: they compile focused slices of `tests/Meridian.Tests/` through
  `ExecutionTestSources.props` and `StorageCoreTestSources.props` (see below).
- The design-system bundles (`_ds_bundle.js`, `_preview_jsx.js`, `api/project-compatibility.json`,
  the standalone reconciliation HTML) are committed on purpose: `npm run build:check` and
  `release:check` in the Design System Package workflow verify them against source. Turning them
  into CI artifacts means changing that package contract first, so it goes with the rename.
- `docs/testing/evidence/` holds about 9 MB of raw logs and archives in older packets. The
  no-new-raw-evidence ratchet (`build/scripts/ci/check-evidence-footprint.py`) stops new ones.
  Shrinking the existing ones means moving packets that are not checksum-pinned to CI artifacts or
  `archive/`, then running `--tighten-baseline`.
- Code-level follow-ups, which need a compiler and tests rather than a layout change:
  sync-over-async bridges in `src/` (for example `StoredProviderCredentialResolver`,
  `LedgerPostingConsumer`, and the identity stores that block on `AtomicFileWriter`); unscoped
  `[Obsolete]` overloads that have no removal version yet; `Console.Write` in Application
  services (for example `SymbolManagementService`) rather than only in `Commands/`; and the
  dashboard view-model and `dev-fixtures.ts` monoliths tracked by the
  [god-file burn-down plan](../engineering/plans/god-file-burn-down-plan.md). The SecurityMaster
  contract adapters are still used: `AddSecurityMasterContractAdapters` registers them and
  `SecurityMasterContractAdapterTests` covers them. The former `Compatibility/` folder is gone.

## Focused storage and execution tests

`tests/Meridian.Storage.Tests` and `tests/Meridian.Execution.Tests` compile source-linked primitive
and execution tests. Shared manifests remove those same source files from `Meridian.Tests`, so
each case has one discovery owner. Business persistence and UI composition integration tests stay
in the broad suite with their shared fixtures. See [boundary extractions](review-boundary-extractions.md).
