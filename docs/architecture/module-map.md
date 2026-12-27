# Module Map

**Status:** Active
**Owner:** Core Team
**Reviewed:** 2026-12-21

This map gives maintainers a quick layer-oriented view of Meridian.

The current [design charter](../product/meridian-design-document.md) covers financial operations,
strategy formulation and validation, order management, and governed strategy execution. These
objectives reuse the source owners below; naming them does not establish complete operator
coverage or release acceptance. Their additional delivery work is tracked under the
[expanded strategy and order-management objectives](../product/history/production-readiness-2026-11-14.md#expanded-strategy-and-order-management-objectives).

For complete product design document adaptation, use
[`design-document-adaptation.md`](design-document-adaptation.md). For the physical bounded-context
module structure, use [`design-module-conformance.md`](design-module-conformance.md). Together they
bridge design names such as `Meridian.FinancialOperations` to the current source projects listed
below.

## Runtime Flow

```mermaid
flowchart LR
  Setup["Consumer setup"] --> Launcher["Installed Meridian launcher"]
  Launcher -->|request and verified outcome| Supervisor["Lifecycle supervisor"]
  Supervisor -->|owns process and readiness| Host
  Supervisor --> Database["Dedicated PostgreSQL"]
  Supervisor -->|opens after verified readiness| Web
  Host["Meridian host and CLI"] --> UiShared["Shared workstation endpoints and read models (Ui.Shared)"]
  Host --> Application["Application workflows"]
  UiShared --> Application
  UiShared --> Execution["Execution and risk"]
  UiShared --> Reporting["Reporting and report packs"]
  UiShared --> Strategies["Strategies, backtesting and QuantScript"]
  Application --> Domain["Domain events and models"]
  Application --> Storage["Storage and WAL"]
  Application --> Providers["Provider adapters"]
  Application --> Ledger["Ledger and accounting records"]
  Application --> FinancialOperations["Financial Operations workflows"]
  Application --> Instruments["Instrument economics and projections"]
  Application --> ReferenceData["Reference-data catalogs and classification"]
  Application --> Identity["Identity and scoped access"]
  Web["Browser workstation"] -->|HTTP API| Host
  Wpf["WPF desktop shell"] --> UiServices["Shared UI services and API client (Ui.Services)"]
  UiServices --> UiShared
```

Arrows show who calls or composes whom. They match the compile-time project references
(re-checked 2026-12-08): `Meridian.Application` references no Execution, Risk, Strategies,
Reporting or UI project; those are reached through `Meridian.Ui.Shared` and the host. See
[Layer Boundary Rules](layer-boundaries.md#dependency-graph) for the full reference list.

## Layer Responsibilities

| Layer | Projects | Rule |
| --- | --- | --- |
| Host | `src/Meridian` | Compose services, expose CLI/API modes, and host workstation endpoints |
| Installed runtime | `src/Meridian.Launcher`, `src/Meridian.LifecycleSupervisor`, `src/Meridian.Setup` | Setup installs the payload; the launcher verifies the request-bound startup outcome; the supervisor owns host/database processes, readiness, and browser opening |
| Application | `src/Meridian.Application` | Coordinate workflows; keep UI and provider specifics out |
| Domain/Core/Contracts | `src/Meridian.Domain`, `src/Meridian.Core`, `src/Meridian.Contracts`, `src/Meridian.Contracts.Workflows` | Keep business and contract types UI-independent, including workstation, private-capital, reporting, and identity payloads consumed by multiple surfaces |
| Providers/Infrastructure | `src/Meridian.Infrastructure*`, `src/Meridian.ProviderSdk` | Isolate external API integration behind provider contracts |
| Storage | `src/Meridian.Storage`, `src/Meridian.Storage.Accounting` | Preserve WAL and atomic-write durability expectations |
| Execution/Risk | `src/Meridian.Execution*`, `src/Meridian.Risk`, `src/Meridian.Connectivity.Fix` | Own order lifecycle and broker gateways, paper/live controls, execution recovery, and pre-trade validation within their published contracts; `Connectivity.Fix` is a read-only QuickFIX/n drop copy that references only `Execution.Sdk` and never sends application messages |
| Accounting and Ledger | `src/Meridian.Ledger`, `src/Meridian.FSharp.Ledger` (F# kernels for other domains: `src/Meridian.FSharp`, `src/Meridian.FSharp.Trading`, `src/Meridian.FSharp.DirectLending.Aggregates`) | Own ledger behavior, private-capital fund-event reconstruction, capital-account subledger impact, treasury ledger metadata, and accounting-record boundaries |
| Financial Operations | `src/Meridian.FinancialOperations` | Own close, reconciliation, accounting-basis workflows, and preparation of governed ledger instructions |
| Instruments | `src/Meridian.Instruments` | Own instrument economics, Security Master-keyed Asset Operations, cash-flow projections, and factor-paydown projections |
| Pricing kernel | `src/Meridian.FSharp.Pricing` | Value options and dated cash flows from caller-supplied observations, terms and model choice; references only `Meridian.Contracts` and has no service, broker, clock or persistence dependency. Consumers include `Instruments`, `Backtesting.Sdk`, `Infrastructure` (synthetic provider), `Application`, `FSharp` and `FSharp.Trading` |
| Reference Data | `src/Meridian.ReferenceData` | Own asset-class/instrument-kind mapping, profile catalog contracts, and seeded approved asset-profile templates |
| Reporting | `src/Meridian.Reporting` | Own template-governance lifecycle and access policy, governed report-pack behavior, report-writer grids, filters, formulas, lineage, publication, restatement, and report-generation semantics |
| Reporting read models | `src/Meridian.Reporting.ReadModels` | Own leaf reporting and journal-backed readers over Contracts, Ledger, Reporting, and Storage.Accounting, with no UI, host, or provider implementation reference |
| Identity and Access | `src/Meridian.Identity` | Own sessions, role profiles, scoped access, fund/account traversal authorization, and company-scoped user account/profile state |
| Design modules | `src/Meridian.Audit`, `src/Meridian.Documents`, `src/Meridian.Entities`, `src/Meridian.PortfolioRecords`, `src/Meridian.Workflow`, `src/Meridian.DataIntegration`, `src/Meridian.Platform` | Physical bounded-context projects required by [design module conformance](design-module-conformance.md): audit evidence and hashes; retained documents and Evidence Vault quotas; organizations, funds, and entity hierarchy; portfolio records, holdings, and statement intake; workflow definitions and runbooks; scoped provider credentials and external GL wiring; and per-execution lease coordination. Each references only Contracts, Core, Storage, and a few named peers, never UI or host projects |
| Strategy/Backtesting | `src/Meridian.Strategies`, `src/Meridian.Backtesting*`, `src/Meridian.QuantScript`, `src/Meridian.QuantScript.Worker`, `src/Meridian.ProcessIsolation`, `src/Meridian.Optimization` | Keep strategy definitions, validation, run evidence, promotion, replay, and supported scripting reusable outside UI; the worker runs QuantScript in an isolated process whose tree `ProcessIsolation` bounds; `Optimization` wraps the HiGHS solver with explicit outcomes and independent verification and references no storage, ledger, or execution project |
| MCP and tooling | `src/Meridian.Mcp`, `src/Meridian.IbApi.SmokeStub` | Expose MCP tools, prompts, and resources without mixing MCP mechanics into application or UI code; the smoke stub stands in for the Interactive Brokers API in the adapter smoke build only |
| UI Shared | `src/Meridian.Ui.Services`, `src/Meridian.Ui.Shared`, `src/Meridian.Workstation.Abstractions` | Own workstation DTO projection and endpoint/read-model support for accounting configuration, private-capital drill-through, report packs, auth/session adapters, and shared browser/WPF workflows |
| UI Surfaces | `src/Meridian.Ui/dashboard`, `src/Meridian.Wpf` | Keep views thin; put state, labels, disabled reasons, and commands in view models |

## Feature composition and workflow projections

`ServiceCompositionRoot` pairs market-data registration modules with activation
predicates in one ordered plan. Configuration, coordination, storage and ledger
are unconditional. Other modules use the existing host switches. Startup checks
validate the final graph after registration. The [capability catalog](modularity-capabilities.md)
describes registrations without starting workers. Authorization and financial
readiness stay with the endpoint and the service that performs each action.

| Change | Owner and authority |
| --- | --- |
| Workflow or strategy version | [Explicit providers](modularity-registration.md) feed a validated action registry and exact strategy lookup. Use the [contract fixtures and template](../development/modularity-extensions.md) for extensions. |
| Reconciliation check | [Strategies](modularity-domain.md) orders normalized contributors. The run service retains history. [Storage capabilities](modularity-persistence.md) distinguish the two run stores from transactional break casework. |
| Statement file | [Financial Operations](modularity-ingestion.md) selects a parser and records its executed mapping. The workflow retains approval and commit. |
| Security Master | Application owns conflict policy, conditional command and refresh queue. Composition selects the vendor adapter. [Workstation readers](modularity-workspace.md) assemble the scoped view. |
| Bond and pricing | Instrument modules select calculated treatments. [Economic evidence](modularity-economics.md) pins the principal inputs, price freshness and comparison policies. |
| Workstation | `SecurityMasterWorkstationEndpoints` and `ReconciliationWorkstationEndpoints` map their own groups. [Browser and desktop](modularity-presentation.md) own selection and cancellation and display shared decisions. |
| Report and release | Reporting owns declared formats. Reporting.ReadModels projects downloads and shared grid checks. [Scheduling and distribution](modularity-reporting.md) check the retained release and lease before relay. |

Review [migration evidence and compatibility owners](modularity-migration.md)
before retiring an adapter. The [extension packaging decision](modularity-extension-decision.md)
records the conditions for an external publisher or a generator.

Within Financial Operations, `OperationsContinuityWorkflowService` owns governed transitions and
persistence coordination. Its internal `OperationsReviewedAutomationProjection` builds reviewed-
automation guidance and artifact DTOs from workflow state and evidence. The projection performs no
writes and grants no posting, approval, publication, or close authority.

## Boundary Checks

- The installed launcher accepts only `start` and `open`. Maintenance commands go directly
  to `Meridian.LifecycleSupervisor.exe`; keep process ownership and readiness checks in the supervisor.
- Only `Meridian`, `Meridian.Ui.Services`, `Meridian.Ui.Shared` and `Meridian.Wpf` may
  depend on UI projects or hosts. Check each configuration for cycles. The
  [modularity baseline](modularity-baseline.md) maps the five pilot workflows and
  documents the boundary tests and remaining vendor imports.
- `Meridian.Contracts`, `ProviderSdk`, `Domain`, `Core`, `Storage`, `Infrastructure`, `Ledger`,
  `Execution.Sdk` and the F# libraries must not reach `Meridian.Contracts.Workflows`, so a workflow
  contract can change without recompiling them.
- Browser workstation logic should prefer view-model/read-model seams instead of
  hardcoding workflow state in React components.
- Browser workstation work and WPF desktop workstation work are two active co-equal operator UI lanes over shared contracts; WPF's current focus is web-UI parity (`W8-WPF-PARITY-001`).
- Browser and WPF surfaces should consume shared DTOs, services, and route definitions for strategy, order, accounting, reporting, private-capital, and identity workflows instead of duplicating business rules.
- Security Master query, command, resolver and live-position adjustment contracts are owned by
  `Meridian.Contracts.SecurityMaster`. Execution and Backtesting have no Application project
  reference. Identity, trading parameters and corporate actions have narrow query interfaces;
  the aggregate query inherits them for existing callers. Application owns implementations and
  deprecated compatibility bridges, with no parallel query interface.
- Typed schedule generation lives in `src/Meridian.Contracts/SecurityMaster/Schedules/`;
  open-lot factor-paydown contracts live in `src/Meridian.Contracts/Accounting/Lots/`.
  `src/Meridian.Instruments/AssetOperations/FactorPaydownProjectionService.cs` projects the economics,
  and `src/Meridian.FinancialOperations/Ledger/FactorPaydownLotInstructionService.cs` prepares the
  ledger and lot instructions. Application composition registers this preparation service, but no
  operator route calls it yet; composition does not establish workstation activation.
- Design tokens and shared UI patterns should come from the Meridian Design
  System or local shared dashboard primitives, not one-off screen styling.
- A namespace does not always name its owning project. `src/Meridian.ProviderSdk` declares 29
  files in `Meridian.Infrastructure.*` namespaces, kept because plugin discovery and compiled
  provider plugins bind to those full type names; see the change rules in
  `src/Meridian.ProviderSdk/README.md`. Find a type's owner by its file path, not its namespace.

## OMS Runtime Ownership and Lifecycle

`OrderManagementSystem` implements `IOrderManagementLifecycle` through its internal
`OrderManagementLifecycleCoordinator`. Construction restores retained
identity evidence without starting background work. `StartAsync` starts gateway-report intake and
retained accounting-handoff replay once; order operations require startup. `StopAsync` closes
admission and shares the existing asynchronous disposal drain, including admitted operations and
accepted fills. Cancellation stops the caller's wait, while disposal still waits for the drain.
A stopped instance cannot restart.

`AddBrokerageExecution` registers the hosted lifecycle owner for the resolved `IOrderManager`.
Direct callers must start the OMS explicitly and await stop/disposal before releasing its gateway
or accounting dependencies.

Internal collaborators under `Meridian.Execution/OrderManagement` now own bounded parts of the
runtime. The facade retains public commands, live order state and sidecars, the shared broker-report
and pre-trade reservation gates, and command/risk-reservation/amendment/cancellation/kill-switch
coordination. The lifecycle coordinator owns operation and subscription admission, worker lifetime,
and the shared shutdown drain.

```mermaid
flowchart LR
  OMS["OMS command and lifecycle facade"] --> Lifecycle["OrderManagementLifecycleCoordinator"]
  OMS --> Policy["OrderAdmissionPolicy / OrderRiskSizingPolicy"]
  OMS --> Amendments["OrderAmendmentBook"]
  OMS --> Dispatch["OrderDispatchRegistry / BrokerOrderSweep"]
  OMS --> Approvals["OrderApprovalReservations"]
  OMS --> Recovery["OrderBrokerIdentityIndex / BrokerageOrderRecoveryJournal"]
  OMS --> Fills["OrderFillProcessor"]
  Fills --> Context["OrderFillContext: read-only state access"]
  Fills --> Accounting["AccountingHandoffCoordinator"]
  Fills --> Reports["ExecutionReportHub"]
  Fills --> Audit["OrderExecutionAudit / OrderAuditMetadata"]
  Reports --> Failure["ExecutionFailureState"]
  Lifecycle --> Failure
  OMS --> Failure
  OMS --> Audit
```

The amendment book owns pending attempts, restored provenance, broker outcome evidence, and
exposure projections over the live order view. The facade applies its prepared transitions and
removes resolved attempts after fill processing succeeds. The dispatch registry owns in-flight
submission leases and bounded waits for a sweep's initial dispatch snapshot. The broker sweep
owns broker-book snapshots, cancellation-ID matching, residual cancellations, and their audit
evidence; tracked cancellations, concurrency, and final sweep outcomes stay with the facade.
Approval reservations own parked client identities and their escalation checks, rearming, and
withdrawal; the facade retains order/session effects and risk-capacity settlement.

The recovery journal owns durable checkpoints, permanent dispatched identities, tombstones, and
the recovery-version lock; the identity index owns active broker IDs and replacement aliases.
The fill processor owns progress and pending exposure while reading order ownership/sizing
through `OrderFillContext`. Accounting acceptance and replay belong to the handoff coordinator;
subscriber delivery and observer publication belong to the report hub. Admission and delivery
share the first terminal consumer failure. Audit helpers consume explicit snapshots.

The facade's shared report gate still protects live reports, recovery, amendment resolution, and
retention. Recovery checkpoint evidence still reads the pending flag and snapshot separately
inside the journal lock. The journal's guarded compaction persists the tombstone and performs
expected-state removal under one recovery lock; the facade then removes sidecars. Existing APIs,
persistence formats, alias and fill identity rules, and shutdown drain semantics are preserved.
Fill effects retain their order: portfolio application, accounting acceptance, session persistence,
authoritative delivery, then observer publication. These scoped ownership boundaries retain command
coordination in the facade. See the
[execution module README](../../src/Meridian.Execution/README.md#oms-ownership) for the detailed map.

## Operational Record Boundaries

The W1-W5 operational-record baseline establishes data confidence, retained evidence,
reconciliation, approvals, accounting, multi-asset coverage, and governed reporting invariants.
It is not a ceiling on the charter's strategy and OMS objectives. Shared ownership connects those
workflows without merging strategy intent, broker observations, portfolio projections, and posted
accounting into a competing source of truth:

- `src/Meridian.Contracts` declares shared workstation, ledger, private-capital, report-pack, report-writer, and identity-facing payloads and routes.
- `src/Meridian.Strategies` owns strategy definitions, scoped run history, promotion records, and strategy read services; supported evaluation and runtime behavior use the existing Backtesting and QuantScript seams.
- `src/Meridian.Execution` owns order commands, lifecycle, broker observations, recovery, and fill handoff through the OMS boundary above; `src/Meridian.Risk` owns pre-trade risk policy. A requested action or an accepted strategy result is not a broker confirmation or ledger posting.
  Execution also composes the enforced pre-trade rules (`PreTradeRisk/AddPreTradeRiskRules`) from host-supplied threshold, position and broker seams, so a headless host needs no UI assembly for pre-trade risk. `tests/Meridian.Tests/Architecture/ExecutionOwnedRecordWriteBoundaryTests.cs` fails when Strategies or Ui.Shared gains a direct write to an execution-owned record store; the writers that predate it are listed there as a shrinking ratchet.
- `src/Meridian.Ledger` reconstructs posted private-capital fund-event ledger state, capital-account subledger impact, treasury context, and period/report handoff metadata.
- `src/Meridian.FinancialOperations` owns accounting-close, reconciliation, accounting-record, approval, casework, and close-workflow semantics that coordinate ledger evidence into operational records.
- `src/Meridian.Reporting` renders governed report packs and no-code report-writer grids with saved filters, formulas, filtered-input counts, and lineage.
- `src/Meridian.Ui.Shared` adapts those source-owned services into endpoint/read-model support for the browser workstation and WPF shell.
- `src/Meridian.Workstation.Abstractions` holds the ASP.NET-free seams (workstation DTOs, the tenant-context interface, shared JSON contexts) that domain services and the WPF host use without the web stack; see `docs/engineering/plans/ui-shared-decomposition-plan.md`.
- External GL and provider systems remain evidence inputs where configured; Meridian-owned ledger records, retained evidence, approvals, and report outputs are the operational record surface.
- Storage journal records, UI projections, report-pack links, and workflow records are intentionally separate persistence or presentation surfaces. They may carry source-owned identifiers, evidence links, state labels, and DTO snapshots, but they must not redefine posting rules, trial-balance math, close-readiness gates, reconciliation classifications, or accounting approval semantics outside `src/Meridian.Ledger` and `src/Meridian.FinancialOperations`.
- Stated exception: `src/Meridian.Storage/Ledger/AccountingPostingCommandValidator.cs` enforces posting-command integrity at the durable append boundary, and it stays in Storage on purpose. `PostgresLedgerJournalStore` and `GovernedLedgerPostingTarget` call it before appending, so the checks run even when a caller bypasses Financial Operations. It validates the store's own write envelope (`LedgerJournalEntryWrite`): command identity and idempotency, reviewer approval state, data provenance, asset-accounting evidence, correction lineage, book context, and line dimensions. Its inputs are `Meridian.Contracts` DTOs and `Meridian.Ledger` types, and it refuses with `LedgerValidationException`. It is a fail-closed guard, not a second owner of accounting semantics: journal construction, balancing, policy selection, and approval workflow stay in `src/Meridian.Ledger` and `src/Meridian.FinancialOperations`, and new posting rules belong there first. See `event-accounting-architecture.md` ("Durable write validation").
- New accounting-like models outside the ledger or Financial Operations owners must be projection-, persistence-, reporting-, or workflow-specific, and named for that role, so reviewers can distinguish intentional boundary surfaces from duplicated accounting semantics. `tests/Meridian.Tests/Architecture/AccountingSemanticsBoundaryTests.cs` enforces one such boundary today (private-capital semantic builders must not be defined in `src/Meridian.Ui.Shared`); it is a deny-list for that case, not a general allowlist, so extend it when a new boundary needs a test.

The [strategy, order, and execution dictionary](../domain/strategy-order-execution.md) defines the
shared business meanings. Current run/account/readiness admission and runtime-isolation limits
remain in force. A broader operator-directed order path needs its own reviewed authority contract;
it cannot manufacture a strategy run or bypass promotion, credential, risk, or live-control gates.

## Fund Structure Service Refactor Boundaries (Staged Migration)

- `IFundStructureService` remains the caller-facing application contract for UI/API layers.
- Command handling and workflow orchestration stay in `InMemoryFundStructureService` and `PostgresFundStructureService` so existing endpoint behavior and method contracts remain stable during migration.
- `FundStructureProjector` owns the shared, pure organization graph, legacy fund graph, advisory, fund operating, and accounting projections. Each service supplies a captured structure snapshot, authorized accounts, explicit effective time, and resolved shared-data metadata; the projector does not perform I/O or mutate state.
- Persistence concerns are now isolated behind `IFundStructureStateStore` with adapters:
  - `JsonFileFundStructureStateStore` for durable local snapshots.
  - `InMemoryFundStructureStateStore` for test/dev ephemeral state.
- Validation/policy rules that do not require storage are owned by `IFundStructurePolicyService` (`FundStructurePolicyService`) so PostgreSQL-backed services can reuse identical domain checks.
- During PostgreSQL adoption, new persistence adapters should implement dedicated persistence ports and be injected into orchestration services rather than embedding storage calls inside domain rule paths.

### Method Category Map (Current Fund Structure Services)

- `IFundStructureService`
  - Creation commands: `CreateOrganizationAsync`, `CreateBusinessAsync`, `CreateClientAsync`, `CreateFundAsync`, `CreateSleeveAsync`, `CreateVehicleAsync`, `CreateLegalEntityAsync`, `CreateInvestmentPortfolioAsync`.
  - Ownership lifecycle commands: `LinkNodesAsync`, `UpdateOwnershipLinkAsync`, `ExpireOwnershipLinkAsync`, `ReplaceOwnershipLinkAsync`, `ValidateOwnershipGraphAsync`.
  - Assignment commands: `AssignNodeAsync`.
  - Query projection: `GetOrganizationStructureAsync`, `GetFundStructureGraphAsync`, `GetAdvisoryViewAsync`, `GetFundOperatingViewAsync`, `GetAccountingViewAsync`, `GetCashFlowViewAsync`.
- `InMemoryFundStructureService`
  - Command handling: implements the full `IFundStructureService` creation, ownership lifecycle, validation, and assignment surface.
  - Query projection: delegates organization graph, legacy fund graph, advisory, fund operating, and accounting views to `FundStructureProjector`; delegates cash-flow orchestration to `FundStructureCashFlowReadService` with captured structure, visible accounts, shared metadata, and explicit effective time.
  - Validation/policy: delegates pure portfolio-parent rules to `IFundStructurePolicyService`; owns existence checks, ownership-link lifecycle checks, and cycle validation.
  - Workflow orchestration: parent-link creation, ownership projection rebuilds after link lifecycle changes, shared-data synchronization, cross-service composition with account/security-master services.
  - Storage concerns: snapshot capture/load/save via `IFundStructureStateStore`, including updated, expired, and replacement ownership links.
- `PostgresFundStructureService`
  - Command handling: implements the same `IFundStructureService` creation, ownership lifecycle, validation, and assignment surface over `IFundStructureStore`.
  - Query projection: delegates the same graph, advisory, fund operating, and accounting views to `FundStructureProjector` after loading and tenant filtering; cash-flow views use `FundStructureCashFlowReadService` with the same tenant-filtered account boundary, without constructing an in-memory command service.
  - Validation/policy: reuses `FundStructurePolicyService` for pure rules and service-local ownership existence/cycle validation for persisted links.
  - Workflow orchestration: loads a mutable snapshot, applies lifecycle mutations, rebuilds ownership projections, and upserts changed rows through the store.
  - Storage concerns: persists organizations, businesses, clients, funds, sleeves, vehicles, entities, portfolios, ownership links, and assignments via `IFundStructureStore`.
- `InMemoryFundAccountService` (peer)
  - Command handling: account creation/update/deactivation and reconciliation write flows.
  - Query projection: account query/read methods and filtered projections.
  - Validation/policy: account status policy (`EnsureAllowed`) and request invariants.
  - Workflow orchestration: account lifecycle sequencing around reconciliation and synchronization state.
  - Storage concerns: snapshot capture/load/save and in-memory aggregate persistence.

## Shared outstanding-principal calculation

`Meridian.Application/SecurityMaster/CashFlow/SecurityPrincipalBalance.cs` owns the
opening outstanding face used by calculated cash flows and quoted-price valuation.
Dated factors absorb principal through their evidence date; later completed principal
payments reduce the balance. Future-dated scalar factors do not price an earlier date,
and an undated current factor is not reduced twice. This calculation is separate from
posting a lot-factor paydown and does not activate its operator route.

## Review boundary extraction

Storage primitives no longer reference Ledger or Reporting. `Meridian.Storage.Accounting` owns
business PostgreSQL adapters and composes those owners with Storage. Risk references execution SDK
authorities; concrete controls, approval queues and audit services are supplied by the host. Risk
also references Storage for the write-once hypothetical stress-run store (`Risk/Scenarios`); its
account baselines come from the host through `IMarginStressBaselineSource`.
Strategies and FinancialOperations do not reference the provider Infrastructure assembly.
See [review boundary extractions](review-boundary-extractions.md) for source and binary compatibility.
