# Meridian AI Repo Navigation

> Auto-generated on 2026-12-19T22:44:06Z by `build/scripts/docs/generate-ai-navigation.py`. Do not edit manually.

## Quick Start

Use this file when an assistant needs fast orientation before reading subsystem-specific guidance.

| Task shape | Start here | Authoritative docs |
|---|---|---|
| Consumer launcher, lifecycle supervisor, and installation | `Meridian.Launcher`, `Meridian.LifecycleSupervisor`, `Meridian.Setup` | `docs/reference/lifecycle-control-plane.md`, `docs/reference/verified-operation-outcomes.md`, `docs/operators/browser-workstation-installer.md` |
| Provider implementation and provider bugs | `Meridian.ProviderSdk`, `Meridian.Infrastructure`, `Meridian.Storage` | `docs/ai/claude/CLAUDE.providers.md`, `docs/development/provider-implementation.md`, `docs/ai/ai-known-errors.md` |
| Browser workstation and dashboard UI issues | `Meridian.Ui.Dashboard`, `Meridian.Ui.Services`, `Meridian.Ui.Shared` | `docs/ai/navigation/README.md`, `docs/ai/ai-known-errors.md` |
| WPF and workstation workflow issues | `Meridian.Wpf`, `Meridian.Ui.Services`, `Meridian.Ui.Shared`, `Meridian` | `docs/engineering/plans/wpf-web-ui-alignment-plan.md`, `docs/development/desktop-testing-guide.md`, `docs/ai/ai-known-errors.md` |
| Storage and WAL investigations | `Meridian.Storage`, `Meridian.Application` | `docs/ai/claude/CLAUDE.storage.md`, `docs/ai/ai-known-errors.md` |
| MCP tools, prompts, and resources | `Meridian.Mcp` | `docs/ai/navigation/README.md`, `docs/ai/README.md` |
| Accounting, posting controls, and ledger reads | `Meridian.Mcp`, `Meridian.Ledger` | `src/Meridian.Mcp/README.md`, `docs/ai/context/accounting-context.md` |
| Order management, gateways, and paper or live execution | `Meridian.Execution`, `Meridian.Execution.Sdk` | `src/Meridian.Execution/README.md`, `docs/domain/strategy-order-execution.md`, `docs/reference/oms-ems-integration.md` |
| Pre-trade risk rules, limits, and circuit breakers | `Meridian.Risk`, `Meridian.Execution` | `src/Meridian.Risk/README.md`, `docs/domain/strategy-order-execution.md`, `docs/domain/brokerage-account-snapshot.md` |
| Backtesting engine, fill models, and research runs | `Meridian.Backtesting`, `Meridian.Backtesting.Sdk`, `Meridian.QuantScript` | `src/Meridian.Backtesting/README.md`, `docs/reference/backtest-preflight-and-stage-telemetry.md`, `docs/reference/decision-studies.md` |
| Strategy runs, reviews, and promotion | `Meridian.Strategies`, `Meridian.Mcp` | `src/Meridian.Strategies/README.md`, `docs/reference/strategy-promotion-history.md`, `docs/domain/strategy-order-execution.md` |
| GitHub Actions, the quality gate, and CI ratchets |  | `docs/engineering/ci-cd-optimization.md`, `docs/ai/claude/CLAUDE.actions.md`, `docs/ai/ai-known-errors.md` |
| Documentation, generated docs, and AI guidance |  | `docs/README.md`, `docs/documentation-ownership.md`, `docs/engineering/generated-output-delivery.md` |
| Writing and repairing tests |  | `docs/ai/claude/CLAUDE.testing.md`, `docs/ai/ai-known-errors.md` |
| Accounting preparation, reconciliation, and close | `Meridian.FinancialOperations`, `Meridian.Storage.Accounting`, `Meridian.Ledger` | `src/Meridian.FinancialOperations/README.md`, `src/Meridian.Storage.Accounting/README.md`, `docs/ai/context/accounting-context.md` |
| Instrument economics, reference data, and cash-flow projections | `Meridian.Instruments`, `Meridian.ReferenceData` | `src/Meridian.Instruments/README.md`, `src/Meridian.ReferenceData/README.md`, `docs/domain/security.md` |
| Governed reporting, retained populations, and shared read models | `Meridian.Reporting`, `Meridian.Reporting.ReadModels` | `src/Meridian.Reporting/README.md`, `src/Meridian.Reporting.ReadModels/README.md`, `docs/architecture/module-map.md` |

## Subsystems

### Host and Composition

Runtime startup, application composition, shared contracts, and cross-cutting infrastructure.

- Projects: `Meridian`, `Meridian.Application`, `Meridian.Contracts`, `Meridian.Core`, `Meridian.Launcher`, `Meridian.LifecycleSupervisor`, `Meridian.Setup`
- Entrypoints: `src/Meridian.Application/Composition`, `src/Meridian.Application/Pipeline`, `src/Meridian.Contracts`, `src/Meridian.Core/Serialization`
- Key contracts: `src/Meridian.Application/Pipeline/EventPipeline.cs`, `src/Meridian.Contracts`, `src/Meridian.Contracts/Lifecycle`, `src/Meridian.Contracts/Operations`
- Common tasks: startup debugging, service composition, configuration, shared contracts
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `docs/reference/verified-operation-outcomes.md`

### Providers and Storage

Provider contracts, adapter implementations, storage catalog, WAL, and archival behavior.

- Projects: `Meridian.Infrastructure`, `Meridian.ProviderSdk`, `Meridian.Storage`
- Entrypoints: `src/Meridian.Infrastructure/Adapters`, `src/Meridian.ProviderSdk/IMarketDataClient.cs`, `src/Meridian.Storage/Archival`, `src/Meridian.Storage/Interfaces`
- Key contracts: `src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs`, `src/Meridian.ProviderSdk/IMarketDataClient.cs`, `src/Meridian.Storage/Archival/WriteAheadLog.cs`, `src/Meridian.Storage/Interfaces/IStorageSink.cs`
- Common tasks: add provider, provider bug, storage regression, catalog query
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/claude/CLAUDE.providers.md`, `docs/ai/claude/CLAUDE.storage.md`

### Desktop and UI Workflows

WPF desktop shell, shared UI services, and browser-facing UI surfaces.

- Projects: `Meridian.Ui.Services`, `Meridian.Ui.Shared`, `Meridian.Wpf`, `Meridian.Ui.Dashboard`
- Entrypoints: `src/Meridian.Ui.Services`, `src/Meridian.Ui.Shared`, `src/Meridian.Ui/dashboard/package.json`, `src/Meridian.Ui/dashboard/src/app.tsx`
- Key contracts: `src/Meridian.Ui.Services`, `src/Meridian.Ui.Shared`, `src/Meridian.Ui/dashboard/package.json`, `src/Meridian.Ui/dashboard/src/main.tsx`
- Common tasks: wpf issue, viewmodel routing, workspace flow, ui polish
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `docs/engineering/plans/wpf-web-ui-alignment-plan.md`

### Backtesting and Strategy Analytics

Replay engine, backtesting SDK, and strategy analytics workflows.

- Projects: `Meridian.Backtesting`, `Meridian.Backtesting.Sdk`, `Meridian.QuantScript`
- Entrypoints: `src/Meridian.Backtesting`, `src/Meridian.Backtesting.Sdk`, `src/Meridian.QuantScript`
- Key contracts: `src/Meridian.Backtesting`, `src/Meridian.Backtesting.Sdk`, `src/Meridian.QuantScript`
- Common tasks: backtesting bug, simulation, strategy analytics scripting
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`

### Execution, Risk, and Strategies

Order routing, gateways, risk rules, and strategy lifecycle management.

- Projects: `Meridian.Execution`, `Meridian.Execution.Sdk`, `Meridian.Risk`, `Meridian.Strategies`
- Entrypoints: `src/Meridian.Execution.Sdk`, `src/Meridian.Execution/Interfaces`, `src/Meridian.Risk/IRiskRule.cs`, `src/Meridian.Strategies/Interfaces`
- Key contracts: `src/Meridian.Execution.Sdk`, `src/Meridian.Execution/Interfaces/IOrderGateway.cs`, `src/Meridian.Risk/IRiskRule.cs`, `src/Meridian.Strategies/Interfaces/IStrategyLifecycle.cs`
- Common tasks: execution issue, risk validation, strategy lifecycle
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`

### Domain, Ledger, and F#

Core domain rules, F# interop, ledger logic, and direct lending aggregates.

- Projects: `Meridian.Domain`, `Meridian.Ledger`, `Meridian.FSharp`, `Meridian.FSharp.DirectLending.Aggregates`, `Meridian.FSharp.Ledger`, `Meridian.FSharp.Pricing`, `Meridian.FSharp.Trading`
- Entrypoints: `src/Meridian.Domain/Collectors`, `src/Meridian.FSharp.DirectLending.Aggregates`, `src/Meridian.FSharp.Ledger`, `src/Meridian.FSharp.Pricing`
- Key contracts: `src/Meridian.Domain`, `src/Meridian.FSharp`, `src/Meridian.FSharp.DirectLending.Aggregates`, `src/Meridian.FSharp.Ledger`
- Common tasks: fsharp interop, domain rule, ledger behavior, direct lending
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/claude/CLAUDE.fsharp.md`, `docs/ai/navigation/README.md`

### MCP Integration

MCP hosts, tools, prompts, and resources that expose Meridian capabilities to LLMs.

- Projects: `Meridian.Mcp`
- Entrypoints: `src/Meridian.Mcp/Program.cs`, `src/Meridian.Mcp/Prompts`, `src/Meridian.Mcp/Resources`, `src/Meridian.Mcp/Tools`
- Key contracts: `src/Meridian.Mcp/Program.cs`
- Common tasks: mcp work, new mcp tool, resource routing
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Mcp/README.md`

### Accounting preparation, reconciliation, and close

Trace governed accounting preparation and reconciliation into the ledger without treating projections as posted journals.

- Projects: `Meridian.FinancialOperations`, `Meridian.Storage.Accounting`
- Entrypoints: `src/Meridian.FinancialOperations/README.md`, `src/Meridian.Storage.Accounting/README.md`
- Key contracts: `src/Meridian.FinancialOperations`, `src/Meridian.Storage.Accounting`
- Common tasks: Accounting preparation, reconciliation, and close
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.FinancialOperations/README.md`

### Instrument economics, reference data, and cash-flow projections

Find security-keyed economic projections and classification owners; projected cash flows do not authorize ledger posting or execution.

- Projects: `Meridian.Instruments`, `Meridian.ReferenceData`
- Entrypoints: `src/Meridian.Instruments/README.md`, `src/Meridian.ReferenceData/README.md`
- Key contracts: `src/Meridian.Instruments`, `src/Meridian.ReferenceData`
- Common tasks: Instrument economics, reference data, and cash-flow projections
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Instruments/README.md`

### Governed reporting, retained populations, and shared read models

Trace report generation, retained ledger evidence, and shared reporting reads while preserving release and restatement authority.

- Projects: `Meridian.Reporting`, `Meridian.Reporting.ReadModels`
- Entrypoints: `src/Meridian.Reporting.ReadModels/README.md`, `src/Meridian.Reporting/README.md`
- Key contracts: `src/Meridian.Reporting`, `src/Meridian.Reporting.ReadModels`
- Common tasks: Governed reporting, retained populations, and shared read models
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Reporting.ReadModels/README.md`

## Project Index

Every project under `src/` (49) and `tests/` (22). Subsystem routing above covers curated seeds and selected registry-backed financial owners.

14 source project(s) are uncatalogued: they have no `PROJECT_SEEDS` entry in `build/scripts/docs/generate-ai-navigation.py` and no selected registry-backed financial route, so no subsystem or task route points at them yet.

### Source projects

| Project | Path | Subsystem |
|---|---|---|
| `Meridian` | `src/Meridian` | `host-shell` |
| `Meridian.Application` | `src/Meridian.Application` | `host-shell` |
| `Meridian.Audit` | `src/Meridian.Audit` | _uncatalogued_ |
| `Meridian.Backtesting` | `src/Meridian.Backtesting` | `backtesting-research` |
| `Meridian.Backtesting.Sdk` | `src/Meridian.Backtesting.Sdk` | `backtesting-research` |
| `Meridian.Connectivity.Fix` | `src/Meridian.Connectivity.Fix` | _uncatalogued_ |
| `Meridian.Contracts` | `src/Meridian.Contracts` | `host-shell` |
| `Meridian.Core` | `src/Meridian.Core` | `host-shell` |
| `Meridian.DataIntegration` | `src/Meridian.DataIntegration` | _uncatalogued_ |
| `Meridian.Documents` | `src/Meridian.Documents` | _uncatalogued_ |
| `Meridian.Domain` | `src/Meridian.Domain` | `domain-ledger-fsharp` |
| `Meridian.Entities` | `src/Meridian.Entities` | _uncatalogued_ |
| `Meridian.Execution` | `src/Meridian.Execution` | `execution-risk` |
| `Meridian.Execution.Sdk` | `src/Meridian.Execution.Sdk` | `execution-risk` |
| `Meridian.FSharp` | `src/Meridian.FSharp` | `domain-ledger-fsharp` |
| `Meridian.FSharp.DirectLending.Aggregates` | `src/Meridian.FSharp.DirectLending.Aggregates` | `domain-ledger-fsharp` |
| `Meridian.FSharp.Ledger` | `src/Meridian.FSharp.Ledger` | `domain-ledger-fsharp` |
| `Meridian.FSharp.Pricing` | `src/Meridian.FSharp.Pricing` | `domain-ledger-fsharp` |
| `Meridian.FSharp.Trading` | `src/Meridian.FSharp.Trading` | `domain-ledger-fsharp` |
| `Meridian.FinancialOperations` | `src/Meridian.FinancialOperations` | `accounting-operations` |
| `Meridian.IbApi.SmokeStub` | `src/Meridian.IbApi.SmokeStub` | _uncatalogued_ |
| `Meridian.Identity` | `src/Meridian.Identity` | _uncatalogued_ |
| `Meridian.Infrastructure` | `src/Meridian.Infrastructure` | `providers-data` |
| `Meridian.Instruments` | `src/Meridian.Instruments` | `instrument-economics` |
| `Meridian.Launcher` | `src/Meridian.Launcher` | `host-shell` |
| `Meridian.Ledger` | `src/Meridian.Ledger` | `domain-ledger-fsharp` |
| `Meridian.LifecycleSupervisor` | `src/Meridian.LifecycleSupervisor` | `host-shell` |
| `Meridian.Mcp` | `src/Meridian.Mcp` | `mcp-integration` |
| `Meridian.Optimization` | `src/Meridian.Optimization` | _uncatalogued_ |
| `Meridian.Platform` | `src/Meridian.Platform` | _uncatalogued_ |
| `Meridian.PortfolioRecords` | `src/Meridian.PortfolioRecords` | _uncatalogued_ |
| `Meridian.ProcessIsolation` | `src/Meridian.ProcessIsolation` | _uncatalogued_ |
| `Meridian.ProviderSdk` | `src/Meridian.ProviderSdk` | `providers-data` |
| `Meridian.QuantScript` | `src/Meridian.QuantScript` | `backtesting-research` |
| `Meridian.QuantScript.Worker` | `src/Meridian.QuantScript.Worker` | _uncatalogued_ |
| `Meridian.ReferenceData` | `src/Meridian.ReferenceData` | `instrument-economics` |
| `Meridian.Reporting` | `src/Meridian.Reporting` | `governed-reporting` |
| `Meridian.Reporting.ReadModels` | `src/Meridian.Reporting.ReadModels` | `governed-reporting` |
| `Meridian.Risk` | `src/Meridian.Risk` | `execution-risk` |
| `Meridian.Setup` | `src/Meridian.Setup` | `host-shell` |
| `Meridian.Storage` | `src/Meridian.Storage` | `providers-data` |
| `Meridian.Storage.Accounting` | `src/Meridian.Storage.Accounting` | `accounting-operations` |
| `Meridian.Strategies` | `src/Meridian.Strategies` | `execution-risk` |
| `Meridian.Ui.Services` | `src/Meridian.Ui.Services` | `workstation-ui` |
| `Meridian.Ui.Shared` | `src/Meridian.Ui.Shared` | `workstation-ui` |
| `Meridian.Workflow` | `src/Meridian.Workflow` | _uncatalogued_ |
| `Meridian.Workstation.Abstractions` | `src/Meridian.Workstation.Abstractions` | _uncatalogued_ |
| `Meridian.Wpf` | `src/Meridian.Wpf` | `workstation-ui` |
| `Meridian.Ui.Dashboard` | `src/Meridian.Ui/dashboard` | `workstation-ui` |

### Test projects

| Project | Path | Covers |
|---|---|---|
| `Meridian.Backtesting.Tests` | `tests/Meridian.Backtesting.Tests` | `Meridian.Backtesting`, `Meridian.Backtesting.Sdk`, `Meridian.Infrastructure` |
| `Meridian.Connectivity.Fix.Tests` | `tests/Meridian.Connectivity.Fix.Tests` | `Meridian.Connectivity.Fix` |
| `Meridian.Contracts.UnitTests` | `tests/Meridian.Contracts.UnitTests` | `Meridian.Contracts` |
| `Meridian.Core.UnitTests` | `tests/Meridian.Core.UnitTests` | `Meridian.Core` |
| `Meridian.Demo.Tests` | `tests/Meridian.Demo.Tests` | `Meridian` |
| `Meridian.DesignModules.Tests` | `tests/Meridian.DesignModules.Tests` | `Meridian.Audit`, `Meridian.DataIntegration`, `Meridian.Documents`, `Meridian.Entities`, `Meridian.FinancialOperations`, `Meridian.Identity`, `Meridian.Instruments`, `Meridian.Platform`, `Meridian.PortfolioRecords`, `Meridian.ReferenceData`, `Meridian.Reporting`, `Meridian.Workflow` |
| `Meridian.DirectLending.Tests` | `tests/Meridian.DirectLending.Tests` | `Meridian.Application`, `Meridian.Contracts`, `Meridian.Storage`, `Meridian.Storage.Accounting` |
| `Meridian.Execution.Tests` | `tests/Meridian.Execution.Tests` | `Meridian.Application`, `Meridian.Backtesting`, `Meridian.Core`, `Meridian.Domain`, `Meridian.Execution`, `Meridian.Execution.Sdk`, `Meridian.FinancialOperations`, `Meridian.Identity`, `Meridian.Infrastructure`, `Meridian.Ledger`, `Meridian.Reporting`, `Meridian.Risk`, `Meridian.Storage`, `Meridian.Storage.Accounting` |
| `Meridian.FSharp.Tests` | `tests/Meridian.FSharp.Tests` | `Meridian.Backtesting.Sdk`, `Meridian.Contracts`, `Meridian.Execution.Sdk`, `Meridian.FSharp`, `Meridian.FSharp.DirectLending.Aggregates`, `Meridian.FSharp.Ledger`, `Meridian.FSharp.Trading`, `Meridian.Identity`, `Meridian.Ledger` |
| `Meridian.FundStructure.Tests` | `tests/Meridian.FundStructure.Tests` | `Meridian.Application`, `Meridian.Contracts`, `Meridian.DataIntegration`, `Meridian.Entities`, `Meridian.Ui.Shared`, `Meridian.Workflow` |
| `Meridian.Lifecycle.Tests` | `tests/Meridian.Lifecycle.Tests` | `Meridian.Application`, `Meridian.Contracts`, `Meridian.Storage` |
| `Meridian.LifecycleSupervisor.Tests` | `tests/Meridian.LifecycleSupervisor.Tests` | `Meridian.Contracts`, `Meridian.Launcher`, `Meridian.LifecycleSupervisor` |
| `Meridian.Optimization.Tests` | `tests/Meridian.Optimization.Tests` | `Meridian.Optimization` |
| `Meridian.ProcessTestHelper` | `tests/Meridian.ProcessTestHelper` | `Meridian.Application`, `Meridian.Documents`, `Meridian.Storage`, `Meridian.Storage.Accounting` |
| `Meridian.QuantScript.Tests` | `tests/Meridian.QuantScript.Tests` | `Meridian.QuantScript`, `Meridian.QuantScript.Worker` |
| `Meridian.Rehearsal.Tests` | `tests/Meridian.Rehearsal.Tests` | `Meridian` |
| `Meridian.Setup.Tests` | `tests/Meridian.Setup.Tests` | `Meridian.Setup` |
| `Meridian.Storage.Tests` | `tests/Meridian.Storage.Tests` | `Meridian.Core`, `Meridian.Domain`, `Meridian.Infrastructure`, `Meridian.Storage` |
| `Meridian.TestSupport` | `tests/Meridian.TestSupport` | — |
| `Meridian.Tests` | `tests/Meridian.Tests` | `Meridian`, `Meridian.Application`, `Meridian.Audit`, `Meridian.Backtesting`, `Meridian.Backtesting.Sdk`, `Meridian.Core`, `Meridian.DataIntegration`, `Meridian.Documents`, `Meridian.Domain`, `Meridian.Entities`, `Meridian.Execution`, `Meridian.Execution.Sdk`, `Meridian.FinancialOperations`, `Meridian.Identity`, `Meridian.Infrastructure`, `Meridian.Instruments`, `Meridian.Ledger`, `Meridian.Mcp`, `Meridian.Platform`, `Meridian.QuantScript.Worker`, `Meridian.ReferenceData`, `Meridian.Reporting`, `Meridian.Risk`, `Meridian.Storage`, `Meridian.Storage.Accounting`, `Meridian.Strategies`, `Meridian.Ui.Services`, `Meridian.Ui.Shared`, `Meridian.Workflow` |
| `Meridian.Ui.Tests` | `tests/Meridian.Ui.Tests` | `Meridian.Ui.Services` |
| `Meridian.Wpf.Tests` | `tests/Meridian.Wpf.Tests` | `Meridian.Reporting`, `Meridian.Ui.Services`, `Meridian.Wpf` |

## High-Signal Symbols

| Symbol | Kind | Project | Why it matters |
|---|---|---|---|
| `IMarketDataClient` | interface | `Meridian.ProviderSdk` | Primary entrypoint for streaming provider work. |
| `IHistoricalDataProvider` | interface | `Meridian.Infrastructure` | Primary contract for historical/backfill providers. |
| `MarketDataJsonContext` | json-context | `Meridian.Core` | Source-generated JSON context used in hot-path and provider serialization. |
| `EventPipeline` | pipeline | `Meridian.Application` | High-signal coordination point for runtime event flow. |
| `WriteAheadLog` | storage | `Meridian.Storage` | Authoritative WAL implementation for durability and storage integrity work. |
| `AtomicFileWriter` | storage | `Meridian.Storage` | Crash-safe file write boundary used by storage-sensitive changes. |
| `IOrderGateway` | interface | `Meridian.Execution` | Primary execution abstraction for routing order-flow investigations. |
| `IRiskRule` | interface | `Meridian.Risk` | Key contract for pre-trade risk validation work. |
| `IStrategyLifecycle` | interface | `Meridian.Strategies` | Primary lifecycle abstraction for strategy run work. |
| `MainWindow` | wpf-shell | `Meridian.Wpf` | Desktop shell entrypoint for WPF workflow and navigation issues. |
| `LedgerTools` | mcp-tools | `Meridian.Mcp` | Read-only MCP tools for run ledgers (runId) and posted books (periodId); they call the workstation API. |
| `Program` | mcp-entrypoint | `Meridian.Mcp` | Registration point for MCP tools, resources, and prompts. |

## Dependency Highlights

| From | To | Why it matters |
|---|---|---|
| `Meridian` | `Meridian.Application` | Meridian references Meridian.Application directly via project reference. |
| `Meridian` | `Meridian.Audit` | Meridian references Meridian.Audit directly via project reference. |
| `Meridian` | `Meridian.Backtesting` | Meridian references Meridian.Backtesting directly via project reference. |
| `Meridian` | `Meridian.Connectivity.Fix` | Meridian references Meridian.Connectivity.Fix directly via project reference. |
| `Meridian` | `Meridian.Contracts` | Meridian references Meridian.Contracts directly via project reference. |
| `Meridian` | `Meridian.Core` | Meridian references Meridian.Core directly via project reference. |
| `Meridian` | `Meridian.Domain` | Meridian references Meridian.Domain directly via project reference. |
| `Meridian` | `Meridian.Identity` | Meridian references Meridian.Identity directly via project reference. |
| `Meridian` | `Meridian.Infrastructure` | Meridian references Meridian.Infrastructure directly via project reference. |
| `Meridian` | `Meridian.ProviderSdk` | Meridian references Meridian.ProviderSdk directly via project reference. |
| `Meridian` | `Meridian.QuantScript` | Meridian references Meridian.QuantScript directly via project reference. |
| `Meridian` | `Meridian.QuantScript.Worker` | Meridian references Meridian.QuantScript.Worker directly via project reference. |
| `Meridian` | `Meridian.Storage` | Meridian references Meridian.Storage directly via project reference. |
| `Meridian` | `Meridian.Storage.Accounting` | Meridian references Meridian.Storage.Accounting directly via project reference. |
| `Meridian` | `Meridian.Ui.Services` | Meridian references Meridian.Ui.Services directly via project reference. |
| `Meridian` | `Meridian.Ui.Shared` | Meridian references Meridian.Ui.Shared directly via project reference. |
| `Meridian.Application` | `Meridian.Contracts` | Meridian.Application references Meridian.Contracts directly via project reference. |
| `Meridian.Application` | `Meridian.Core` | Meridian.Application references Meridian.Core directly via project reference. |
| `Meridian.Application` | `Meridian.DataIntegration` | Meridian.Application references Meridian.DataIntegration directly via project reference. |
| `Meridian.Application` | `Meridian.Domain` | Meridian.Application references Meridian.Domain directly via project reference. |

## What Changed Recently

Recent source-file activity from the last 14 days.

| File | Subsystem | Last commit | Touches |
|---|---|---|---|
| `src/Meridian.Ui/dashboard/README.md` | Desktop and UI Workflows | `524c6c0b` (2026-12-18T16:54:57+00:00) | 64 |
| `src/Meridian.Ui/dashboard/package.json` | Desktop and UI Workflows | `524c6c0b` (2026-12-18T16:54:57+00:00) | 39 |
| `src/Meridian.Ui/dashboard/src/screens/portfolio-holdings-migration-screen.test.tsx` | Desktop and UI Workflows | `6e5ee593` (2026-12-18T15:29:25+00:00) | 2 |
| `src/Meridian.Ui/dashboard/src/screens/portfolio-holdings-migration-screen.tsx` | Desktop and UI Workflows | `6e5ee593` (2026-12-18T15:29:25+00:00) | 2 |
| `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ObligationAgenda.cs` | Desktop and UI Workflows | `61a5bef5` (2026-12-18T11:20:27-07:00) | 2 |
| `src/Meridian.Ui.Shared/Services/FinancialObligationAgendaComposer.cs` | Desktop and UI Workflows | `0f0c0516` (2026-12-18T11:20:17-07:00) | 4 |
| `src/Meridian.Ui/dashboard/src/screens/obligation-agenda-screen.tsx` | Desktop and UI Workflows | `77e43665` (2026-12-18T11:20:07-07:00) | 3 |
| `src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementRateShifts.cs` | Host and Composition | `64e0f37c` (2026-12-18T10:28:23-07:00) | 4 |
| `src/Meridian.Ui/dashboard/src/components/meridian/financial-arrangement-sensitivity-panel.tsx` | Desktop and UI Workflows | `790df780` (2026-12-18T10:27:50-07:00) | 2 |
| `src/Meridian.Ui.Shared/Services/StrategyRunReviewPacketService.cs` | Desktop and UI Workflows | `651a9fc8` (2026-12-18T09:27:58-07:00) | 31 |
| `src/Meridian.Ui/dashboard/src/components/meridian/period-comparison-panel.test.tsx` | Desktop and UI Workflows | `051e723a` (2026-12-18T06:24:09+00:00) | 29 |
| `src/Meridian.Ui/dashboard/src/screens/portfolio-screen.attribution-comparison.tsx` | Desktop and UI Workflows | `051e723a` (2026-12-18T06:24:09+00:00) | 29 |
| `src/Meridian.Ui/dashboard/scripts/e2e-attribution-history.mjs` | Desktop and UI Workflows | `051e723a` (2026-12-18T06:24:09+00:00) | 1 |
| `src/Meridian.Backtesting/README.md` | Backtesting and Strategy Analytics | `c4c2f7de` (2026-12-17T23:55:53+00:00) | 38 |
| `src/Meridian.Contracts/README.md` | Host and Composition | `c4c2f7de` (2026-12-17T23:55:53+00:00) | 38 |

