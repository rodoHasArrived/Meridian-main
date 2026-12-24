# Meridian AI Repo Navigation

> Auto-generated on 2026-12-24T23:17:27Z by `build/scripts/docs/generate-ai-navigation.py`. Do not edit manually.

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
| Security Master, identifiers, and corporate actions | `Meridian.Application`, `Meridian.Contracts`, `Meridian.Storage`, `src/Meridian.Application/SecurityMaster`, `src/Meridian.Contracts/SecurityMaster`, `src/Meridian.Storage/SecurityMaster` | `docs/domain/security.md`, `docs/domain/corporate-action-case.md`, `docs/domain/security-asset-pack-admission.md` |
| Direct lending servicing, accruals, and facilities | `Meridian.FSharp.DirectLending.Aggregates`, `Meridian.Application`, `Meridian.Contracts`, `Meridian.Storage`, `src/Meridian.Application/DirectLending`, `src/Meridian.Contracts/DirectLending`, `src/Meridian.Storage/DirectLending`, `src/Meridian.FSharp.DirectLending.Aggregates` | `src/Meridian.FSharp.DirectLending.Aggregates/README.md`, `docs/operators/cash-and-collateral.md`, `docs/ai/context/accounting-context.md` |
| GitHub Actions, the quality gate, and CI ratchets |  | `docs/engineering/ci-cd-optimization.md`, `docs/ai/claude/CLAUDE.actions.md`, `docs/ai/ai-known-errors.md` |
| Documentation, generated docs, and AI guidance |  | `docs/README.md`, `docs/documentation-ownership.md`, `docs/engineering/generated-output-delivery.md` |
| Writing and repairing tests |  | `docs/ai/claude/CLAUDE.testing.md`, `docs/ai/ai-known-errors.md` |
| Accounting preparation, reconciliation, and close | `Meridian.FinancialOperations`, `Meridian.Storage.Accounting`, `Meridian.Ledger` | `src/Meridian.FinancialOperations/README.md`, `src/Meridian.Storage.Accounting/README.md`, `docs/ai/context/accounting-context.md` |
| Instrument economics, reference data, and cash-flow projections | `Meridian.Instruments`, `Meridian.ReferenceData` | `src/Meridian.Instruments/README.md`, `src/Meridian.ReferenceData/README.md`, `docs/domain/security.md` |
| Governed reporting, retained populations, and shared read models | `Meridian.Reporting`, `Meridian.Reporting.ReadModels`, `Meridian.Documents` | `src/Meridian.Reporting/README.md`, `src/Meridian.Reporting.ReadModels/README.md`, `src/Meridian.Documents/README.md` |
| Portfolio records, positions, and account snapshots | `Meridian.PortfolioRecords` | `src/Meridian.PortfolioRecords/README.md`, `docs/domain/brokerage-account-snapshot.md`, `docs/domain/account-and-book-scopes.md` |
| Fund structure, legal entities, and scoped access | `Meridian.Entities`, `Meridian.Identity` | `src/Meridian.Entities/README.md`, `src/Meridian.Identity/README.md`, `docs/domain/account-and-book-scopes.md` |
| Audit evidence, compliance checks, and retained lineage | `Meridian.Audit` | `src/Meridian.Audit/README.md`, `docs/domain/operational-evidence-graph.md`, `docs/domain/account-oversight-evidence.md` |
| Ingestion, canonicalization, and data quality | `Meridian.DataIntegration` | `src/Meridian.DataIntegration/README.md`, `docs/architecture/module-map.md` |
| Governed optimization, allocation, and lot relief | `Meridian.Optimization` | `src/Meridian.Optimization/README.md`, `docs/architecture/module-map.md` |
| Operator workflows, runbooks, and environment design | `Meridian.Workflow` | `src/Meridian.Workflow/README.md`, `docs/architecture/module-map.md` |
| Platform runtime policy, scheduling, and coordination | `Meridian.Platform` | `src/Meridian.Platform/README.md`, `docs/architecture/module-map.md`, `docs/domain/business-day-calendar.md` |

## Subsystems

### Host and Composition

Runtime startup, application composition, shared contracts, and cross-cutting infrastructure.

- Projects: `Meridian`, `Meridian.Application`, `Meridian.Contracts`, `Meridian.Contracts.Workflows`, `Meridian.Core`, `Meridian.Launcher`, `Meridian.LifecycleSupervisor`, `Meridian.ProcessIsolation`, `Meridian.Setup`
- Entrypoints: `src/Meridian.Application/Composition`, `src/Meridian.Application/Pipeline`, `src/Meridian.Contracts`, `src/Meridian.Contracts.Workflows/README.md`
- Key contracts: `src/Meridian.Application/Pipeline/EventPipeline.cs`, `src/Meridian.Contracts`, `src/Meridian.Contracts/Lifecycle`, `src/Meridian.Contracts/Operations`
- Common tasks: startup debugging, service composition, configuration, shared contracts
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `docs/reference/verified-operation-outcomes.md`

### Providers and Storage

Provider contracts, adapter implementations, storage catalog, WAL, and archival behavior.

- Projects: `Meridian.IbApi.SmokeStub`, `Meridian.Infrastructure`, `Meridian.ProviderSdk`, `Meridian.Storage`
- Entrypoints: `src/Meridian.IbApi.SmokeStub/IBApiSmokeStub.cs`, `src/Meridian.Infrastructure/Adapters`, `src/Meridian.ProviderSdk/IMarketDataClient.cs`, `src/Meridian.Storage/Archival`
- Key contracts: `src/Meridian.IbApi.SmokeStub/IBApiSmokeStub.cs`, `src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs`, `src/Meridian.ProviderSdk/IMarketDataClient.cs`, `src/Meridian.Storage/Archival/WriteAheadLog.cs`
- Common tasks: add provider, provider bug, storage regression, catalog query
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/claude/CLAUDE.providers.md`, `docs/ai/claude/CLAUDE.storage.md`

### Desktop and UI Workflows

WPF desktop shell, shared UI services, and browser-facing UI surfaces.

- Projects: `Meridian.Ui.Services`, `Meridian.Ui.Shared`, `Meridian.Workstation.Abstractions`, `Meridian.Wpf`, `Meridian.Ui.Dashboard`
- Entrypoints: `src/Meridian.Ui.Services`, `src/Meridian.Ui.Shared`, `src/Meridian.Ui/dashboard/package.json`, `src/Meridian.Ui/dashboard/src/app.tsx`
- Key contracts: `src/Meridian.Ui.Services`, `src/Meridian.Ui.Shared`, `src/Meridian.Ui/dashboard/package.json`, `src/Meridian.Ui/dashboard/src/main.tsx`
- Common tasks: wpf issue, viewmodel routing, workspace flow, ui polish
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `docs/engineering/plans/wpf-web-ui-alignment-plan.md`

### Backtesting and Strategy Analytics

Replay engine, backtesting SDK, and strategy analytics workflows.

- Projects: `Meridian.Backtesting`, `Meridian.Backtesting.Sdk`, `Meridian.QuantScript`, `Meridian.QuantScript.Worker`
- Entrypoints: `src/Meridian.Backtesting`, `src/Meridian.Backtesting.Sdk`, `src/Meridian.QuantScript`, `src/Meridian.QuantScript.Worker/Program.cs`
- Key contracts: `src/Meridian.Backtesting`, `src/Meridian.Backtesting.Sdk`, `src/Meridian.QuantScript`, `src/Meridian.QuantScript.Worker/Program.cs`
- Common tasks: backtesting bug, simulation, strategy analytics scripting
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`

### Execution, Risk, and Strategies

Order routing, gateways, risk rules, and strategy lifecycle management.

- Projects: `Meridian.Connectivity.Fix`, `Meridian.Execution`, `Meridian.Execution.Sdk`, `Meridian.Risk`, `Meridian.Strategies`
- Entrypoints: `src/Meridian.Connectivity.Fix/FixDropCopyEngine.cs`, `src/Meridian.Connectivity.Fix/FixExecutionReportAdmission.cs`, `src/Meridian.Execution.Sdk`, `src/Meridian.Execution/Interfaces`
- Key contracts: `src/Meridian.Connectivity.Fix/FixExecutionReportAdmission.cs`, `src/Meridian.Execution.Sdk`, `src/Meridian.Execution/Interfaces/IOrderGateway.cs`, `src/Meridian.Risk/IRiskRule.cs`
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

- Projects: `Meridian.Reporting`, `Meridian.Reporting.ReadModels`, `Meridian.Documents`
- Entrypoints: `src/Meridian.Documents/README.md`, `src/Meridian.Reporting.ReadModels/README.md`, `src/Meridian.Reporting/README.md`
- Key contracts: `src/Meridian.Documents`, `src/Meridian.Reporting`, `src/Meridian.Reporting.ReadModels`
- Common tasks: Governed reporting, retained populations, and shared read models
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Documents/README.md`

### Portfolio records, positions, and account snapshots

Find the owners of positions, holdings, account records, statement intake, and broker or margin snapshots. A broker-reported balance is not a reconciled balance, buying power is not available cash, and a missing value is not zero.

- Projects: `Meridian.PortfolioRecords`
- Entrypoints: `src/Meridian.PortfolioRecords/README.md`
- Key contracts: `src/Meridian.PortfolioRecords`
- Common tasks: Portfolio records, positions, and account snapshots
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.PortfolioRecords/README.md`

### Fund structure, legal entities, and scoped access

Trace organizations, funds, entities, and the identity, role, and session contracts that scope access to them. A signed-in operator is not thereby authorized for an account, and a permitted role does not approve an individual action.

- Projects: `Meridian.Entities`, `Meridian.Identity`
- Entrypoints: `src/Meridian.Entities/README.md`, `src/Meridian.Identity/README.md`
- Key contracts: `src/Meridian.Entities`, `src/Meridian.Identity`
- Common tasks: Fund structure, legal entities, and scoped access
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Entities/README.md`

### Audit evidence, compliance checks, and retained lineage

Find evidence packets, immutable audit hashes, compliance policy checks, and access-review records. Evidence records what happened; reading or exporting it approves nothing.

- Projects: `Meridian.Audit`
- Entrypoints: `src/Meridian.Audit/README.md`
- Key contracts: `src/Meridian.Audit`
- Common tasks: Audit evidence, compliance checks, and retained lineage
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Audit/README.md`

### Ingestion, canonicalization, and data quality

Trace ETL jobs, event canonicalization, historical market-data queries, and data-quality and SLA monitoring. Keep the time data became available separate from the time it describes, and report a gap as a gap.

- Projects: `Meridian.DataIntegration`
- Entrypoints: `src/Meridian.DataIntegration/README.md`
- Key contracts: `src/Meridian.DataIntegration`
- Common tasks: Ingestion, canonicalization, and data quality
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.DataIntegration/README.md`

### Governed optimization, allocation, and lot relief

Use for the HiGHS-backed optimizer, portfolio construction, cash-flow matching, and tax-lot relief. An optimal solution is a proposal; it is not an order and carries no authority to trade.

- Projects: `Meridian.Optimization`
- Entrypoints: `src/Meridian.Optimization/README.md`
- Key contracts: `src/Meridian.Optimization`
- Common tasks: Governed optimization, allocation, and lot relief
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Optimization/README.md`

### Operator workflows, runbooks, and environment design

Find workflow definitions, operator actions, presets, and runbook execution. A runbook step being available does not mean the operator may take it.

- Projects: `Meridian.Workflow`
- Entrypoints: `src/Meridian.Workflow/README.md`
- Key contracts: `src/Meridian.Workflow`
- Common tasks: Operator workflows, runbooks, and environment design
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Workflow/README.md`

### Platform runtime policy, scheduling, and coordination

Use for runtime mode resolution, operational scheduling and trading-calendar policy, cluster leases, and coordinator election.

- Projects: `Meridian.Platform`
- Entrypoints: `src/Meridian.Platform/README.md`
- Key contracts: `src/Meridian.Platform`
- Common tasks: Platform runtime policy, scheduling, and coordination
- Related docs: `docs/ai/README.md`, `docs/ai/ai-known-errors.md`, `docs/ai/navigation/README.md`, `src/Meridian.Platform/README.md`

## Project Index

Every project under `src/` (50) and `tests/` (22). Subsystem routing above covers curated seeds and selected registry-backed financial owners.

### Source projects

| Project | Path | Subsystem |
|---|---|---|
| `Meridian` | `src/Meridian` | `host-shell` |
| `Meridian.Application` | `src/Meridian.Application` | `host-shell` |
| `Meridian.Audit` | `src/Meridian.Audit` | `audit-evidence` |
| `Meridian.Backtesting` | `src/Meridian.Backtesting` | `backtesting-research` |
| `Meridian.Backtesting.Sdk` | `src/Meridian.Backtesting.Sdk` | `backtesting-research` |
| `Meridian.Connectivity.Fix` | `src/Meridian.Connectivity.Fix` | `execution-risk` |
| `Meridian.Contracts` | `src/Meridian.Contracts` | `host-shell` |
| `Meridian.Contracts.Workflows` | `src/Meridian.Contracts.Workflows` | `host-shell` |
| `Meridian.Core` | `src/Meridian.Core` | `host-shell` |
| `Meridian.DataIntegration` | `src/Meridian.DataIntegration` | `data-integration` |
| `Meridian.Documents` | `src/Meridian.Documents` | `governed-reporting` |
| `Meridian.Domain` | `src/Meridian.Domain` | `domain-ledger-fsharp` |
| `Meridian.Entities` | `src/Meridian.Entities` | `entities-identity` |
| `Meridian.Execution` | `src/Meridian.Execution` | `execution-risk` |
| `Meridian.Execution.Sdk` | `src/Meridian.Execution.Sdk` | `execution-risk` |
| `Meridian.FSharp` | `src/Meridian.FSharp` | `domain-ledger-fsharp` |
| `Meridian.FSharp.DirectLending.Aggregates` | `src/Meridian.FSharp.DirectLending.Aggregates` | `domain-ledger-fsharp` |
| `Meridian.FSharp.Ledger` | `src/Meridian.FSharp.Ledger` | `domain-ledger-fsharp` |
| `Meridian.FSharp.Pricing` | `src/Meridian.FSharp.Pricing` | `domain-ledger-fsharp` |
| `Meridian.FSharp.Trading` | `src/Meridian.FSharp.Trading` | `domain-ledger-fsharp` |
| `Meridian.FinancialOperations` | `src/Meridian.FinancialOperations` | `accounting-operations` |
| `Meridian.IbApi.SmokeStub` | `src/Meridian.IbApi.SmokeStub` | `providers-data` |
| `Meridian.Identity` | `src/Meridian.Identity` | `entities-identity` |
| `Meridian.Infrastructure` | `src/Meridian.Infrastructure` | `providers-data` |
| `Meridian.Instruments` | `src/Meridian.Instruments` | `instrument-economics` |
| `Meridian.Launcher` | `src/Meridian.Launcher` | `host-shell` |
| `Meridian.Ledger` | `src/Meridian.Ledger` | `domain-ledger-fsharp` |
| `Meridian.LifecycleSupervisor` | `src/Meridian.LifecycleSupervisor` | `host-shell` |
| `Meridian.Mcp` | `src/Meridian.Mcp` | `mcp-integration` |
| `Meridian.Optimization` | `src/Meridian.Optimization` | `portfolio-optimization` |
| `Meridian.Platform` | `src/Meridian.Platform` | `platform-runtime` |
| `Meridian.PortfolioRecords` | `src/Meridian.PortfolioRecords` | `portfolio-records` |
| `Meridian.ProcessIsolation` | `src/Meridian.ProcessIsolation` | `host-shell` |
| `Meridian.ProviderSdk` | `src/Meridian.ProviderSdk` | `providers-data` |
| `Meridian.QuantScript` | `src/Meridian.QuantScript` | `backtesting-research` |
| `Meridian.QuantScript.Worker` | `src/Meridian.QuantScript.Worker` | `backtesting-research` |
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
| `Meridian.Workflow` | `src/Meridian.Workflow` | `operator-workflows` |
| `Meridian.Workstation.Abstractions` | `src/Meridian.Workstation.Abstractions` | `workstation-ui` |
| `Meridian.Wpf` | `src/Meridian.Wpf` | `workstation-ui` |
| `Meridian.Ui.Dashboard` | `src/Meridian.Ui/dashboard` | `workstation-ui` |

### Test projects

| Project | Path | Covers |
|---|---|---|
| `Meridian.Backtesting.Tests` | `tests/Meridian.Backtesting.Tests` | `Meridian.Backtesting`, `Meridian.Backtesting.Sdk`, `Meridian.Infrastructure` |
| `Meridian.Connectivity.Fix.Tests` | `tests/Meridian.Connectivity.Fix.Tests` | `Meridian.Connectivity.Fix` |
| `Meridian.Contracts.UnitTests` | `tests/Meridian.Contracts.UnitTests` | `Meridian.Contracts`, `Meridian.Contracts.Workflows` |
| `Meridian.Core.UnitTests` | `tests/Meridian.Core.UnitTests` | `Meridian.Core` |
| `Meridian.Demo.Tests` | `tests/Meridian.Demo.Tests` | `Meridian` |
| `Meridian.DesignModules.Tests` | `tests/Meridian.DesignModules.Tests` | `Meridian.Audit`, `Meridian.DataIntegration`, `Meridian.Documents`, `Meridian.Entities`, `Meridian.FinancialOperations`, `Meridian.Identity`, `Meridian.Instruments`, `Meridian.Platform`, `Meridian.PortfolioRecords`, `Meridian.ReferenceData`, `Meridian.Reporting`, `Meridian.Workflow` |
| `Meridian.DirectLending.Tests` | `tests/Meridian.DirectLending.Tests` | `Meridian.Application`, `Meridian.Contracts`, `Meridian.Storage`, `Meridian.Storage.Accounting` |
| `Meridian.Execution.Tests` | `tests/Meridian.Execution.Tests` | `Meridian.Application`, `Meridian.Backtesting`, `Meridian.Core`, `Meridian.Domain`, `Meridian.Execution`, `Meridian.Execution.Sdk`, `Meridian.FinancialOperations`, `Meridian.Identity`, `Meridian.Infrastructure`, `Meridian.Ledger`, `Meridian.Reporting`, `Meridian.Risk`, `Meridian.Storage`, `Meridian.Storage.Accounting` |
| `Meridian.FSharp.Tests` | `tests/Meridian.FSharp.Tests` | `Meridian.Application`, `Meridian.Backtesting.Sdk`, `Meridian.Contracts`, `Meridian.Execution.Sdk`, `Meridian.FSharp`, `Meridian.FSharp.DirectLending.Aggregates`, `Meridian.FSharp.Ledger`, `Meridian.FSharp.Trading`, `Meridian.Identity`, `Meridian.Ledger` |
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
| `Meridian.Application` | `Meridian.Contracts.Workflows` | Meridian.Application references Meridian.Contracts.Workflows directly via project reference. |
| `Meridian.Application` | `Meridian.Core` | Meridian.Application references Meridian.Core directly via project reference. |
| `Meridian.Application` | `Meridian.DataIntegration` | Meridian.Application references Meridian.DataIntegration directly via project reference. |

## What Changed Recently

Recent source-file activity from the last 14 days.

| File | Subsystem | Last commit | Touches |
|---|---|---|---|
| `src/Meridian.Application/Meridian.Application.csproj` | Host and Composition | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 27 |
| `src/Meridian.Contracts/Meridian.Contracts.csproj` | Host and Composition | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 26 |
| `src/Meridian.Ui.Shared/Meridian.Ui.Shared.csproj` | Desktop and UI Workflows | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 26 |
| `src/Meridian.Wpf/Meridian.Wpf.csproj` | Desktop and UI Workflows | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 26 |
| `src/README.md` | Unmapped | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 26 |
| `src/Meridian.Entities/Meridian.Entities.csproj` | Fund structure, legal entities, and scoped access | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 25 |
| `src/Meridian.FinancialOperations/Meridian.FinancialOperations.csproj` | Accounting preparation, reconciliation, and close | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 25 |
| `src/Meridian.Reporting.ReadModels/Meridian.Reporting.ReadModels.csproj` | Governed reporting, retained populations, and shared read models | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 25 |
| `src/Meridian.Reporting/Meridian.Reporting.csproj` | Governed reporting, retained populations, and shared read models | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 25 |
| `src/Meridian.Storage.Accounting/Meridian.Storage.Accounting.csproj` | Accounting preparation, reconciliation, and close | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 25 |
| `src/Meridian.Ui.Services/Meridian.Ui.Services.csproj` | Desktop and UI Workflows | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 25 |
| `src/Meridian.Contracts.Workflows/Meridian.Contracts.Workflows.csproj` | Host and Composition | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 1 |
| `src/Meridian.Contracts.Workflows/README.md` | Host and Composition | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 1 |
| `src/Meridian.Contracts/WorkflowContractSources.props` | Host and Composition | `ac3ba4fae` (2026-12-24T22:29:07+00:00) | 1 |
| `src/Meridian.Storage/FundAccounts/PostgresFundAccountStore.cs` | Providers and Storage | `d80450607` (2026-12-24T18:01:21+00:00) | 28 |

