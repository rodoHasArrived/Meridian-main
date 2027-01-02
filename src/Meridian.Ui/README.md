---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-UI
path: src/Meridian.Ui
status: active
owner_lane: Workstation Shell and UX
last_reviewed: 2027-01-01
---

# src/Meridian.Ui

The hosted Designer includes the trend rotation template. Operators can edit the
universe, entry and hold conditions, rank, exposure and sizing in one draft, create
a variant and inspect order submissions alongside retained run evidence. See
[Designer replay](../../docs/architecture/strategy-builder-integration.md#executable-rules).

The [workstation evidence workflows](dashboard/README.md#investigate-a-financial-result)
connect saved Plaid mappings, statement reports, ledger figures, correction reviews,
source comparisons and daily cash projections. The browser reads existing authorized
records. Opening a link cannot initiate synchronization, change a book or authorize a trade.

Run the [Phase 0 validation suite](../../scripts/dev/phase0/README.md) to exercise the built
workstation with synthetic financial evidence and intercepted commands. The suite checks
routing, confirmation, recovery, accessibility and financial presentation across workspaces.

Report setup shows missing advisory evidence and requires a matching server preflight for
generation. Data separates provider diagnostics from credential verification and distinguishes
pending backfills from confirmed gap recovery. See the [dashboard workflows](dashboard/README.md).

In Accounting → Reconciliation, the Cash tab on a statement run compares broker activity
with statement transactions. A claim records the investigator and leaves each discrepancy open.
The [operator procedure](../../docs/operators/reconciliation-operations.md#broker-cash-against-a-statement)
explains evidence and access requirements.

Trading → Orders uses the shared execution journal to reconcile retained fill cash to FIFO
and inspect an exact run against an optional cost budget. The browser shows the covered
population separately from all priced orders. See the
[operator workflow](../../docs/engineering/execution-workflows.md#execution-quality).

Use [Strategy → Strategy library](dashboard/README.md#follow-a-strategy) to reopen
a revision, inspect its hypothesis, configure an experiment or review an existing run.
The browser keeps research windows separate from the operating period and carries
selected record IDs through tool visits. The host still owns all deployment decisions.

The [browser Strategy Builder](dashboard/README.md#strategy-builder) displays the same
server-measured walk-forward evidence in current studies and saved revision details.
The asset host does not calculate trading results or promotion eligibility.

In Accounting → Margin Control, the browser can trace charged net and the latest daily
borrow fee check to retained statement lines. Unknown currencies withhold sums. See the
[dashboard workflow](dashboard/README.md) for scope, limits and recovery.

A Security Master correction preview can open the retained research evidence for a matching
versioned preferred or convertible input. The browser displays the scope and limits of the research
search alongside the receipt. See the [dashboard README](dashboard/README.md).

Account bond risk can opt into a combined rate/spread scenario. The dashboard displays native-
currency paired totals, explicit interaction and retained assumptions from the shared financial
service; it does not recalculate them. Legacy packets remain inspectable without invented
metadata. See [the operator workflow](../../docs/operators/bond-workflows.md#compare-simultaneous-rate-and-spread-stress)
and roadmap `W10-STRESS-001`; new WPF authoring remains sequenced under `W8-WPF-PARITY-001`.

The dashboard's public type barrel directly exports the shared Security Master schedule detail
module, preserving the earlier `workstation-6.ts` type re-export for compatibility. The
[dashboard README](dashboard/README.md) records that source-only integration boundary.

The host-served options chain exposes Alpaca contract identity, deliverables, feed/entitlement
posture and separately retained source and receipt times. A scoped successful-empty acquisition
clears the displayed population; unavailable or incomplete refreshes retain the previous chain.
Rebuild `dashboard/` after integration. See the dashboard and UI Shared READMEs for source evidence,
empty-result receipts and the deterministic browser/API verification boundary.

The Loan book's hypothetical arrangement builder can download complete calculation evidence and
reopen it through the shared replay API. The source bundle preserves the original file bytes and
shows exact financial values, assumptions, warnings, source culture and capability limitations.
Replay creates no instrument, loan, journal or cash activity. Rebuild the dashboard before serving
this workflow; see [financial arrangements](../../docs/domain/financial-arrangement-builder.md).

In Strategy, the position diff lets the operator inspect the base and target snapshot for a
selected row. Its browser presentation consumes the scoped comparison response. The
[dashboard README](dashboard/README.md) covers the interaction.

Dashboard source extends the existing Accounting comparison with population-bound posted-balance
explanations, exact contributing entries and reproducible JSON receipts. Recorded classification,
arithmetic reconciliation and independent evidence verification remain separate claims; journal
links reuse the existing governed amount-proof workflow. Rebuild the host-served bundle from
`dashboard/` after integration. See [the operator workflow](../../docs/operators/posted-balance-explanations.md)
and the dashboard README for validation and source boundaries.

Posted trial-balance detail distinguishes selected-period movement from the comparison's cumulative
closing balance. Debit/credit labels follow the account's normal side without changing ledger amounts.

The Data workspace links a low-completeness observation to retained stream intervals for the selected symbol and UTC day. The host-served browser bundle consumes the shared quality API. See the [operator runbook](../../docs/operators/operator-runbook.md).

The existing Posted Ledger view downloads complete-period journal CSV files from the authorized
shared snapshot route. Strategy run detail shows retained source-quality warnings, and reconciliation
views retain quantity and monetary units separately. Missing comparison evidence remains unavailable.
The dashboard and shared-service READMEs document the source and validation boundaries.

The browser source now includes paged governed Security Master rate-unit repair and retained
impact inspection on the existing Accounting Security Master route. Rebuild the served workstation
assets after integration. See [repairs and evidence](../../docs/operators/security-master-repairs-and-evidence.md).
These browser workflows add no WPF implementation.

Trading → Risk now includes retained cancel-all incident history for the selected execution
account. The browser reopens complete per-order observations, shows uncertainty and broker coverage,
and preserves exact quantity text. Its account-authorized shared endpoints and public audit
projections are documented in the dashboard and UI Shared READMEs. Rebuild the served bundle after
integrating these source changes.

The workstation bundle under `wwwroot/workstation/` is an ignored build product. Build `dashboard/`
before starting the host from a fresh source checkout, or restore the CI artifact for the same
revision. npm commands regenerate contract mirrors first. CI supplies the built bundle to .NET
before project evaluation; commit authored inputs and reviewed documentation, not bundles or
mechanical trackers. See [generated output delivery](../../docs/engineering/generated-output-delivery.md).

The Providers workstation includes guarded failover, historical provider limits and routing previews,
symbol rollout, quota history, and a Data quality rules panel with retained profile changes. Data
quality watch has a cross-provider tolerance editor. Data and Settings share pending activation
status from the host. See the dashboard and shared-service READMEs for validation and runtime
boundaries.

The browser bond workstation extends the existing Data/Security Master and Portfolio cash screens. Shared endpoints retain accepted holdings, input revisions, comparisons, forecasts, collection watches, risk and governed income preparations. See [bond operations](../../docs/operators/bond-workflows.md) for source formats and activation boundaries.

The served bundle also includes linked analytical investigation views across the existing workspaces: orders, displayed depth, options, margin, maturities, ownership, retained private capital, fixed-income exercises, corporate dates, tax parcels and retained strategy sweeps. The dashboard and shared-source READMEs document their source, unit and authority boundaries; generated assets must be rebuilt after integration.

The served Accounting configuration bundle includes the intercompany agreement registry, immutable
revision/evidence inspection and governed proposal review over shared tenant-scoped APIs. Optional
journal-line reference editing follows the server's rollout capability; the browser retains exact
rate text and source amounts. Rebuild with the canonical dashboard command after changes. See
[intercompany agreements](../../docs/domain/intercompany-agreements.md) for authority and configuration.

The served accounting bundle adds "Accrue fee" on approved management-fee profiles over
`/api/ledger/intercompany/fees/*`. See [governed fixed management fees](../../docs/domain/intercompany-agreements.md#governed-fixed-management-fees).

The served Entity operations bundle adds a Rate fixings tab over
`/api/ledger/intercompany/rate-fixings`. See [floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

The served Entity operations bundle adds a Balance confirmation tab over
`/api/ledger/intercompany/confirmations`. See [reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

The served Obligation monitor includes retained lifecycle cases and the guarantee register over
`/api/ledger/intercompany/work-queue`. Tracking, ownership and case disposition use shared durable
history and version checks; approved caps remain separate from unavailable measured exposure.
See [lifecycle casework](../../docs/operators/intercompany-entity-controls.md#tracking-agreement-lifecycle-work)
and rebuild the dashboard after source changes.

The rebuilt bundle also includes explicit retained quote and observed-fixing selection, typed
rates ingestion, provider identity-review evidence and shared chart accessibility. Dashboard reads
preserve exact decimal text from fixed-income responses; calculation and review authority remains
in the shared services. See the dashboard README for these workflows and rebuild validation.

The served keyboard help sheet lets an operator rebind the workstation-global shortcuts (command
palette, keyboard help) for that browser, with conflict, reserved-key and bare-letter checks. The
overrides, with appearance, density, display time zone and the page-descriptions setting, are kept
per operator on the host (`/api/workstation/operator/preferences`) and cached in browser storage, so
they follow the operator to another browser. Rebuild the dashboard to serve it.

The host-served bundle includes the Security Master bond analytics model selector and floating v3
metrics, projected payments, fixing provenance and typed refusal states. Rebuild it from `dashboard/`
after source changes; the shared analytics endpoint remains the calculation authority.

The browser `/accounting/capital-calls` workflow consumes the shared commitment-to-cash API and
retained reporting notice summaries. It presents commitment approval, call planning, posted activity,
funding review and notice governance as distinct states. No browser-local balances, WPF state fork,
new root navigation or live payment capability is introduced. See the dashboard and UI Shared
READMEs for the exact support boundary and validation.

The built workstation assets expose the existing Accounting and Reporting surfaces' three-way
comparison, operator posting authority and frozen general-ledger export controls. Their domain
state and mutations remain in shared protected services. Source changes live in `dashboard/`;
regenerate `wwwroot/workstation/` from that source and avoid bundle regeneration during a host
build, which captures hashed static-asset paths before copying them.

The host-served workstation bundle uses paired React/React DOM runtime packages and preserves
accessible separators between account labels, tab counts, and provider state badges. Dashboard
runtime requirements remain declared in its package manifest and checked before dependency work.

The rebuilt browser assets include the current design-system date and keyboard adapters and
current-view print styling. Printed views retain mounted selection, financial context, session and
provenance; printing does not fetch unmounted records or change report authority.

Run Ledger Explorer includes an inclusive UTC as-of date and accounting-package downloads in
CSV, Excel, Parquet, or Arrow. The shared API enforces run visibility and supplies journal,
trial-balance, cash-flow, and available retained lot schedules; missing lot evidence is explicit
in the package. Rebuild `dashboard/` to refresh the CI-produced workstation bundle.

Browser reconciliation queue source observations and retained occurrence age are projected separately from case status. Shared services own lineage, comparison evidence and SLA calendars.

The generated dashboard route catalog includes the shared account oversight APIs for cash
case continuity, reviewed price snapshots and cash forecasts. Scope and retained source authority
remain server-owned in `Meridian.Ui.Shared`; see
[bounded account oversight](../../docs/operators/account-oversight.md) for supported routes.
The host-served bundle includes Accounting's account-book workbench for retained cash cases,
independent close-price review and dated cash forecasts, with source evidence and blocked states.

Accounting's External GL surface includes bounded onboarding backed by shared retained workspace
services. Rebuild the dashboard to serve source selection, comparison history, review controls and
canonical frozen packet downloads. The host exposes no onboarding posting. Shadow-mode onboarding adds
one audited authority transition: promoting a shadow book to book of record, which needs an
independent reviewer and a verified parallel-run certificate. The close command center routes a
`shadow-agreement` close-readiness blocker to the External GL onboarding workspace.

The CI-produced workstation bundle includes retained manual-journal amount proof and durable
reconciliation lineage display. Regenerate it from the dashboard after related source changes;
close and report authority remains in the shared endpoint and service layer.

Reporting's retained investment-income comparison is included in the host-served bundle. Both
run status and governed run detail provide explicit published/restated baseline selection and
retained contribution drill-through; comparison persistence and compatibility remain server-owned.

The rebuilt browser bundle includes the reconciliation queue/inspector pilot, URL-backed run,
break and filter continuity, navigation-state queue scroll restoration, and shared-shell recovery
detail. Reconciliation commands and approvals remain owned by the existing shared services.

The host-served bundle carries the shell hierarchy pass: a one-row masthead with the environment
in the trust pill, a provenance banner that becomes a stripe once seen, a two-row workspace header,
route-first workspace screens with the sidebar as the only sub-navigation, and a pinned Today entry
with Control Tower attention counts. Options screening is a Data sidebar entry, not a Market Data
desk tab, and the sidebar highlights only the destination whose `view` the page shows. Short labels
use light caps in the body face and monospace stays on figures and IDs. The shared inbox filters by
owner (Everyone, Mine, Unassigned) and adds acknowledge and snooze keys beside assign, and Today's
provider items open that provider's retained verification history. Trial balance compares closing balances against the prior close through the
posted-period comparison's ClosingBalances measure.
Close Cockpit lays the close plan's tasks out by due day after period end, with owners, blockers and
dependencies; it uses the existing close-plan contract unchanged. The open-breaks and timing-drift
headline KPIs show sparklines rebuilt server-side from retained break and reconciliation times. Journal-entry detail shows the order, fill
and run a posting came from, and Trading order evidence lists the order's ledger postings.

The host-served bundle carries the design-system consolidation. It includes one status
component; one formatting module (year-bearing UTC timestamps; accounting negatives in
parentheses); and one table system with sorting, sticky headers, operator density and column
visibility on positions, orders, the ledger, breaks, the execution blotter and report families.
Working orders show their origin, and the order ticket states when manual live orders are
unavailable and why an order-authority refusal happened (see the dashboard README).
It also adds a three-tier type scale with sentence-case labels past two words and prose in the
body face. Ratchets in `dashboard/scripts/design-system-ratchets.mjs`, and the sub-12px
typography floor check in `dashboard/scripts/check-typography-floor.mjs` (run by `npm run lint`),
keep legacy uses from growing. Legacy display strings remain available alongside exact financial
values and their coverage. Display strings cannot establish a balance, a price or a verified position.

The host-served bundle carries the operator-copy pass: display names in place of GUID-shaped
identifiers on the close cockpit, trial balance heading, factor-paydown scope and loan-book
facility selector; counts that agree with their nouns; one "No mark observed" hint for a position
with no mark assessment; a Providers item in the status bar whenever provider trust needs review;
and a Control Tower evidence line that names only correlated evidence. The screenshot harness
fails a route whose rendered content shows a raw identifier or a "1 rows" style count. No shared
contract changed; Operations Continuity still shows fund-account identifiers because its shared
summary carries no account name.

The host-served bundle carries the status-signal consolidation: one rule
(`dashboard/src/lib/status-signals.ts`) and one shell attention state
(`dashboard/src/app-shell.attention.ts`) now feed every status indicator. The masthead keeps an
environment badge (`PAPER · SEEDED`, replacing the trust pill's provider text and the separate
sample-data chip) and one attention pill that names the worst open issue and opens Today. Page
status rows read `All sources current` or name only the facts that are not ready, with the
per-fact breakdown behind Details, and fold in shell source issues so they cannot contradict the
pill. Today leads with the same worst decision on every route, the status bar repeats the pill
instead of a Providers item, and the provenance banner is a stripe whenever the badge names the
provenance. Declared demo data on a Paper session is no longer raised as a warning. No shared
contract changed; the WPF shell keeps its own indicators until it consumes the same rule.

The host-served bundle carries the shared detail pane: a selected row's pane has one heading
line (object type, name, one status badge) with no separate "Selected from …" pill or "Detail"
chip; field values are left-aligned and never broken mid-word, with figures and dates on one
line; opaque identifiers sit behind a copyable "Technical details" disclosure; and Trading
orders and fills share one pane keyed to the table selected last. No shared contract changed.

The host-served bundle carries the headline-figure trust rules: every workspace stat strip
states its source and as-of time (and scope where the page has one); a change is shown only with
the baseline it is measured against, so the placeholder deltas the workspace read models still
send (`0%`, `+N`, `+session`) are not rendered; figures fed by stale or unverified data are muted
and marked; Portfolio explains a header strip and explorer that disagree; and profit and loss
reads "P&L" in every label. `WorkstationMetricCard` is unchanged: the browser carries the
baseline, provenance and freshness fields on its own `MetricSnapshot` until a read model supplies
real comparison data.

It also carries the first Phase 3 increment of the
[UX review plan](../../docs/engineering/plans/web-workstation-ux-review-plan-2026-11.md): a failed
request shows a plain sentence with the request path collapsed under "Technical details"; when a
page's status row says its freshness needs review, the status bar says "Sync connected" and
repeats the row's words instead of "up to date"; disabled buttons share one readable style and
carry their reason; and "Cancel all" sits in an overflow menu. The screenshot harness additionally
fails a route that renders a request path, "lane", "payload", "mutation", "caller-visible", a
slug-shaped identifier, an unexplained disabled primary button, or a status bar that contradicts
the page. No shared contract changed; routes whose read models name records only by key are listed
with reasons in `scripts/dev/web-screenshot-routes.json`.

It also carries the Phase 3 trust fixes from the same plan:
- Data overview shows a provider's "Latency" only as a reported duration or "Latency not
  reported"; the "Trust / last good" column keeps the last response time.
- Today has one queue grid. Workspace signals (the items the sidebar badges count) and shared
  inbox items are interleaved by severity, then age, and a Source column names each row's source.
  The Source filter (All sources, Workspace signals, Shared inbox) filters rows of that grid and
  shows a count per source. Inbox rows keep assign, snooze, acknowledge, bulk assign and
  unconfirmed-command retry. Each count names its unit (for example "+5 more issues" in the
  masthead trust strip).
- The bottom status bar holds connectivity and freshness only; the masthead trust strip is the one
  shell place that names the worst open issue.
- Trading shows a neutral "Choose a fund account" state instead of a red recovery block when no
  account is in scope in a non-live brokerage environment; live, unknown and failed states still
  block.
- A figures strip prints a basis line only when its source declares a basis or an as-of time;
  the figure passport still states an undeclared basis.
- The screenshot harness fails a route that shows a time under "Latency", a "Basis unavailable"
  or "Saved views unavailable" placeholder, or a status badge whose text is clipped
  (`truncated-badge`). Badges never truncate: one- or two-word badges keep their width and
  longer ones wrap.

No shared contract changed.

Dashboard source carries the first P4 step of the
[UX consolidation plan](../../docs/engineering/plans/workstation-ux-consolidation-plan-2026-11.md)
(the host-served bundle is not yet rebuilt from it):
- The top bar shows the operating scope as a permanent, labelled scope bar,
  `Scope  Account … › Period …`, with Subject, Run and Provider added when set. An unset dimension
  reads "All authorized"; the header no longer has a "Context: No scope selected" control, and the
  empty scope reads "All authorized scopes" wherever it is summarized, as Today already did. The
  bar opens the scope picker, which still holds the workflow detail.
- Every figures strip prints the scope its figures were counted over, inherited from the shell: the
  account the supplying payload was loaded for, "All authorized scopes" for a payload the shell
  loads without a scope filter, or the scope the route applies. A screen can pass its own. Trading's
  totals without a fund account read "Brokerage account …".
- Trading (overview and the one-line row on Orders and the other Trading routes) offers an inline
  fund-account picker in place of the "Choose a fund account" empty state in a non-live
  environment; live, unknown and failed states still block. Applying an account sets it in the
  operating scope and the URL, so links carry it.

No shared contract changed in that step.

Dashboard source also carries the P4 entity, fund and period step (host bundle not yet rebuilt):
- The scope bar reads `Scope  Entity … › Fund … › Account … › Period …`. An unset Entity, Fund
  or Account reads "All authorized"; an unset Period reads "All periods". Entity and fund are the
  `entityId` and `fundId` URL parameters, carried in ordinary workspace links and in storage, recent scopes,
  saved layouts, Copy link and the server-side default scope. Record links marked `recordScope=1`
  use their explicit route scope without adding remembered dimensions. Accounting applies `entityId`.
  Portfolio > Brokerage sync (household accounts and positions), Accounting > Close calendar
  (close workflows), Accounting > Period close (workflow list at `/accounting/close`) and Accounting > Statement
  import (saved fetch schedules) narrow their fund-account rows to the chosen fund or entity client-side, using
  the organization graph; there the bar shows Entity and Fund as applied. Elsewhere, and on those
  screens when the structure read is unavailable, a set fund shows as retained (muted) and nothing is hidden.
- The Trading inline account picker narrows its suggestions by the chosen entity and fund as the
  scope picker does, and flags an account the graph places outside them.
- The scope picker lists entities, funds and accounts from `GET /api/workstation/scope-options`,
  which every operator may call and which lists only what the caller's scoped grants let it read
  (older hosts: the organization graph `GET /api/fund-structure/graph?activeOnly=true`). An entity
  narrows the funds and accounts; a fund narrows the accounts. When the read fails the picker takes
  typed ids and narrows nothing.
- A Period control sets the window: All periods, Today, MTD, QTD, YTD, Last month, Custom range
  (shared date-range picker) or As of a date, on the operator's calendar day.

Shared contract change (additive): `OperatingScopeValuesDto` gained optional `EntityId` and
`FundId`, appended last; WPF is unaffected.

The host-served bundle carries the browser presentation correctness fixes: font stacks that end
in a generic family (no serif fallback for data text), Ledger Explorer amounts at currency
precision with journal-ID links, no invented Strategy metrics, and a masthead activation chip that
leaves once setup is complete. No shared contract changed; entity display names still need a
shared seam before the ledger can show them.

Dashboard source includes signed report-value summaries, a retained investment-income movement
waterfall with exact-decimal bridge checks, and position-table display graphics. Financial strings,
missing observations, shared mark assessments and retained supporting-record paths remain visible.
The host-served bundle is rebuilt from these dashboard changes.

## Purpose

Meridian.Ui contains the browser workstation source folder and built host-served workstation assets.

This folder is not a .NET project: it has no project file and nothing references it as one. The
`src/Meridian` host (`Meridian.csproj`) links `wwwroot/` as content, copies it beside the
executable, and serves it. Host-side serving code lives in `src/Meridian/UiServer.cs` and
`src/Meridian/WorkstationAssetTree.cs`; the .NET projects named `Meridian.Ui.Services` and
`Meridian.Ui.Shared` are separate sibling folders.

## Layer responsibility

This folder owns browser workstation packaging and host-served assets. Active source work belongs under `src/Meridian.Ui/dashboard`.

## Key folders and files

- `dashboard/` - active browser workstation application.
- `wwwroot/workstation/` - built workstation assets served by the `src/Meridian` host.

## Important workflows

An empty quote removes both ticket shortcuts and no longer counts toward watchlist coverage.
The live quote matrix and ticket compare the latest publication times, then use sequence numbers
within a stream. Withdrawn sides cannot trigger price alerts. Two sides are required for a
midpoint or spread. Session and trade views retain fractional shares and label the reported
quote-size basis when known. Snapshot capture time orders effective prints and session totals
even when the BBO timestamp does not advance. Cancelled prints cannot reappear from late polls.

The browser live-data contracts carry optional trade and quote origin records. Quote sides retain
independent venue evidence and the provider size unit. The effective trade size is decimal.
Only a supplied `exactSize` indicates that the provider reported an exact share quantity.

Workstation amounts follow the dashboard README's value-state rules: an amount is a value, a confirmed
zero, "Not available", "n/a" or "No access", and is never rendered as 0 or `$` when the source did not
supply it. The browser close cockpit refuses to send a report-package request with missing inputs.

Use `dashboard/` for source changes and generated `wwwroot/workstation/` assets only when rebuilding the host-served workstation bundle is part of the task.
Browser workflow target routing keeps desktop compatibility page tags aligned to the canonical operator lanes under `dashboard/`.
The browser Data workspace exposes provider catalog/onboarding discovery through `/data/providers`
while keeping generated host assets in `wwwroot/workstation/` as build output.
Fixed-income task aliases in command search open the existing Security Master, Asset detail,
cash-ladder, account-oversight, factor-paydown and cutover routes. Reference probes wait for the
authoritative selected instrument's currency and identifiers, including ladder selections outside
search results. The rebuilt host-served bundle carries the same routing and selection behavior.
The host-served bundle includes Asset detail's Passport-tab form for proposing a governed historical
identifier window (Security Master review F1); see the dashboard README for its rules and the
`e2e:historical-window` end-to-end check.
The browser app shell projects the design-document primary operator workflow
(`Import`, `Validate`, `Reconcile`, `Investigate`, `Approve`, `Report`) from dashboard view-model
state so host-served workstation assets retain the same financial-operations flow after rebuilds.
The dashboard Accounting Closeout trail also mirrors the design-document Financial Operations flow:
`Receive Activity`, `Match Records`, `Resolve Exceptions`, `Approve Results`, and `Produce Evidence`.
The browser Accounting screen renders that same lane above its detailed closeout panels.
Accounting amount labels use the supplied currency code once and display negative zero as zero;
the host-served bundle carries the same formatting as the dashboard source.
The Accounting `Import statement` route supports file upload and provider-backed scheduled fetches,
including canonical confidence preview, broker/custodian classification, and direct Evidence Vault
and reconciliation-queue handoff; persistence and import policy remain server-owned.
The dashboard Reporting workspace owns schedule draft/save, pause/resume, and single-schedule run
controls. Persistence and release-gated delivery remain server-owned, and due schedules are leased
only by the hosted reporting worker; the browser has no public batch due-run control.
Reporting run cards display generated report-writer grid evidence from shared
`generatedReportWriterGrids` payloads, so browser code does not parse retained
`report-writer://.../grids/{gridId}` artifacts or recalculate no-code grid metadata locally.
Reporting live portfolio cards display shared market tick telemetry, provider labels, tick age,
tick sequence, and live-link flags from `livePortfolioViews` instead of deriving freshness in React.
Canonical Reporting schedule and delivery panels use the caller-specific server transport catalog,
non-secret grant projections, and opaque fragment-bearer exchange links. Retained package
`accessLinks` remain historical compatibility evidence, not release or transport authority.
The dashboard Reporting workspace also reuses the shared private-capital activity projection and
readiness state; browser panels may display fund-event ledger, capital-account subledger, ledger
impact, retained evidence categories, approval state, published report-output posture, and
report-ready posture, but fund-event eligibility and report-ready rules stay in shared
services/contracts rather than browser-local logic.
The dashboard Accounting journal-entry workstream renders the shared manual journal workbench
contract, including typed private-capital entries and treasury-context readiness, while validation,
fund-event/capital-account requirements, persistence, and approval submission stay server-owned.
Browser navigation and command-palette root commands canonicalize supplied workspace metadata to
`Trading`, `Portfolio`, `Accounting`, `Reporting`, `Strategy`, `Data`, and `Settings` so legacy
root names stay compatibility aliases. App-shell evidence timeline labels follow the same rule when
overview events arrive with retained source names.

The generated dashboard route table includes the Security Master asset-class registry
endpoints, and the workstation identifier-kind union includes `LoanX` and `Clip`.

The generated route table includes the income cash-flow, factor-history and term-block
Security Master routes.

The Accounting screen hosts the Security Master review inbox (`security-master-review-inbox.tsx`),
which lists pending workbench revisions from the shared `GET /api/security-master/workbench/revisions`
route and discards a revision through the governed workbench API. A `field-already-staged` refusal
names who already staged the field. Below the inbox, the held-amendments panel
(`security-master-held-amendments.tsx`) and the exception-queue panel
(`security-master-exception-queue.tsx`) read `GET /api/security-master/held-amendments` and
`GET /api/security-master/exception-cases`. The exception queue pre-fills its assignee with the
signed-in username from `/api/auth/me`.

The passport editor shows its security's open conflicts from the trust snapshot. A conflict that
already has a staged "Use B" draft is marked "Awaiting draft …", and **Continue draft** opens that
draft. Settings' advanced provider route has an "Unverified actors" panel over
`/api/workstation/provider-integrations/actor-flags`.

The shell, Settings, and the Accounting and Data screens name the operator by the signed-in
username, read once through `useSignedInUsername()`. The session `displayName` is a desk label and is
shown only as the desk.

The host-served bundle includes Trading's governed approvals panel showing each parked order's
economic terms from the shared escalation contract. Rebuild it from `dashboard/` after source changes.

## Diagrams

See `DIA-BROWSER-WORKSTATION` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-UI -->
| Roadmap item | Title |
| --- | --- |
| `W10-STRESS-001` | Bounded portfolio rate and credit stress with comparable retained evidence |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W3-CONT-001` | Research to paper continuity |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-UI -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

### Intercompany journal drafts, counterpart picking and confirmation close policy

The served Accounting bundle picks the existing counterpart journal from
`/api/ledger/intercompany/proposals/{id}/counterpart-candidates` and includes the confirmation close-policy panel
over `/api/ledger/intercompany/confirmation-close-policies`. See
[ADR-032](../../docs/adr/032-intercompany-confirmation-close-policy.md).

## Validation

```bash
npm --prefix src/Meridian.Ui/dashboard run build
```

The host-served bundle carries UX Phase A (figures and status): every registered headline figure
states the population it counts; Data, Today and Settings show one shared provider-health count;
Trading and Portfolio position tables name their source; and the status bar starts from the
masthead pill's provenance and provider checks, so it never says "up to date" over a stale source.
The new shared contract is `/api/workstation/kpi-definitions` (see `src/Meridian.Ui.Shared/README.md`).

It also carries UX Phase B (main task first, quieter states). Journal Entry opens on the editor,
with journal automation below it and one notice for a shared failure. The Today queue shows one line
per item, grows with the page, and says why each item is ranked where it is. A value missing on
every row is said once. Live quotes starts from the watchlist. No shared contract changed.

It also carries UX Phase C (accounting grid and visual system):
- Ledger Explorer groups postings under their journal with a totals row and plain amounts.
- Accounting dates print without invented times.
- Labels use the body face, and one status word has one colour.
- Disclosures share one chevron.
- The masthead stripe is reserved for LIVE sessions.
- Inspectors no longer stretch rows, and media queries use four tiers.

No shared contract changed.

It also carries UX Phase D (navigation and overviews):
- Accounting shows one sidebar row per group and a secondary menu of the group's pages.
- The command palette offers pinned and recent pages.
- Close Calendar opens on a month grid.
- Charts have table alternatives.
- The capability matrix shows provider freshness.
- Strategy has a run leaderboard.

No shared contract changed.

It also carries UX Phase E (workflow features):
- Due dates read as urgency ("Overdue 3 days"), and overdue work sorts first on Today.
- "New since you last looked" markers on Today, Approvals and Reporting triage.
- Bulk Acknowledge and Snooze on Today, confirmed per item.
- Tables export visible columns as shown, as CSV or XLSX, with totals.
- Strategy compares up to four runs with overlaid equity and drawdown.
- Prior-period variance on the trial balance comparison, a new Portfolio NAV page, run attribution
  and the cash ladder.

The new shared contract is `PeriodComparisonDto` with three read endpoints (see
`src/Meridian.Ui.Shared/README.md`).

## Change rules

Do not create mobile product surfaces here. Keep browser operator UI work under `dashboard/` and shared behavior in contracts/services consumed by the browser workstation and retained WPF compatibility surfaces.

## Related docs

- `src/Meridian.Ui/dashboard/README.md`
- `docs/product/meridian-design-document.md`
- `docs/architecture/desktop-layers.md`
- `docs/reference/accounting-report-packs.md`
- `docs/operators/governed-reporting-operations.md`
- `docs/source/generated/source-module-index.md`

Financing figures that the host reports as `null` (unmeasured run financing) render as
"Unavailable" in the accounting cash-flow evidence rows, never as $0.

## Security Master change history (PR #3757)

The browser workstation adds a Security Master change-history panel that shows each economic event's
valid time (ADR-034). See `dashboard/README.md`.
