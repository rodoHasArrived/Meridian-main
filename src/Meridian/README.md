---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-HOST
path: src/Meridian
status: active
owner_lane: Runtime Host
last_reviewed: 2026-11-17
---

# src/Meridian

The hosted Alpaca and Interactive Brokers sync wrappers expose the gateway's environment
to the scoped account reader. A registered wrapper provides no account entitlement. An IB
sync requires a verified session before its environment can be established.

Use [offline decision studies](../../docs/examples/decision-studies/README.md) to run
`--decision-study <file.json>` without starting a workspace. The host validates JSON and
delegates the calculations to Meridian.Strategies.

The live market-event tap snapshots the cached data-quality assessment when updating each trade,
quote or historical-bar observation used by paper matching. Provider/event identity, assessment
window, calculation time and threshold follow that observation; posting never retrieves a newer
assessment. Out-of-window or missing assessments remain unassessed. Historical live observations
retain their backfill revision reference without claiming repair status from a receipt that may
still await publication. This metadata does not expand execution or posting authority.

Enabled trade-fill ledger composition also supplies the scope-bound paper financing source
outbox and governed posting target. The human administrator assessment route uses that same
book/period authority; absent scope binding or unresolved source delivery fails closed.
With `Execution:TradeFillLedgerPosting:Store=File`, the host instead composes a scope-bound
`FileTradeFillLedgerJournalStore` under `{DataRoot}/execution/trade-fill-ledger/file-ledger/`,
skips the Postgres connection requirement, and registers no paper financing posting service (the
financing endpoints return 503). It verifies that journal before `StartAsync`, and a broken chain
or a missing or mismatched envelope stops startup. In both modes the host checks the scope's
recorded backend before opening its handoff store, refuses a `Store` switch for an existing scope,
and registers the posting context so paper sessions bind to it without financing.
Shared workstation composition owns optional daily reconciliation and scheduled mark-reversal
draft preparation. These workers retain the ordinary tenant, period and approval controls.

`UiServer` paper composition registers `IOrderGateway` as a read-only view over the OMS paper `IExecutionGateway` (no second paper simulator). The optional StockSharp gateway no longer registers placeholder account-catalog, portfolio or activity sync adapters; the runtime surface reports those as missing.

The opt-in canonical fill-accounting host mode uses a distinct v2 handoff partition, the shared
durable journal/lot store, and exact operator-delegated synthetic posting authority. It never
creates a book implicitly or enables a live account. Required chart/policy/security services must
be available before the v2 consumer starts; legacy handoffs keep their existing replay path.
Accounting reconciliation and general-ledger interchange reuse the same shared API/service graph.

The browser host can compose the Alpaca brokerage execution portfolio. `BrokeragePortfolioState`
projects broker observations for the existing portfolio and position-tracker consumers; mandatory
account synchronization and readiness gates reject missing, stale or inconsistent authority.
The actual host OMS receives a durable broker-order recovery store, bound to verified broker
account and environment, and the explicit recovery action establishes the selected connection.
Legacy execution reads and Trading projections require the owning account's scoped permission.

Consumer releases start this host through the persistent per-user lifecycle supervisor; the
installed launcher is a thin shim. The supervisor owns dynamic loopback-port selection, the
dedicated database and host process identities, data-root separation, readiness polling, shutdown
deadlines, session receipts, and browser launch. The host owns its cooperative drain and flush
sequence. Direct host commands remain developer/operator surfaces, not end-user installation
instructions. The `data-root` readiness check fails when the data root is missing and reports
Degraded, without leaving service, when its volume has less than 2 GiB free.

## Purpose

Meridian host is the application host, CLI entrypoint, and runtime composition root.

## Layer responsibility

This module owns process startup, dependency-injection composition, configuration bootstrap, CLI
routing, local workstation API hosting, and the remote API host boundary. Keep startup orchestration
and process-host concerns isolated from domain and application logic.

## Key folders and files

- `Meridian.csproj` - primary host project.
- `Program.cs` and host startup files - runtime composition and CLI entry.
- `Properties/` - launch and host metadata.

## Important workflows

The live event tap receives an observation only after primary publication succeeds. It updates
or retires the price and evidence for a corrected or cancelled last trade without another fill
evaluation. Cross-feed quote withdrawals obey source time. The Lean trade adapter uses the
effective decimal quantity. A rejected amendment or quote can withdraw an executable price without
producing a strategy event, fill evaluation or replacement mark.

`DemoWorkspaceCli` preserves saved validation profiles and their audit entries in the isolated
`appsettings.demo.json` when reopening a seeded workspace.

The browser host passes the shared equity session policy, operational journal, quote source and instrument coverage source into its OMS. This is the same admission/retention path used by the execution service registrations. `UiServer` composes the OMS through `OrderManagementSystemFactory` (`HostedWorkstation`), which requires the risk validator, portfolio state and OMS options and wires paper-session persistence and the strategy-run authority source. Read-only shared-host compositions leave execution workers dormant when no gateway is registered. See [execution workflows](../../docs/engineering/execution-workflows.md).

Versioned Designer paper composition resolves the retained scoped design and exact promotion
review through `DesignerPaperExecution`, then routes typed OMS intents into that run's prepared
durable session. Strategy observations read only that session's native account receipt and
defensive marked portfolio; final metrics are captured after fill draining and before verified
session closure. The host's aggregate paper book does not supply the run's cash or holdings.
Retained simulated handoffs do not become canonical postings through this bounded execution path.

`UiServer` invokes Application's shared `DatabaseStartupPlan` before its existing optional reporting
migration gate and before starting hosted services. It retains its successful-readiness cache,
serialized lifecycle operations, and retry after a pre-host migration failure. Desktop child
`HostStartup` graphs do not repeat the parent's database migrations. The shared plan validates
module prerequisites before running the established sequential initialization order.

While that work runs, `EndpointWarmup` builds the mapped endpoints in the background. ASP.NET Core
otherwise builds all of them inside the first request, which took about 3 seconds. It uses at most half
the processors, is skipped on a single processor, and is stopped before the service graph is disposed. A
failure is logged and leaves the first request to build the endpoints as before. Map every route before
`StartAsync`: conventions cannot be added once an endpoint has been built.

Use this module when changing host startup, CLI routing, runtime hosting, configuration bootstrap,
local workstation API process behavior, or production API binding policy.

`ApiHost` configuration separates local workstation hosting from remote API deployment. The default
`LocalWorkstation` posture preserves `http://localhost:8080` and host-served `/workstation` assets.
Required-auth production startup permits HTTP only when every `LocalWorkstation` binding is
loopback. `ProductionApi` is the remote service posture for browser and WPF workstations; it rejects
non-HTTPS bindings unless
`AllowInsecureTransportForReverseProxy` is explicitly enabled for a trusted TLS-terminating proxy.
`AllowedOrigins` declares browser workstation origins that may call the API when the UI is deployed
separately from the service.

Host authentication startup uses Identity's strict `AuthenticationModeResolver`, including packaged
and customer-build defaults. Unknown modes refuse startup before Development/Test or transport
exemptions are considered. The host retains session and lockout state under `DataRoot/identity`;
all instances sharing that state observe revocation without restarting.

Hosted brokerage composition registers concrete Alpaca, Interactive Brokers, and Robinhood gateways
by keyed runtime ID (`alpaca`, `ibkr`, `robinhood`), retains `ib` as an Interactive Brokers
compatibility alias, and registers StockSharp only when the connector runtime type is present.
Robinhood read-only synchronization resolves its access token from the shared host configuration
for every request, so OAuth connect, rotation, and revocation affect already-resolved adapters.
`HostedBrokerageGatewayRuntimeSurfaceCatalog` reports the hosted registration surface for Alpaca,
Interactive Brokers, the `ib` compatibility alias, Robinhood, and optional
StockSharp: concrete gateway type, declared gateway id, runtime-key match status,
account/portfolio/activity sync support, order-modification and partial-fill capability, supported
asset classes, validation issues, and missing-runtime notes. This is offline DI/runtime surface
validation; it does not connect to live broker APIs or prove credentialed trading readiness. Do not
add placeholder StockSharp services when the connector package is absent. Host order routing remains
paper-first by default: brokerage
execution resolves to paper gateways unless live execution is explicitly enabled, and Paper -> Live
promotion claims must be tied to execution-governance audit or manual-override evidence before they
are presented as readiness evidence. The host registers the paper futures daily settlement job
(`AddPaperFuturesSettlement`) beside the paper sessions; it is off unless
`PaperTrading:FuturesSettlement:Enabled` is true.

`UiServer` delegates workstation accounting and reconciliation adapter registration to
`AddWorkstationSharedServices`. Statement reconciliation endpoints therefore use the shared
Financial Operations-backed `IReconciliationApiService` adapter instead of a host-local override,
so browser and desktop composition resolve the same statement-run, break, case, and queue-status
projection path.

The workstation deployment-health projection treats governed reporting as independently
fail-closed. It reports ready only when durable governance, release consistency, casework evidence,
certified artifacts, scheduling, client-document packaging, active delivery workers, and delivery
receipts share the configured reporting authority.

`UiServer.StartAsync` is the cancellable startup boundary for database migrations and one-time
legacy imports. The parent workstation host owns all configured domain database initialization,
while desktop child hosts omit that duplicate initializer. Construction, failed start, stop, and
disposal retain exact ownership: partially built applications and owned lifecycle controls are
cleaned up, startup/stop/disposal operations cannot dispose the service graph underneath one
another, and concurrent disposal callers await one idempotent cleanup operation. A failure after
application start begins triggers bounded stop cleanup without replacing the original failure; that
single-start instance then rejects unsafe retries and must be disposed. Shared operational endpoints use
the registered RFC 7807 exception handler before authentication and other middleware (request
timing, `mdc_http_request_duration_seconds` and the `ApiHost:SlowRequestThresholdMs` warning, runs
directly after it; `/api/backpressure` and `/api/providers/latency` are served by
`BackpressureAlertService` and the sampled `ProviderLatencyService`; `/api/connections`
reads the in-process collector's monitor from `ConnectionHealthRegistry` and reports "not
configured" while no collector streams in the process), and an
API-only status-code fallback converts otherwise empty 4xx/5xx results to the same Problem Details
contract. Browser routes and static assets remain outside that fallback, while missing runtime
services and safe server failures return typed errors instead of successful placeholder payloads
or raw exception text.

`UiServer.StartAsync` calls `WarmProvidersAsync` once the web application has started, so the
provider registry and its brokerage, options and corporate-action objects are built with their
credentials read ahead instead of on first use.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-HOST -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-HOST -->
| TODO | Title | Status | Priority |
| --- | --- | --- | --- |
| `TODO-SRC-HOST-001` | Complete W7 live-readiness paper-first guard enforcement | done | medium |
<!-- source-todos:end -->

## Validation

```bash
python3 build/python/cli/buildctl.py build --project src/Meridian/Meridian.csproj --configuration Debug --isolation-key codex-host
```

## Change rules

Do not move business rules, provider implementation details, or UI-specific behavior into the host.
Route orchestration changes through `src/Meridian.Application` and shared contracts through
`src/Meridian.Contracts`.

## Related docs

- `docs/start/README.md`
- `docs/architecture/module-map.md`
- `docs/source/generated/source-module-index.md`
