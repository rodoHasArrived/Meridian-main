---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-UI-SHARED
path: src/Meridian.Ui.Shared
status: active
owner_lane: Workstation Shell and UX
last_reviewed: 2026-12-14
---

# src/Meridian.Ui.Shared

The [host capability guide](../../docs/architecture/modularity-capabilities.md) explains how the catalog reports workstation prerequisites. The endpoint still checks permissions on every action.

The [reporting guide](../../docs/architecture/modularity-reporting.md) follows a scheduled run through preparation, approval, release checks, leased delivery attempts and retained receipts. It also documents how to reopen older report packs.

Security Master and fund casework capture the caller, selection and time once. The close command center still owns the close decision. See the [workspace reader guide](../../docs/architecture/modularity-workspace.md).

`WorkstationEndpoints` owns the shared tenant route group. Add workstation security reads
in `SecurityMasterWorkstationEndpoints` and statement, queue or reconciliation routes in
`ReconciliationWorkstationEndpoints`. The governed Security Master command and rate repair
groups retain their independent `/api/security-master` prefix and tenant filter. Use typed
service parameters. For optional dependencies, check permissions and scope before returning
the feature’s documented 501 or 503 response. A missing case or security remains a 404.

The instrument terms view verifies the security, version, currency and effective dates
before showing source evidence. When the economic class is broader than the instrument,
the recorded type and the taxonomy must agree. A bond and a pool can both be fixed income.
A shared class alone cannot establish that their source evidence belongs together.

The [bond workflow readiness and revision usage reads](../../docs/domain/security.md#bond-workflow-readiness)
are independent of editing and posting. Revision usage skips the ownerless cash-flow receipt
store entirely. It resolves current book ownership and scoped ledger access before listing
accounting evidence. The evidence vault writes a small locator after verifying a retained
bond calculation. Its path partitions exact revisions by tenant, company, book, fund and
fund-structure node. Reads verify the original intake, complete calculation identity,
revision pins and price snapshot. The raw terms digest stays part of the retained calculation.
A retry of the same retention can repair a missing locator. No read rebuilds missing history.

The Security Master review routes validate fund scope and revision evidence before a file
batch or an individual draft can advance. Apply the tenant and company check before limiting
the review queue. Individual submission returns the new review workflow ID and its version.
Use these values for approval. The selected accounting close stays separate. Identity,
lifecycle and corporate action commands use the authenticated operator. The money market fund rebuild route reports a missing fund as 404 when the
canonical projection cannot be recovered. See [operator recovery steps](../../docs/operators/security-master-repairs-and-evidence.md).

[WorkstationFeatureRouteContractTests](../../tests/Meridian.Tests/Ui/WorkstationFeatureRouteContractTests.cs)
compares the mapped application with the [121 route signatures](../../tests/fixtures/http/workstation-feature-routes.txt)
captured at `b7b3cf0ff7`. Each row contains HTTP methods, path, name, scope, permissions,
rate policy, handler inputs, accepted payload, request media types and declared responses.
Review intentional changes with both clients before updating this fixture.
Run this test with `WorkstationEndpointsTests` and `DesktopClientRouteContractTests`
to check actual requests. To restore the prior mapping, revert the registration and
handler moves together. Never register both maps in one host.

The [domain guide](../../docs/architecture/modularity-domain.md) describes reconciliation contributors and how trust reads and bulk conflict decisions share an assessment policy.

The [registration guide](../../docs/architecture/modularity-registration.md) explains
how `WorkflowRegistry` validates action aliases, routes and shared definitions for both
the workflow library and the extensibility catalog. A shared catalog entry lists all
member IDs followed by the action ID. Workflow entries retain their own evidence tags.
The configuration permission check still governs catalog reads.

The scoped Designer backtest binds saved rules to the selected account, evidence
and next-bar costs. Multi-equity runs retain a manifest of ordered per-symbol
snapshots and report submissions separately from fills. Replay remains simulated. See
[Designer replay](../../docs/architecture/strategy-builder-integration.md#executable-rules).

The [research project endpoints](../../docs/engineering/plans/research-execution-modernization.md#workstation-operations)
extend the workstation Strategy Builder group. Read access requires a tenant, a company and
strategy viewing or management permission. Project changes, submission and cancellation require
a resolved actor and strategy management permission. Research cannot activate a strategy.

Margin stress execution accepts an optional retained source run and exposes a comparison POST
through `ReconciliationWorkstationEndpoints.MarginStress.cs`. Both use the existing margin read permissions,
tenant/company context, current owner registry and calculation rate limit. The Risk service owns
all calculation, frozen-input validation and comparison eligibility. A hidden source/candidate is
not found; incompatible visible evidence returns no deltas. These routes retain analytical
artifacts only and have no financial-action dependency. See [the shared contract and browser
procedure](../../docs/engineering/plans/retained-margin-scenario-exploration.md).

Submitting C# at `/api/quant/run` requires a separate `ExecuteResearchCode` grant.
See [QuantScript isolation](../Meridian.QuantScript/README.md#isolated-execution-boundary).
Independently authenticated callbacks, grant exchanges and shutdown requests accept at most
64 KiB and 60 attempts per client IP and endpoint per minute. Larger bodies receive HTTP 413
and excess requests receive HTTP 429.

Maintenance `BackupPath` is relative to `<dataRoot>/backups`. An absolute path must remain
inside that directory. Omit the option to retain adjacent recovery copies. Update any schedules
using other paths before running them. Package imports use the storage root by default and accept
custom destinations only under `imports/`. Package entries must use `data/`, `metadata/`,
`scripts/`, `README.md` or `manifest.json`.

`GET /api/backfill/providers?includeRoutes=true` uses the existing historical
read or backfill permission to list routes for the authenticated tenant, including
multi-source fallback when configured. Omitting the flag lists individual adapters
as before. Preview and execution retain their own authorization checks.

The portfolio exposure GET accepts `includePositions=true` to return positions from
the same authorized read as the cost summary. Each contribution uses its own absolute
quantity, cost and contract multiplier. The host withholds comparable monetary totals
when contribution details, multipliers or a single recognized cost currency are missing.
The existing trade-read permission and account filtering apply before calculation.

The [statement inbox](../../docs/operators/reconciliation-operations.md#review-a-scheduled-file-or-a-rest-delivery)
uses the existing statement scheduler for optional host-configured bank and custody pickup.
The same authenticated preview and commit routes accept a retained delivery ID from pickup
or an approved REST statement. Account ownership, source identity and the reviewed scope
are rechecked before intake.

The [statement accounting workflow](../../docs/operators/statement-accounting.md) uses
`LedgerEndpoints.StatementAccounting` and `Services/StatementAccounting` for scoped activity,
simulation, reviewed journal preparation, workbench revalidation and close evidence.

For a retained ledger figure, `ReportLedgerAmountProvenanceService` explains the
verified statement row and its effective date. An opening balance uses the period
start. A comparative uses its retained close. The evidence identity continues to use
the certified report cutoff. A cash bridge reconciles ledger flows within that report.
External bank reconciliation requires separate evidence.

The broker cash endpoints authorize a statement run and use Financial Operations for
comparison and retention. Brokerage sync supplies the verified, scoped raw delivery.
The statement-run broker cash routes require reconciliation visibility and account-scoped
brokerage access. The host stores immutable comparisons and investigation claims under
`reconciliation/broker-statement-cash`. An operator can open one ordinary reconciliation case from a
finding; the case queue owns it from then on, and no journal is created. See the [operator procedure](../../docs/operators/reconciliation-operations.md#broker-cash-against-a-statement).

The statement-run holdings routes preview a statement as an account balance and accept it through
`StatementHoldingPromotionService`. Household totals exclude paper accounts and simulated runs. See the
[operator procedure](../../docs/operators/reconciliation-operations.md#use-a-statement-for-the-account-balance).

`BrokeragePortfolioSyncService.ObservedBalance` reviews one read-only observation and, when an operator accepts it,
records it as the account balance. A later sync is again only a comparison. The balance names the checksum of its retained
read, which is verified before its positions are shown. See the
[operator procedure](../../docs/operators/brokerage-account-sync.md#accept-a-read-only-balance).

The family-office private asset routes list, add and value assets no institution reports on.
`PrivateAssetValuationDocuments` keeps each document in the evidence vault, and `FamilyOfficeReadService.PrivateAssets`
counts a value only while its document still verifies. See the
[operator procedure](../../docs/operators/reconciliation-operations.md#value-a-private-asset).

The account-scoped execution journal quality GET accepts an optional exact `runId` and
a `budgetBasisPoints` scenario. Authorization, account access and current worker scope
apply before retrieving fills. The response separates quote coverage from complete cost
coverage. The summary GET includes the FIFO cash reconciliation when supported.
See [execution workflows](../../docs/engineering/execution-workflows.md#execution-quality).

The [connected decision studies](../../docs/reference/decision-studies.md#connected-workstations) use linked portfolio observations and scoped run evidence. Only an explicitly confirmed short cover can reach the existing order manager.

Retention diagnostics use the strategy-run store to enumerate retained backtests. A compatibility
repository that cannot attest complete history can report known dependencies but cannot establish
disposal eligibility. See [market-data disposal](../../docs/architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented).

The financing costs GET accepts `includeEvents=true` under the existing margin visibility
and account ownership checks. Inclusive UTC event dates apply to the totals and their
bounded evidence. Omit the option for the previous summary response.

The research-lineage read on a retained Security Master impact preview requires both
Security Master and Strategy access in the receipt's tenant and company. It returns matched
backtest evidence, unknown coverage and a continuation when more records remain. Published-correction lookup verifies each
eligible receipt against the caller's scope before returning a revision.

The arrangement `evidence/export` and `evidence/replay` POST routes use the existing Security Master
or Direct Lending view permission and calculation rate limits. Export returns complete package JSON
bytes; replay accepts the unchanged file text and returns exact-decimal inspection results only
after full reproduction. Both call the shared arrangement workbench service and create no financial
record or authority. Invalid evidence returns typed diagnostics, cancellation propagates, and
original file preservation belongs to the client. The browser consumer is in the Loan book; native
WPF inspection remains sequenced under W8-WPF-PARITY-001. See
[financial arrangements](../../docs/domain/financial-arrangement-builder.md).

Account asset-liability analysis accepts an authored arrangement or a manual liability profile.
The existing tenant, company, book and account checks protect the retained request and complete
derived scenario. Matching submissions reopen one retained result even when they overlap.
See [the methodology](../../docs/domain/financial-arrangement-builder.md#account-asset-liability-analysis).

The strategy run diff compares retained position quantities, average cost bases and the
realized and unrealized components of P&L. Ambiguous matches carry the original observations
and a reason. The comparison uses the run-read scope for both inputs.

The diff also compares what the two backtests were run on: date window, instruments, starting capital and
dataset identity (`StrategyRunDataBasis`). A known difference is listed in `basisIssues` and gives
`compatibilityLevel` `DifferentBasis`, and so does a known difference in currency, provider mix, security
inputs, or cost and fill assumptions, which `assumptionChanges` and the warnings name. A value either run
did not record is `NotEstablished`, never `Compatible`; most runs read unsealed data, so their dataset is not established. A sealed working set and
the bars a Strategy Designer backtest captured are identified in different ways, so a pair of those is
also not established.

`GET /api/workstation/strategy` lists only the most recent runs. `GET /api/workstation/strategy/runs/{runId}`
returns any other retained run in the caller's scope as the same card, so a link to an older run still opens.

Plaid balance synchronization admits the linked population before recording snapshots: every linked
account must have exactly one current balance, a retained account/entity match, and matching currency.
Retained Plaid account IDs must also be unique under the balance lookup's case-insensitive matching.
Missing current cash remains unavailable even when available funds are reported; available and current
balances have different meanings. Missing, duplicate, or inconsistent observations reject the response
before snapshot writes. A numeric current balance of zero remains valid. This validation does not make
unrelated storage failures transactional. The behavior applies to both workstation surfaces.

Sample journal seeding reports a specific warning about an unresolved accounting mutation when a
draft has pending recovery. It skips that draft under the existing mutation lease and leaves
the retained operator draft and recovery intent unchanged. Other seeding failures retain
generic warnings without exposing exception details.

The existing posted-period comparison endpoint accepts `explainAccountKey` and
`expectedPopulationHash` together to explain a selected account over the same stable journal
population. It preserves authenticated ownership, basis, currency, dimensions and knowledge
cutoff and refuses stale source fingerprints. Explanation admission checks projected dimensions
against the existing canonical retained-line resolver, including legacy metadata precedence.
Financial Operations owns the explanation
calculation; this host adapter cannot grant posting or verification authority. Journal lines
retain canonical security identity through the shared projection. See
[the operator workflow](../../docs/operators/posted-balance-explanations.md).

The explanation driver and entry tables register saved views under the same read permissions as
the posted-period comparison endpoint. Personal saved views remain tenant- and actor-scoped;
financial reads retain their separate tenant/company and ledger-book ownership checks. Saved
display preferences do not grant posting, evidence-verification or execution authority.

The capital-account currency roll-forward uses the same saved-view permissions as its
workbench. Operators need either `AdminMaintenance` or `ManageDirectLending` to save or load
a personal view. Ledger reporting permissions alone do not grant access.

`DataQualityEndpoints` serves the same retained gap analysis from the symbol-path and symbol-query GET routes. The query route requires a symbol and accepts the existing date parameter. Both reads enforce the quality-view permissions. Remediation uses its own guarded POST.

The quality dashboard projects backfill eligibility per request. Both the gap list and symbol
details disable remediation without storage management permission or a configured service.
The command checks authorization and the selected dashboard revision again. A completed
backfill does not establish that the original gap has closed.

Reporting readiness passes the authenticated tenant and company to journal and reconciliation
reads. A failed dependency cannot supply an empty set of blockers for the requested run.

Options chain and quote responses forward optional provider observation evidence through refresh
and cached reads. Quote, underlying, and trade source times and feed timeframes remain separate
from receipt time, so a delayed underlying cannot appear current because the option quote is current.
Alpaca's date-only open interest, native timestamp precision, feed/entitlement and verified multiplier,
currency and classification reach the same shared DTOs. Missing observation evidence remains absent.
Chain cache reads require matching requested strike coverage; unavailable or incomplete acquisition
returns an explicit 503 outcome instead of an empty/not-found claim. Returned-empty provider reads
retain 404 compatibility with an explicit `Empty` receipt bound to symbol, expiration and strike
range. Generic cache misses make no acquisition claim. Expiration and strike listing routes return 503 for failed acquisition and
200 with an empty list for returned-empty populations. `OptionsRefreshContractTests` covers these projections with deterministic
observations and failure cases.

Trial-balance amount proof authorizes the retained tenant/company, fund, book and period before
interpreting a caller-supplied proof subject. Malformed subjects never load the journal population.
Binding and retrieval use the verified book snapshot for the population digest and currency;
immutable journal-prefix and retained-source checks continue to govern the returned evidence.

Strategy reconciliation endpoints pass trusted tenant/company scope through creation, result-ID,
latest-result and history reads. Foreign or malformed scoped runs return not found before posted
accounting sources are queried. Canonical run journals retain their explicit securities-role and
chart-reference evidence for native comparisons; missing source coverage remains unavailable.
Run-attributed postings cannot prove complete account cash or NAV: those comparisons carry scope
coverage reasons rather than amount variances, while their supported position quantities and basis
remain independently comparable. Account/book stock reconciliation uses the existing three-way lane.
Run selection requires trusted execution attribution, not a caller-supplied strategy label. Retained
legacy metrics can support audit display while their scoped reconciliation measurements stay unavailable.

Guarded strategy-run evidence and vault reads require a resolvable retained run identity before
selecting their account policy. A missing repository or unknown run fails closed. Versioned
Designer runs retain the tenant/company and account `ViewTrades` checks; known unversioned run
records keep their existing evidence policy, as do other evidence subject kinds.

Reconciliation queues expose a monetary total only when every break supplies one comparable typed
money measure in the same retained currency. Quantity-only, legacy, mixed-currency and unverified
account rows retain counts and an unavailable explanation instead of a dollar total. The nullable
`ComparableBreakAmountTotal`, `BreakAmountCurrency` and `BreakAmountUnavailableReason` fields carry
this distinction; the legacy scalar is only a compatibility field. Ledger-impact previews are
omitted when this comparison evidence is unavailable.

Designer canonical replay requires `HistoricalPriceBasis.Raw` on every retained daily bar.
Legacy `IsAdjusted=false` without precise basis is insufficient, so previously ambiguous stored prices
cannot enter raw-price replay or receive a second corporate-action adjustment.

Tenant-scoped `/api/security-master/rate-repairs` endpoints expose paged candidates, recent and
single retained batches (View permission), and batch creation plus `stage`, `submit`, `approve` and
`publish` commands (Modify permission). The actor, tenant and company come from the authenticated
session; creation and commands fail closed unless durable fund ownership for the batch's fund
profile is verified. `Endpoints/WorkstationRateRepairEvidenceResolver` resolves owned Evidence Vault documents
and hashes their bytes on the server. `AddSecurityMasterOperatorWorkflows` registers the repair
store, revision workflow authority and service only when PostgreSQL Security Master and ledger
stores are present; otherwise the endpoints report the service unavailable.

The recent list accepts `GET /api/security-master/rate-repairs?summary=true` for picker labels.
Omitting the flag preserves the full list contract. Selection reads the existing batch detail route.

Tenant-scoped endpoints create a retained Security Master impact receipt for a draft or submitted
revision (`POST /api/security-master/{securityId}/revisions/{revisionId}/impact-preview`, Modify
permission) and read one back by content hash (`GET /api/security-master/impact-previews/{receiptId}`).
`GET /api/security-master/impact-previews/{receiptId}/cash-flow-diff` reads the same retained receipt
through the same scope and permissions and returns its read-only per-payment-date bond or structured-credit comparison
(`SecurityCashFlowReceiptDiff`).
The scope comes from the authenticated workstation tenant/company through
`WorkstationImpactScopeAccessor`; refusals surface as typed `Impact*` problem responses. Receipts
are stored under the workstation data directory, separated by scope.

## Scoped retention and released report verification

Both retention requests require an authenticated operator with `ManageStorage` and a host
with configured retention days. Sign in to the same host for both steps. An API key or
anonymous operator cannot perform these actions.

1. Send `POST /api/storage/lifecycle/scope/preview` with the host's absolute `rootPath` and
   1–2,000 JSONL or gzip JSONL files. Each entry in `files` supplies `relativePath` with forward
   slashes, `sizeBytes`, `sha256`, `symbol` and the desktop policy's `dataType` (`Tick`, `Bar`,
   `Quote` or `Depth`). A mismatch with the host's partition identity blocks that file.
   Review each decision. Only an entirely eligible selection
   receives a single-use `previewToken`, valid for up to ten minutes.
2. After confirming permanent deletion, send the same ordered selection and token to
   `POST /api/storage/lifecycle/scope/execute`. The host rechecks policy, holds, dependencies
   and file integrity. Inspect each outcome and any `warning` even on HTTP 200. HTTP 400
   indicates invalid input, 401 a missing session, 403 denied access, 409 a selection requiring a fresh preview
   and 503 an unavailable host check.

After an interruption or missing reply, check `GET /api/storage/lifecycle/disposition-receipts`
with `ViewDiagnostics` or `ManageStorage`. Match `receiptId` against the latest 50 receipts
and check `interruptedReceiptIds` across the full history. An intent alone cannot prove
deletion. Reconcile the listed files with storage and an independent backup before requesting
a new preview. Do not replay the old request.

`POST /api/fund-structure/reporting/runs/{runId}/verify-package` requires access to the
released revision in the caller's tenant and company plus `DeliverReporting` or
`AdminMaintenance`. Check `verified` even on HTTP 200. Verification stops at the first
missing or corrupt blob or inconsistent evidence. Vault reads are audited. A pass verifies
the release receipt, manifest and artifact bytes. The response contains no report content
and leaves provider licensing and financial reconstruction unassessed. HTTP 404 can indicate
an inaccessible run, 409 an unreleased run and 503 unavailable verification or audit storage.

## Trading and Portfolio evidence

Both workspaces use the execution gateway's routing mode and connection state. An absent
gateway leaves the environment and connection unknown, even when the selected book has
positions or a retained paper run. Only an authorized book supplies the account identity.
Heartbeat, order ingress, fill feed health and fill venue remain unavailable without direct
observations. The selected gateway and the manual-entry restriction share one mode reading.
Order limits and average fill prices retain every significant decimal, including sub-cent prices.

When runtime guardrails are unavailable, the risk panel can compare cumulative book P&L
with a positive portfolio value. Its summary identifies the comparison and any positions
carried at cost. A missing P&L or nonpositive book value leaves that assessment unavailable.
The legacy maximum drawdown and buying power usage fields carry an em dash until historical
drawdown and measured utilization are available. Live guardrail measurements remain separate.

## Reviewed order submission

The execution preview and submit handlers share a strict ticket reader. Existing numeric
requests and exact decimal strings bind to the SDK's decimal fields. A stop needs an
explicit gateway declaration and a separate trigger. Browser tickets attach the reviewed
`impact.revision` as `X-Meridian-Preview-Revision` at submission. A mismatch, an expired
quote or unavailable revalidation returns a conflict before a new order is dispatched.
Existing intent replay still retrieves retained outcomes. The revision grants no authority.
See [execution workflows](../../docs/engineering/execution-workflows.md).

The open-order list and order detail routes require account-scoped `ViewTrades` for every
fund-owned order, including legacy orders without an intent. Broker orders also require
visible fund ownership. An inaccessible order is omitted from the list and returns 404
when requested by ID.

## Cancel-all incident reads

The `cancelAll` field on `GET /api/execution/controls` describes caller eligibility and
the manager's tracked open orders at observation time. It cannot freeze the set of orders.
`POST /api/execution/orders/cancel-all` checks authority again and has no account or session
filter. Unbounded managers require global trading view and order management authority.
An account grant applies only to an authorized paper book fixed to that account.
Only a gateway that guarantees a complete listing can confirm an empty broker book.
Current broker adapters require separate verification after a local sweep. Preserve the action ID,
the incident ID when available and the full `stillWorking` list for recovery.

`GET /api/execution/cancel-incidents?fundAccountId=...` lists recent retained incident summaries;
`GET /api/execution/cancel-incidents/{incidentId}?fundAccountId=...` reopens every retained order
attributed to that account. Both require global and scoped trading-read authority, a concrete
tenant/company, and authoritative ownership of the account's fund. Administrator access does not
override tenant ownership. Missing storage is unavailable, not an empty history. List limits apply
to incidents, never to an incident's order rows; exact-ID reads remain available for older incidents.
The incident order table registers saved table views under `ViewTrades`, matching these routes;
layout access does not replace the incident reads' account and tenant ownership checks.

The HTTP projection separates evidence completion from cancellation success, preserves unknown
quantities as null, and emits financial quantities as exact decimal strings. Raw broker-wide errors
and local storage paths remain internal. Generic audit feeds expose safe cancel-all summaries;
the account-authorized incident is the order-detail authority. These reads do not contact the broker,
resume execution, post journals, or establish current exposure. Focused coverage lives in
`ExecutionCancelIncidentEndpointsTests`.

Hosted scoped Designer backtests publish their immutable executable artifact before retaining the
first run. The shared service composes `StrategyArtifactRegistry` and binds its ID through the
existing account/evidence run hash. Repeated historical experiments keep separate input hashes
while the unchanged executable can share an artifact. The scoped draft/version, simulated
provenance and paper-only review rules continue to apply; see `DesignerPaperRehearsalTests`.

Asset Detail reads full canonical terms through `SecurityInstrumentTermsEndpoints` and
`SecurityInstrumentTermsReadService`. The schema-guided read preserves exact scalar JSON text,
all nested/unknown properties and raw blocks, with version/fingerprint and matching source evidence.
Unsupported envelopes and ambiguous fields remain inspectable and explicitly require review.

The workstation `market-valuation` endpoint checks the authenticated tenant/company, authoritative
book ownership and scoped access before resolving any position or price. It delegates to
`AssetPositionMarketValuationService` with only retained identities; clients supply no amounts.
Results are exact decimal strings with model, scope, freshness, receipt and blocker evidence.
These reads do not approve a valuation or create ledger entries. Their HTTP behavior is covered by
`SecurityInstrumentTermsEndpointsTests` and `AssetMarketValuation_` endpoint tests.

The book receipt queue composes approved historical positions, accepted Asset Operations schedules,
canonical statement cash and retained reconciliation/journal links. Expected, received and posted
amounts stay separate; missing account/provider coverage remains incomplete. Explicit capture commands
retain dated, content-addressed observations and reuse the canonical exception queue, including
version-checked reversal reopening that respects close freezes. Scoped GETs only read saved runs.
No queue action creates a payment or journal. See
[book receipt operations](../../docs/operators/book-receipt-queue.md) for authority and recovery.

The Provider Accounting quota editor uses `GET /api/providers/{providerId}/quota` and
`PUT /api/providers/{providerId}/quota`. Reads show saved values and observe running limits on
initialized historical adapters. Edits require provider-management and configuration permissions
and take effect at host restart. `GET /api/providers/{providerName}/rate-limit-history` includes
seven UTC dates of recorded daily throttles and rotations alongside recent events.

Receipt-backed Long bond acquisitions built through the asset-accounting candidate endpoint now
enter the immutable journal review queue. Intake requires face-value per-100 terms, an explicit
amortization method, matching acquisition/functional currency and reconciled settlement; the
spine verifies retained analytics and authoritative book/position scope before queueing. Missing
review services refuse before candidate drafting. Retries reuse the same source draft; submitting,
independent approval and typed atomic posting remain separate actions. Generic manual saves and
posting cannot replace that authority. This does not convert paper fills into canonical lots or
enable the unsupported canonical paper-bond path. See the
[synthetic LOT evidence packet](../../docs/testing/evidence/next-work-20261029/bond-lot-golden-case.md).

Provider quota responses preserve the runtime's explicit credits/request unit and daily usage,
cap and reset-policy evidence. They do not infer fundamentals entitlement from available credits.

The Data workspace and its shared provider counts can use the retained records when readiness
repositories or the provider credential vault are unavailable. Affected rows report unavailable
readiness evidence, and a failed vault read leaves the credential summary unavailable. Provider
health returns connection state separately from performance measurements. Absent measurements
are null, and measured average latency includes its observation timestamp.
Data keeps independent records available when the backfill receipt store cannot be read.
Retained backfill runs require a receipt visible to the requesting tenant. The legacy summary
is available only from a snapshot written without provenance.

`IntercompanyObligationEndpoints` adds an owned-book advisory monitor at
`/api/ledger/intercompany/obligations` and dates-only native agreement `/{id}/schedule` reads.
Authenticated scope, retained evidence and existing legal read authority remain server-owned.
Both the monitor and close companion require ledger-report permission and reporting grants for
every observed entity; legal authoring or compliance grants alone cannot authorize accounting reads.
External-review evidence verifies accepted immutable documents, separately from the attesting
operator. The close-readiness companion does not become a blocker. See
[the intercompany procedure](../../docs/operators/intercompany-entity-controls.md).

`IntercompanyAgreementWorkQueueEndpoints` serves read-only `GET /api/ledger/intercompany/work-queue`
and explicit `POST /observe` and `/update` commands under that route. The host derives actor,
tenant/company and fund from the owned book. Commands require management grants for the legal
parties; read grants cannot authorize updates. Conflict responses require refreshing the case,
while unavailable history is reported without exposing storage details. See
[agreement lifecycle casework](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#agreement-lifecycle-work-queue).

`IntercompanyAccrualDraftService` backs `/api/ledger/intercompany/accruals/preview` and `/drafts`
(ADR-028). It resolves approved `LoanInterest` profile revisions, their pinned legal revisions and
posted `Loan`-profile principal, calls the pure calculator, and retains a source-side journal draft
through trusted workbench intake. It never submits, approves or posts. The workbench retains the
accrual evidence against client saves, blocks review when lines no longer match it, refuses a draft
whose window a posted accrual already covers, and carries the evidence onto the posted journal.

`IntercompanyFeeAccrualDraftService` backs `/api/ledger/intercompany/fees/preview` and `/drafts`; the journal
workbench refuses an overlapping posted fee and rechecks fee authority before review or posting. See
[governed fixed management fees](../../docs/domain/intercompany-agreements.md#governed-fixed-management-fees).

`IntercompanyAccrualDraftService` resolves the approved fixings of each declared floating index before
computing. `IntercompanyRateFixingEndpoints` serves `/api/ledger/intercompany/rate-fixings` (list,
propose and `/{id}/decisions`) with exact-decimal strings; mutations need tenant scope and ledger
management. See [floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

`IntercompanyBalanceConfirmationEndpoints` serves `/api/ledger/intercompany/confirmations` (summary,
record, propose and `/{id}/actions`) with exact-decimal strings; mutations need tenant and company
scope plus ledger management. Confirmation findings join the close advisory as warnings only. See
[reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

`IntercompanyAccrualDraftService` resolves posted accrued interest for compounding loans; the journal workbench
re-reads those facts before review or posting. See [periodic compounding](../../docs/domain/intercompany-agreements.md#periodic-compounding).

`IntercompanyAccrualScheduleService` and `IntercompanyAccrualScheduleRunner` draft completed periods of active
schedules through the ordinary preview-then-draft path, never posting or overwriting a draft;
`/api/ledger/intercompany/accrual-schedules` serves proposal, review, due preview and run now. See
[opt-in accrual schedules](../../docs/domain/intercompany-agreements.md#opt-in-accrual-schedules).

Account/group close advisories require canonical exact-scope membership and retained evidence;
the book node ID is not substituted for a legal-entity ID. Missing membership yields unknown.

Ordinary agreement approval and rejection retain `ManageFundStructure` or `AdminMaintenance`
authority. `ManageCompliance` authorizes the explicit evidence-bound external-review path; it does
not grant ordinary agreement review.

The obligation endpoint alone formats embedded schedule decimals as exact strings. The canonical
balance-schedule serializer and its evidence fingerprint are unchanged; this response formatting
does not create a second schedule authority.

Backfill provider status, fallback-chain and dry-run reads require an available
`Backfill.Providers` section and return HTTP 503 when it is missing. The separate metadata route
continues to expose catalog presets without presenting them as configured runtime state.

Symbol mappings expose provider-scoped rollout at `/api/symbols/mappings/rollout`. Reads return
saved versus active modes and retained comparison evidence. Canonical promotion requires active
and saved Compare mode, the reviewed mismatch count, a reason and archive/series acknowledgements.
Changes use the configuration lock and atomic writer and do not activate a running resolver;
responses explicitly report `RestartHost`. Unacknowledged or stale promotions leave config intact.
Focused coverage: `SymbolMappingRolloutEndpointTests` and `CanonicalRegistrySymbolResolverTests`.

Browser and WPF mapping edits use the host registry. Add or remove an operator override at
`/api/symbols/mappings/{symbol}/providers/{provider}` and use the host's CSV import and export
for bulk changes. An accepted mapping edit refreshes the running registry and retains other
provider mappings and canonical identity. The provider's existing rollout mode governs its
outbound symbol choice. Canonical mode uses the saved mapping on the next resolution.

`GET /api/providers/activation` reports observed streaming clients, active backfill adapters,
registered modules, and saved paths awaiting activation. A confirmed lifecycle supervisor can
relaunch the host after an authorized restart request. The confirmation lists pending paths and
the impact on connected workstations.

Streaming failover compatibility trigger/reset controls await the live runtime hand-off and refuse
unavailable or rejected transitions. Config reads with `configurationOnly=true` remain available
while streaming is stopped and report unknown active providers explicitly. Rule quality, latency,
failure and recovery threshold relaxations require an operator reason; the rule and immutable audit
entry persist together. Saves return the shared setting-change impact; failover timing diagnostics
report retained `DataSourcesConfig` values rather than placeholder thresholds. Rules that name a
provider ID with no `DataSources.Sources` entry are refused (rule POST and UI saves, changed rules
only). The process-wide `StreamingFailoverRegistry.Process` lets the UI server see the collector's
live coordinator in desktop mode.

`CrossProviderToleranceEndpoints` serve `GET`/`PUT /api/quality/cross-provider/policy` (bounds,
defaults, audit; `ModifyConfig`, rate-limited, reason required when loosening, atomic audit, live
apply reported through the change status) and `POST /api/quality/cross-provider/preview` (one
symbol, two non-simulated historical providers, at most 30 days, about two provider calls).
Preview resolves the symbol's exchange-session calendar from retained Security Master identity and
the operational trading calendar. Shared missing sessions appear as coverage gaps; unavailable calendar
evidence is explicit and cannot be presented as a clean comparison. Focused coverage:
`CrossProviderToleranceEndpointTests`.

Preview uses the monitor's symbol-to-asset-class lookup and returns `resolvedAssetClass` with
the effective tolerances. A missing class uses the base thresholds. The optional `assetClass`
assertion returns a validation error before provider calls when it differs from the lookup.
Omitting the draft policy uses the monitor's current policy, or the saved policy on a host
without the monitor.
Whole-document saves cannot change `DataQuality.CrossProvider` or its audit.
Rule deletion requires a JSON body with an operator-supplied `reason` and retains the removed
provider chain and thresholds atomically. Recreating the rule cannot erase that deletion evidence.

Configuration saves validate under the shared write lease before atomic persistence. Ordinary UI
saves refuse tenant-posture changes, plaintext credential edits and live brokerage activation;
changes to price adjustment or Canonical resolution require an explicit archive/series confirmation.
`GET /api/config/changes` and configuration-save responses expose field names and `Live`,
`ReconnectProvider` or `RestartHost` impact. Managed provider, Alpaca feed and failover saves
also return their own revision and any collector status for affected streaming settings. The shared
read route includes application evidence only for the matching revision and active collector.
Browser Settings and Data poll the same status and can inspect revision ID, hash, collector ID,
application time, and affected paths. The remaining local pending status lasts for the host lifetime.

Provider edits that require credential ownership validate a frozen snapshot before ordinary
settings validation. Both data-source aliases return safe HTTP 400 errors for invalid settings.

The credential setup controls use `POST /api/providers/{providerId}/verify-draft` for Alpaca,
Polygon, Tiingo and Finnhub. Draft tests use fixed read-only requests and return a bounded result.
Save and saved re-verification remain separate credential operations. Credential status includes
the vault's rotation date when available.

`PUT /api/config/alpaca/feed` changes the equity feed for the host at the next restart. SIP
requires a successful market-data probe using the selected owned Alpaca runtime credential.
The save checks the binding and credential generation again under the configuration write lock.
Ordinary settings writes direct new SIP selections to the feed editor.


The browser's fixed-income journeys use shared permissioned adapters rather than calculation-only
entry points. Bond settlement preparation resolves an optional service explicitly (503 when absent)
and returns exact decimal strings. Curve definition/history/publication and curve valuation retain
their existing Security Master permission boundaries and also serialize financial decimals exactly.
Yield analysis accepts an exact retained terms version; curve inputs belong to DCF valuation.

Accrual-schedule adapters expose the recurring store/planner/runner through scoped definition,
preview, configuration and due-occurrence actions. Reviewed fund-account scope is carried into
period/subject authority and journal dimensions for account-owned and sleeve-owned books.
Canonical amortization adapters resolve the lot,
acquisition policy, retained reference evidence, current book/period and versions before calculating
an occurrence and its schedule. Reviewed fingerprint checks precede immutable asset journal draft
intake. Draft creation retains the exact reviewed occurrence lineage on the authoritative position
without changing acquisition history or posting economics, and preserves its full dimensions;
journal validation, independent approval and atomic posting retain their authority. No
preview alone grants journal or lot mutation authority.
This browser amortization handoff supports matching acquisition/functional currencies at unit
acquisition FX. Other lots are refused before calculation or source retention because the current
governed journal handoff cannot preserve their transaction-currency posting evidence.

Provider-backed bond discovery requires tenant scope and Security Master read permission, uses
Alpaca's fixed-income filter and authoritative error propagation, and exposes modification permission
separately for candidate staging. The browser stages the reviewed identity through the existing
retained asset-information upload; discovery never supplies approved economic terms. Tests use
synthetic fixtures; live provider behavior remains untested.

Production and packaged/customer workstation credential setup and compatibility routes require
explicit retained connection ownership. Provider-wide status cannot claim readiness from unassigned
secrets; selected-connection status and mutations use the scoped vault. Legacy execution/module
adapters refuse unowned credentials in these compositions, while unflagged development retains its
legacy compatibility policy. Bound production operator mutations require proven runtime stop/drain;
the default host returns an actionable maintenance conflict before changing credentials or ownership.
Owned disabled connections support credential setup and status reads consistently; execution and
verification still require an enabled connection. Refused maintenance leaves prior runtime status unchanged.
Provider-owned conditional refresh remains scope/generation checked and can finish during drain.
See [credential operations](../../docs/operators/provider-credentials.md).

Completed empty bond lookups return `available: true`; failed lookups return HTTP 503 with
`available: false`, no candidates and a stable `failureReason` describing unavailable credentials,
transport, malformed payload, incomplete response or throttling.
Discovery holds the retained configuration lease through dispatch and requires an applied Alpaca
runtime binding owned by the authenticated tenant. Missing, deleted, inconsistent or pending
bindings refuse before HTTP; a different tenant cannot use the host's selected provider credentials.
Null configuration documents and noncanonical credential environments also report unavailable
credentials and release the configuration lease before returning.
The complete lookup has a 20-second deadline and preserves caller cancellation. Expiry reports
`lookupTimedOut` and releases the configuration lease; blank queries refuse before provider probes.

Visualization services are registered through the existing workstation composition and endpoint
map. Private-capital observation and broker-assessment imports use dedicated permissions and
authenticated tenant/company plus entity/account checks. The former verifies retained source
document bytes and stores immutable register/snapshot/import records; the latter retains the
original report and its exact basket/account identity. Neither enters issuer-side call capacity,
reserves trading collateral or submits an order. Corporate-action calendar reads use a date-range
query before paging, while deadline capture reuses the case evidence/version/idempotency path.
Operator source-entry and recovery procedures are in `docs/operators/financial-visualizations.md`.

`BondWorkflowConnectionReadinessService` joins exact tenant-owned connections, credential status
and applicable input-specific entitlements. It reports identifier, terms, holdings, quote, fixing,
inflation, factor, rating, curve and execution coverage separately. Connection verification never
promotes a workflow to `LiveVerified`; deterministic imports and live provider evidence remain
distinct. Brokerage position projections preserve accrued interest and cost-derived mark labels.
Brokerage sync checks link identity, environment and connection before using retained projections,
activity history and source evidence. A new explicit link has its own inbox and balance source
segment. The legacy source `brokerage-sync:<provider>:disjoint-components-v2` gains the scope key
after the provider for scoped reads. Only reported cash and equity can produce a shared balance.
New balance snapshots separate known
signed accruals in the balance currency from securities, preserving the provider equity total.
Unknown accrual allocation stays in the full remainder. The explicit source version preserves
legacy snapshot performance arithmetic without rewriting retained snapshots or raw positions.

The shared bond account endpoints bind account-owned book/tenant/company scope, retain plans and
comparisons, project collection exceptions into governed casework, and keep preview/preparation apart
from posting. Performance imports read exact accepted vault documents; current cash/FX authority is
reverified before consumption. See [routes, typed source JSON and book policy](../../docs/operators/bond-workflows.md).
Lifecycle close-lock replay derives its action from the matched retained transition and rechecks
the authoritative hard-closed period. Evidence-index warnings retain operation and failure type,
without raw scoped paths or parser exceptions. Explorer dimension filters include the retained
intercompany agreement GUID.

`BondProviderIntakeService` connects operator-triggered bond ISIN/CUSIP discovery to OpenFIGI without
resolving ambiguous candidates, and typed FRED intake to the retained market-input service. Exact
independently reviewed provider-trust binding bytes supply the series/index/unit mapping; source
review is rechecked after fetching. The service archives and reopens exact provider-response JSON
through a tenant/company-scoped content-addressed store. API responses keep the separate
`LiveUntested` evidence status.

Run ledger summary, journal and trial-balance endpoints accept an inclusive `asOf` economic
timestamp after the existing tenant/company run-access guard. The accounting-package download
endpoint exports the authorized retained journal in CSV, Excel, Parquet or Arrow; lot reports
require an exact retained valuation cut. Its availability table distinguishes absent lot evidence
from measured empty schedules. Temporary export files are removed after ZIP construction. The
paper-accounting reconciliation host is registered after the shared portfolio registry.

Daily valuation carrying-value reads use the durable store's as-of trial-balance capability,
which can combine an immutable period-close checkpoint with subsequent journal activity.
Compatibility stores retain journal hydration. Both paths preserve entity scope and distinguish
an absent securities account from a retained account whose balance is zero; integrity failures
are propagated before a valuation draft is prepared. Trade-fill journals without a recorded ledger scope name no entity, so
`EntitySecuritiesLines` attributes such lines to the requested entity unless another entity posts to
the same account; the carrying-value evidence then carries `includesUnscopedLines=true`.
`ClosedPositionMarkReader` finds sold holdings whose marks are still carried and returns them as
zero-quantity positions, only when the ledger holds no cost for them. The rest become
`DailyValuationPositionResolution.Notes`, which the schedule reports without blocking.

Fund workspace research-ledger reads hydrate archived journal details only after the fund and
selected-run filters admit a run, then recheck its run, fund, archive hash and retained count.
A configured durable journal store remains authoritative, including when its book is empty.

Intercompany accounting profiles link to the canonical legal registry through exact approved
GUID/version/payload-hash pins. Legal terms and independent legal approval remain in that registry;
profiles own operational templates, party-book/account mappings and bounded validity only. Native
legal line dimensions and accounting-profile dimensions remain separate through storage, review,
source evidence and both workstations. See [the implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

Consolidation transition routes retain a server preview for independent reopening/review and an
exact-fingerprint activation receipt. They check both books' current tenant/company ownership;
workstation clients cannot supply preparer identity or silently replace the reporting path.

Entity timelines, intercompany agreements, role bindings, legacy attribution and counterpart
proposal delivery share host read models and existing journal review APIs. Consolidation projects
server-authoritative gross/proposed/posted/actual/preview values and separate FX/rounding evidence.
Browser and WPF consume the same seams; destination permissions remain authoritative.
An accounting arrangement the tenant registry no longer returns fails only its own proposal in
counterpart delivery and is classified `AgreementAuthorityUnavailable` in the aged-break list.
Delivery, linking, repricing preview/apply and the aged-break list each check tenant and company
inside `IntercompanyProposalDeliveryService`, not only at the endpoint: a company-bound book owner
must match the caller's company, and a book with no company binding is open to its tenant.
A delivered counterpart's treasury label `IntercompanyMirror` is a classification, not a fund event:
on a draft with a server-retained proposal identity the workbench does not require a fund event
identity or capital account for it, keeps it as the posting's source event type and does not write
it as treasury fund-event metadata, so the counterpart can pass ordinary review and posting.
See [intercompany operations](../../docs/operators/intercompany-entity-controls.md).

Entity lifecycle revisions, book-control preflight/activation, and controlled-close authorization
use shared endpoints in `LedgerEndpoints.EntityControls.cs`. The manual journal workbench
authorizes only an exact approved draft with retained obligation evidence and a reviewer other
than its preparer. Posting retains the authorization identity and rechecks its economic hash at
the ledger boundary, so browser and WPF clients consume the same policy.

Financial Record Explorer agreement ID and version filters compare the bound `Agreement` and
`Agreement version` detail fields exactly, including saved-view dimension filters. Version `1`
does not admit version `10`, and unrelated evidence text cannot supply a missing agreement identity.
The shared reader exposes both agreement dimensions in its filter choices.

All ten storage handlers that require `StorageOptions` resolve them explicitly from the request's
server service scope; missing registration fails before filesystem access. Request bodies cannot
supply the storage root, and tier migration rejects a source outside that configured root.
Financial posting adapters construct trusted
commands with server-derived actor, scope and origin while retaining reviewed evidence. Undefined
origin values downgrade to nonhuman authority and cannot post a reviewed human candidate.
Manual journal lifecycle requests are constructed with all fifteen contract fields, replacing actor,
tenant/company, report principals and origin with server-resolved authority. The action resolver
admits eight defined actions: Validate requires ledger read permission, while Submit, Approve,
Reject, Post, Reverse, Rebook and LockAfterClose require certification permission. Undefined actions
are refused before service invocation; the supplied actor remains a separate audit assertion.
The combined storage and posting-authority regression slice passed 136 of 136 cases with zero
skips, including all 25 new lifecycle cases and all 37 storage endpoint and migration cases.
Unavailable fund-registry diagnostics retain the failure type without fund identities or exception
payloads; tenant lookup and downstream authorization retain their existing responsibilities.
The legacy reporting query context exposes its conversion to the Reporting-owned contract so
the host facade can use the leaf read-model assembly without duplicating scope mappings.

Large workspace implementations have explicit responsibility seams: `FundReportArtifactRenderer`
owns deterministic branding and JSON/CSV/XLSX/HTML/PDF rendering, while
`FundOperationsWorkspaceReadService` retains scope, authoritative reads and governed report
coordination. `ReportingScheduleStore.cs` owns schedule persistence and compatibility adapters;
`ReportingScheduleService` owns execution orchestration. Workstation route registration is split
into operations-continuity, reconciliation and Security Master read modules, retaining the same
route order, tenant-scoped group and per-route authorization. These seams preserve public contracts
and do not create another source of financial or workflow authority.

`SecurityMasterEndpoints.CashDividendAttestation` exposes the bounded, default-off regular USD
dividend-declaration workspace. Commands derive the case, tenant/company, actor and capabilities
from the interactive session and retained case; supplied mismatches are refused. Enabling binds
existing receivable/income accounts and the exact promoted native rule from the authoritative
preview, with separate declaration-administration and financial-configuration grants. Attest and
post remain separate commands and retain preparer disclosures. Current scoped readers can retry
exact retained commands after write-grant loss; native services decide whether a command is replay
or a new effect. Persisted history and declaration withdrawal remain available with the policy off
or the readiness composition unavailable. `CorporateActionCashDividendAttestationEndpointTests`
uses synthetic TestServer fixtures to pin these boundaries.

Intercompany agreement routes under `/api/fund-structure/intercompany-agreements` require resolved
tenant/company scope and access to every legal entity disclosed in the retained record. The shared
service binds independent review to frozen terms and accepted, byte-verified Evidence Vault artifacts.
Missing PostgreSQL registry authority returns unavailable rather than substituting a local store.
The source-line drill-through additionally requires ledger-report authority and an owned entity book;
it shows exact posted legal provenance. Separate accounting-profile and role controls govern
counterpart draft delivery and versioned consolidation matching.
`MERIDIAN_INTERCOMPANY_REFERENCE_AUTHORING_ENABLED=true` exposes reference-authoring capability only
when posting authority is registered; validators remain mandatory regardless of this rollout switch.

Observed bond-fixing retention and selection routes require workstation tenant scope and Security
Master permissions. Writes re-fetch the exact-date provider observation, check the bond's current
version/index/currency and contractual reset, and retain immutable evidence. They do not amend
terms or publish forecasts. Analytics accepts explicit observed-fixing receipt UUIDs; missing,
stale, ambiguous or cutoff-ineligible selections block rather than falling back to a latest value.

Fixed-income HTTP responses for bond reference, analytics, migration, pricing and curves emit CLR
decimal amounts and rates as invariant decimal strings. This transport-only serializer leaves
canonical retained receipt bytes and hashes unchanged; identifiers and integer versions retain
their types. Raw provider JSON remains source evidence. Precision checks cover the actual analytics
endpoint, exact browser request binding and response parsing/display.

The typed rates observation and ingestion routes preserve source units, observation and vintage
dates and transformations. Ingestion re-fetches selected facts, enforces currency/index agreement,
and stamps the authenticated reviewer before immutable curve publication. Generic curve publication
cannot attach verified rate evidence. Observed fixings become forecasts only through an explicit
assumption. Treasury constant-maturity yields require an externally reviewed construction and
explicit discount factors; the endpoint does not bootstrap them implicitly.

`PostedStrategyRunLedgerSource` authorizes account/book ownership and selects only posted journals
whose `strategy.runId`, strategy and financial-account provenance agree with the retained run.
An unspecified book selects only a unique primary book; invalid scope metadata never falls back
to another book. Account-only financing is not allocated to a strategy without retained authority.

`GET /api/ledger/periods/{periodId}/close-snapshot?periodVersion=<version>` returns the verified
immutable close population for the selected version (latest when omitted), after ledger read
permission and exact tenant/company book ownership checks. A failed content hash returns 409;
missing historical snapshots remain absent.

`GET /api/ledger/books/{ledgerBookId}/periods/{periodId}/month-close/evidence?periodVersion=<version>`
serves [the locked month inspector](../../docs/operators/monthly-close.md#inspect-a-locked-month) for a
signed-in operator with ledger read permission and verified book ownership. Use the version string from
the selected period in `GET /api/ledger/books/{ledgerBookId}/month-close`. It must still be hard closed
at that version. Changed or invalid locks return 409, absent or foreign records return 404, missing
snapshot support returns 501 and a transient read failure returns 503. Set `history=true` for other periods through cutoff. The optional `referenceId`
matches exact journal, line, security, instrument and source IDs. `offset` counts matching journals in
snapshot order. Advance by the returned journal count until `matchingCount` is reached. A page preserves
whole journals, decimal strings and the full snapshot digest. The digest binds the complete retained payload across all pages.

`GET /api/ledger/books/{ledgerBookId}/fiscal-years/{fiscalYear}/close-plan` returns the read-only
fiscal-year close plan (`FiscalYearClosePlanBuilder`) after the same read permission and book
ownership checks. It is derived from retained hard-close snapshots only; missing, open, stale or
tampered periods return a plan with named blockers, no balances and no hash. Reading never posts or
closes. See [fiscal-year close](../../docs/domain/fiscal-year-close.md).

`POST /api/ledger/period-adjustments/prepare` accepts `ledgerBookId`, `sourceJournalEntryId`,
`targetPeriodId`, `accountingDate`, `intentId`, `reason` and optional `reversePeriodEndMark`.
It resolves the posted source in the selected book, requires a hard-closed source and a later
explicit open target, and queues an independently approved inverse draft. The original journal and
closed workbench record remain unchanged. Native book-currency sources are supported; missing or
foreign currency evidence is refused. The same intent replays; changed source/target/reason/policy
conflicts. Source period, original date, reason and policy survive into posted journal metadata.
The `reversePeriodEndMark` option requires retained validated mark evidence, a period-end source
and the immediately following period's first day. Delta carrying-value marks remain the default.
`POST /api/ledger/period-adjustments/schedule-mark-reversal` accepts the same request with that
explicit policy enabled and retains a one-time UTC due date in the existing durable automated
journal schedule store. The source period must be a calendar month. No draft is created before
due; the existing hosted scheduler prepares the ordinary review draft on the next-period date.
Restart replay of an incomplete running claim returns the same draft identity. Policy/source/target
changes under the same schedule identity conflict. Scheduling never approves or posts a journal.
New native workbench journals retain explicit identity currency on every leg.

Posted prior-period adjustments can themselves enter the ordinary reversal or rebook lifecycle
while their target period stays open. Generated corrections retain the original closed-period
root and a server-bound immediate predecessor, with new approval and posting identities. A rebook
contains the predecessor's inverse plus the reviewed replacement; unchanged terms have zero net
effect. Validation compares the materialized inverse accounts, amounts, native currency and
dimensions with the immutable posted predecessor, so a later chart-mapping change blocks rather
than redirecting the reversal. Serialized draft saves cannot replace that authority or lineage.

Every workbench rebook, not only prior-period and opening ones, carries the predecessor's exact inverse
(`rebook-inverse-N`) plus the replacement (`rebook-replacement-N`), so the original is never counted
twice; a rebook with no replacement lines nets to zero. For an ordinary rebook whose source is a retained
workbench draft, validation raises critical `manual-je.rebook-inverse-required` when the inverse lines no
longer reproduce the source's posting economics.

`AutomatedJournalIntakeRunner` also queues two lot- and close-bound drafts. `RunShortCarryIntakeAsync`
(`POST /api/ledger/journal-automation/short-carry-intake`) proves a borrow-fee or payment-in-lieu
instruction against the open short lot and queues an `Expense` draft. `RunPartnershipWaterfallIntakeAsync`
(`POST /api/ledger/journal-automation/partnership-waterfall-intake`) allocates a soft-closed period's profit
from the named retained earnings to partners' capital, capped at its posted balance, as an adjusting draft.
See `docs/domain/short-carry-charges.md` and `docs/domain/partnership-waterfall-allocation.md`.

Direct statement-run creation resolves its fund profile, ledger book and period through
`IStatementReconciliationIntakeAuthority` (409 on refusal) and refuses to create a run without that
server-resolved scope. Payment initiation binds an optional `LedgerBookId` only for a book the
authenticated tenant and company own, recording the server's tenant and company with it.

Focused coverage: `PeriodAdjustmentPreparationTests`, the governed mark-to-preparation case in
`AccountingConfigurationServiceTests.PeriodAdjustmentPreparation`, and `LedgerPeriodCloseSnapshotTests`.

The accounting completeness read control compares independent retained source populations with
the exact book, period, aggregate and financial-account journal scope. Paper sessions require a
persisted accounting binding; loan history requires a retained loan-to-book binding and lending
read permission. Asset-event sources use the scoped spine enumeration. Missing lineage, unsupported
source versions or unavailable readers report incomplete coverage rather than an empty successful
population. Loan reversal events retain their own source identity and count their adjustment
journals separately from the original accrual.
Paper-account completeness reads every retained session bound to the exact book, period,
aggregate and account, including closed sessions. An optional `sessionId` verifies a scope
anchor; it never narrows the shared journal population. Per-source `CoveredSessionIds` reports
the sessions actually covered. Unknown source receipts remain breaks, and unavailable financing
ownership or ambiguous session lineage reports incomplete coverage.

Broker account imports are available at `POST /api/portfolio/import-runs` and the scoped
`GET /api/portfolio/import-runs/{runId}` read. The command binds a retained financial account,
ledger book, accounting period, observation date and explicit provider account. Retried IDs resume
the saved population and checkpoints; changed commands conflict. Opening balances reserve one
account/book source and enter the ordinary manual journal approval queue, preserving the complete
source even when subscription filters exclude assets. Workstation saves cannot change the retained
opening economics, source account paths or reservation key. Configure the source chart mapping
before intake; an accounting-role correction requires the governed correction workflow.
Opening intake retains the selected book's accounting basis, including parallel Tax books,
and posting retains the book's authoritative accounting policy and version.
Opening header and line entity dimensions come from the retained financial account. An absent or
changed entity blocks intake instead of borrowing the account ID or adding a placeholder entity.
Mixed-symbol openings retain active, same-currency Security Master identities and approved mapping
provenance on every instrument line. The shared append guard checks each line independently; a
mixed header never substitutes a single instrument identity for the full opening population.
Closed-source inverses and later reversal/rebook corrections retain approved per-line Security
Master identity and version for every instrument. The workbench's retained authority and the
transactional journal verifier both check the source, basis and exact native inverse before posting.

With a durable journal store configured, provider reconciliation additionally compares posted
cash and canonical open-lot quantities/cost against the broker. Cost uses retained acquisition and
governed basis adjustments, excluding mark-to-market carrying-value changes. Missing lot evidence,
unproven FX/price conventions, later activity relative to the broker cutoff, and changing journal
populations are blocked comparisons. These results join the existing retained break queue, tolerance,
aging and casework workflow. The new comparison does not imply historical lot replay.
An unavailable posted line blocks the run, and institution-reported balances (brokerage sync, Plaid)
never act as the internal ledger. On one as-of date, a later sync reuses an open case while the
amounts are unchanged: both sides of a complete break, or the amount of a dividend or other event. A
break with only one known side, and a holding's corporate-action coverage case, are reused even if
their figures move. See
[when a comparison may report a match](../../docs/reference/ledger-journal-store.md).

`Ledger:DailyReconciliation` configures the comparison-only background clock: `UtcHour` (default 23),
`RetryMinutes` (default 15), and `Targets` containing `TenantId`, `CompanyId`, `FundProfileId`,
`AccountId`, `AmountTolerance`, and `ProviderStaleAfterMinutes`. Each due provider target rechecks
retained fund/account ownership, enters explicit tenant authority, and executes shared reconciliation
with a deterministic account/date operation ID. Restarts recover the same retained operation.
Failures retry at the configured interval against the evidence retained by then; a blocked result is
final for the day and logs a warning. Provider freshness comes from retained broker sync.

The same worker also compares durable simulated paper sessions when there are zero provider targets.
It uses the regular exchange close, including early closes, and resumes from the last retained
session/account cutoff. Each receipt preserves cash and retained lot coverage breaks for review.
`GET /api/execution/sessions/{sessionId}/reconciliation` reads the most recent retained result
for an authorized fund account or an administrator's local simulation. Set the optional
`cutoff` query parameter to an ISO 8601 instant for an explicit as-of comparison. Approval and
adjustment authority stays with governed casework.

## Full journal reads and portable exports

The run ledger API adds `/api/workstation/runs/{runId}/ledger/entries`, `/accounts`,
`/trial-balance/as-of?asOf=<ISO-8601>`, `/running-balance?accountName=Cash`, and
`/symbols/{symbol}`. Full entries include immutable debit/credit legs and audit metadata.
Journal and symbol reads accept `from`, `to`, `offset` and `limit` (default 500, max 10,000).
Account reads accept `asOf` and `financialAccountId`; running balances retain the opening balance
before `from` and require an unambiguous account identity. Optional `accountType`, `symbol` and
`financialAccountId` qualify that identity; an empty symbol/account-id selects the unscoped bucket.
All reads retain the existing run permission and tenant/company visibility filters.

`POST /api/workstation/runs/{runId}/ledger/export` and
`POST /api/ledger/periods/{periodId}/journal-export` return CSV or Parquet journal lines.
The body is `{ "format": "csv", "accountMapping": { "Cash": "1000", "Capital Account": "3000" } }`;
omit `accountMapping` to use Meridian account names. A supplied map must cover every exported account;
missing or blank mappings fail the export. Mapping only changes `external_account`, retaining the
original account. Export requires `ExportData` alongside the relevant run/ledger read permission.
The posted-period path resolves book ownership through the existing tenant registry and includes
stored policy, rule, source-event and approval envelopes. Both formats preserve full metadata,
dimensions and currency JSON using source-generated contexts. Decimal amounts are invariant decimal
text in Parquet as well as CSV, retaining precision across external readers. CSV text uses the shared
spreadsheet formula guard. These downloads do not submit entries to any external GL provider.

Recurring fixed-income accrual admission follows the catalog's `SupportsRecurringFixedIncomeAccrual`
capability, currently Bond and StructuredCredit calculated fixed-rate schedules. A `FactorAmortizing`
descriptor requires retained interest segments even when its current factor is one.
Versioned interest segments retain the principal and factor that earned each coupon
portion. The scoped ledger history read supplies daily `FaceValueLot` holdings from the coupon
start, including closing disposals and the last interest day before a full principal paydown.
The bridge applies each lot's open share and factor once; cumulative coupon rounding ties across
accounting windows. Missing face terms, incomplete history, and source/lot factor disagreement
block the calculation. The result is an approval draft, with principal cash movements excluded.
The typed calculation captures a retained v5 receipt using the selected security version and
passes that same projection to the bridge without another source read. Its receipt hash and model
survive in the draft's structured recurring source evidence and evidence links across restart.
Review and posting compare those exact bytes with the occurrence's independently retained digest;
changing a receipt and recomputing only the draft digest cannot authorize it.
External, floating and declared-schedule posting gates remain. Catalog admission does not resolve
a missing rate unit: an undeclared non-zero Bond coupon still blocks, and a declared schedule
remains outside posting until its existing evidence-retention and journal-identity gates are met.

Security Master trust snapshots include read-only `Governance` evidence from the effective
`ISecurityMasterGovernanceRequirements` snapshot: profile, source, restart latch, enforced review
requirements and ignored contradictory configuration. Browser and WPF show the same host decision;
an unavailable requirements seam remains unavailable rather than implying Standard defaults.
The snapshot also carries the selected terms' Base cash-flow calculation blocker at the snapshot's
evaluation time through `GetProjectionBlockerAsync`, a passive read that retains no receipt. Typed
signed-interest refusals remain visible to both clients and prevent payment, cash-flow, ledger and
close readiness; current reads never recalculate a legacy receipt to obtain it.

`Evidence/SinglePrincipalAttestationStore` retains separate preparer assertions, declaration
history, revocations and audit events in a scoped atomic snapshot under a cross-process lease.
`SinglePrincipalAttestation:EnableEvidenceAcknowledgments` and the separate
`SinglePrincipalAttestation:EnableDraftChecks` both default to `false`. Enabling either requires a current
declaration bound to the authenticated human and explicit declaration/read/attestation grants;
no built-in role receives them automatically. The company-scoped adapters support
`ATTEST-EVIDENCE-ACK` and an explicit version-2 `ATTEST-DRAFT-CHECK` on a retained Security
cash-flow calculation bound to its original human preparer. Legacy unbound runs are ineligible.
Book-scoped generic subjects and economic effects remain excluded from this file store; the
native cash-dividend lane above has a separate book declaration, policy and transaction boundary.

`EvidenceAttestationSubjectResolver` verifies retained document bytes and tenant/company scope,
binds the current source and document operands, and refuses incomplete, conflicting or unsupported
extraction checks. Each acknowledgment creates its own preparer assertion; it does not alter the
source creator, ordinary document-review state, accounting approval, posting state or coverage
classification. Fixture evidence stays labeled synthetic and an absent fixture marker stays
unclassified. The shared receipt carries "Attested by preparer — not independently reviewed".
It retains the exact evaluated JSON snapshot and its hash, so subsequent document-review changes
do not erase the operands confirmed by the preparer. Current source-read permissions apply to
history and command replay. Original source identity retained in the receipt permits authorized
corrective revocation after withdrawal or source corruption; it does not establish current support.

`Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs` maps the workspace, subject preview,
declaration, receipt and revocation routes under `/api/workstation/evidence/attestations`.
Browser and WPF controls consume the same classification and scope. New acknowledgments require
the preparer grant plus reporting modification; new draft checks require the preparer grant plus
Security Master modification. Corrective revocation by the original attester needs the respective
domain modification permission and current source-read access, without a fresh recording grant.
The original JSON receipt/declaration export retains its original bytes after withdrawal and
revocation; current applicability is assessed separately.
Focused synthetic tests are `SinglePrincipalAttestationStoreTests`,
`SinglePrincipalAttestationAdditionalTests`, `SinglePrincipalAttestationEndpointTests` and
`EvidenceAttestationSubjectResolverTests`. They do not establish economic-policy acceptance.
The [policy disposition](../../docs/product/history/single-principal-attestation-policy-proposal-2026-11-02.md#12-development-disposition--2026-11-12)
records the development scope and outstanding acceptance evidence.

`PreparerAttestationEvidenceProjectionService` attaches separate evidence-task disclosures to
exact visible retained documents. A trusted server read context supplies scope and source-read
authority. Manifest route/digest or exact retained artifact path/digest/canonical-subject matching
prevents identical source bytes from transferring an acknowledgment to another document. Current
applicability reuses the byte-verifying resolver; historical, stale, revoked and unavailable
assertions never change evidence readiness, ordinary approval, proof-layer coverage or financial
Verified Coverage. Receipt counts describe tasks only; denied or corrupt history reports unknown
counts rather than zero. Evidence manifest exports freeze that projection, its original declaration
and dated source assessment; later withdrawal or revocation does not rewrite retained bytes.
Focused coverage is `PreparerAttestationEvidenceProjectionTests`.

`CorporateActionCashDividendReconciliationSupport` requires retained sided statement membership,
completed recovery-checkpoint hashes, verified Evidence Vault bytes and recorded security identity.
It bridges a prior statement to the entitlement cutoff only when the complete canonical lot IDs,
accounts and quantities are unchanged. A second deterministic read rejects source, checkpoint,
population, queue or lot drift. Completion badges and inferred symbols cannot supply this proof.
Amount-proof readers preserve the native journal's distinct preparer classification in posted and
frozen report populations. Unknown bindings cannot receive ordinary-approval credit; task counts
do not define a financial coverage denominator.

Margin Control Center reads and certifications are tenant-scoped: `GET /api/workstation/reconciliation/margin-control` and `POST /api/workstation/reconciliation/margin-control/certifications` require tenant and company scope and show or certify only retained snapshots whose import was recorded against an active fund account whose fund is held by the caller's tenant and company, and whose external account id matches (case-insensitively) one of that same fund account's identifiers: account code, custodian sub-account number, bank account number or IBAN. External ids are unique only within a provider, so an id match alone never admits another tenant's evidence. Both routes fail closed: they return 403 when the tenant context, `IAccountQueryService` or `IFundProfileTenancyRegistry` is unavailable; a fund whose ownership cannot be resolved contributes no accounts; evidence retained before the importing fund account was recorded is not shown; and certifying a snapshot outside the caller's scope returns the same 404 as an unknown snapshot. `MarginControlCenterReadService.GetAsync` and `CertifyAsync` take that scope as an optional `MarginEvidenceOwner` predicate (recorded fund account, provider and external account id); `null` shows every retained account and is reserved for trusted in-process callers.

Sampling endpoints bound `sampleSize` to 1..100,000, reject confidence or margin-of-error values outside (0, 1), keep at most 50 saved samples in memory, report `no_data` instead of inventing a population of 100,000, honour cancellation while counting, and no longer echo the storage root.

Lean results ingest and auto-export reconfiguration confine request-supplied paths to the configured roots (`LEAN_RESULTS_PATH`/`LEAN_PATH` and `LEAN_DATA_PATH`/`LEAN_PATH`) and no longer echo paths in errors. `MarginCertificationStore` refuses to upsert over an unreadable evidence file. The workstation position-limit rule counts working orders.

`MapUiEndpoints` registers the banking (`/api/banking/*`), ingestion-job (`/api/ingestion/*`) and
money-market-fund (`/api/security-master/money-market-funds/*`) groups. Every route declares its
permission; the groups resolve their services per request (501 when unregistered); malformed banking
and MMF search bodies return 400; `/api/dev/seed/bank-transactions` is mapped only in Development and
Test hosts. The ingestion group exposes reads and Draft job creation only; job state changes stay on
the governed workstation ingestion-operation action route.
Banking approve, reject, currency-remediation and bank-evidence routes derive the action origin from
the authenticated principal (`ResolveTrustedActionOrigin`), so API-key callers cannot pass the
banking services' human-only gate with the body's default `HumanOperator` origin.

The existing bond analytics GET accepts optional `calculationVersion` and forwards it unchanged to
`IBondAnalyticsService`. Omission retains v2; explicit v1/v2 fixed/zero and v3 floating requests use
the service's model admission and typed refusals. The route retains tenant and view-permission
requirements. Endpoint tests exercise actual SOFR pricing, fixing/curve refusals and legacy JSON.

`GET /api/reference-data/bonds/{securityId}/exercise-notices?asOf=…&horizonDays=…&knownAt=…` is the
read-only notice-date watch. `BondExerciseNoticeReadService` loads the retained row the way analytics
does, then `BondExerciseNoticeWatch` lists each declared call or put window as `Upcoming`, `Open`,
`DeadlineElapsed` or `NotStated` within a 1–366 day horizon (default 90). The route has the same tenant
scope and `ViewSecurityMaster`/`ModifySecurityMaster` permission as analytics. Windows record no notice
and grant no exercise authority; an elapsed deadline needs retained notice evidence.
The operator inbox adds undecided notices from `IBondExerciseNoticeStore.ListAwaitingDecisionAsync` for
callers with `ModifySecurityMaster`: a warning when they can decide, information when they recorded it.
The items reuse the `SecurityMasterCoverage` kind and target the asset page. A damaged record adds its own
warning, and `GET /api/security-master/{id}/exercise-notices` then returns `503` rather than a partial list.

The operator inbox adds the caller company's pending bank payments (`PaymentApproval`) for callers with
both `ViewDirectLending` and `ManageDirectLending`: a warning when they can approve, information when they
started the payment. Ten are listed and the rest counted. A failed read adds a `payment-approval-unavailable`
warning. Payments with no recorded company are announced without a count, amount or id. The banking entity
routes answer `404` for a payment that records another tenant or company. See
[Bank payment approvals](../../docs/operators/payment-approvals.md).

Capital-call intake resolves frozen call plans and approved commitment terms from durable
private-capital authority. Legacy caller-supplied totals are consistency checks. Trusted automated
intake alone retains `PrivateCapitalAuthorityJson`; client edits cannot replace it. Draft review
checks scope, dates, amounts and retained bank evidence, while final storage repeats authority and
ceiling checks atomically. Unavailable authority and changed or voided funding sources refuse
intake/review rather than falling back to attested totals.
Native issuance derives called capital from posting receipts for the exact commitment as of the
notice date, so two approved commitments sharing an investor and capital account retain independent
callable balances. Shared approval and posting checks also protect future effective commitment terms
and already-posted future issuance throughout the retained timeline.

## Commitment-to-cash authority

The browser capital-call workbench uses `/api/ledger/private-capital` over the shared
`PrivateCapitalLifecycleService`. Every request resolves tenant/company from authenticated context
and fund, entity and currency from an already-owned entity ledger book. Commitment revisions require
accepted, integrity-verified scoped Evidence Vault documents. Preview and retained-call intake check
the exact open accounting period; journal submission, independent review and posting remain separate.
Amounts use exact decimal text on this HTTP surface.

Native funding requires stable receipt and bank-transaction identities, a supported capital cash-in
classification, matching entity/date/currency/amount, and retained source evidence. The final
PostgreSQL append rechecks bank authority in the same database and records the economic receipt in
the journal transaction. Missing authority, historical capital without opening reconciliation,
unsupported book shapes, and changed preview inputs fail closed. This first slice supports funding
within the call's accounting period; it does not infer legacy openings or execute payments.

`POST /api/ledger/private-capital/bank-observations?ledgerBookId=...` imports a reviewed
`BankEvidence`/`BankStatement` JSON document into Banking. The request supplies only `evidenceLink`
and `documentId`; source bytes supply the positive settled Credit observation. Scope, original-byte
SHA-256, accepted review, dates and exact `NUMERIC(19,4)` representation are checked before retention.
Exact source retries recover the retained observation; changed inputs or collisions refuse. This
operation neither posts cash nor initiates a payment and establishes no live-provider compatibility.

`POST /api/ledger/private-capital/unit-register/preview?ledgerBookId=...` reconciles one
whole-book share class to a hard-closed period. Select the exact period, canonical Evidence
Vault link and accepted `AdminPackage` or `Statement` document ID. The reviewed JSON
conforms to [PrivateCapitalUnitRegisterSourceDto](../Meridian.Contracts/Ledger/PrivateCapitalUnitRegisterDtos.cs).
The `single-class-no-fees-v1` policy projects inception-to-cutoff units from individually
matched subscription and redemption journals. It verifies posted cash, investor capital,
dealing price and units against the reviewed register, and ties class NAV to closing net
assets. The preview includes explicit breaks, both source hashes and the valuation rounding
residual. Posted management or performance fees block a tied result until the applicable fee
state is supported. It grants read-only review and finance staff continue to post and approve
through the governed journal workbench.

Capital-call notices use the existing governed Reporting lifecycle and an explicit deployment-owned
investor-to-recipient binding under `PrivateCapital:NoticeRecipients`. Investor IDs are not assumed
to be login IDs. Each mapping supplies `TenantId`, `CompanyId`, `FundProfileId`, `InvestorId`, and
`RecipientPrincipalId`, and `ReviewGroupPrincipalId`; the configured secure delivery destination is
checked independently. The retained review group supports independent approval and release without
widening the investor audience to other LPs.
Before generation, `CapitalCallNoticeReportingService` reconciles the frozen investor installment
to its exact posted issuance, retaining an operational receipt through
the existing Reporting evidence store. This receipt does not claim accounting-close completion.
Only the named notice template may release its restricted, independently approved operational
snapshot while the period is open; financial reports keep their Final and committed-close gates.
Unrelated close-queue changes do not alter that immutable issuance proof; the dedicated receipt
branch checks exact notice, investor, commitment and source bindings before accepting it.
Generation, approval, release, delivery and cash settlement remain distinct outcomes. Workbench
notice summaries come from retained reporting and delivery records, never browser-local status.

The notice POST body uses `{ "operationId": "<UUID>", "commitmentId": "<commitment>" }`. A retry reuses that exact body and
recovers the exact retained run before reading current call or ledger inputs. The server binds it
to the authenticated actor and full scope/call/investor/commitment identity; collisions refuse. Deliberate
regeneration uses a new UUID. Durable PostgreSQL Reporting create claims and the original
certified parameters preserve one run across concurrent hosts and lost responses; current access
and permissions are still checked on recovery. Configure `MERIDIAN_REPORTING_CONNECTION_STRING`
(or its documented ledger fallback) so `IReportingRunStore` resolves to
`PostgresReportingRunStore`; file-backed compatibility stores do not support notice generation.
Each notice covers one complete posted commitment installment. Multiple commitments for the same
investor in one call receive separate notices with exact commitment/journal filters, and retained
summaries carry `CommitmentId`. The optional selector may be omitted for new generation only when
the investor has one call installment. Existing pending operations whose original body omitted it
retain that omitted-selector body and original hash; adding or changing a selector under the same
UUID is a conflicting request.
An authenticated recovery of an exact retained Failed operation returns HTTP 409 with
`code: notice_operation_failed` and its exact `runId`; the failed manifest and audit remain intact.
For a pending intent, only that confirmed terminal outcome permits the UI's explicit
new-generation action. Other errors retain the original pending intent for recovery.

Focused validation uses the `PrivateCapital` and `CapitalCall` test filters in `Meridian.Tests`,
with `EnableWindowsTargeting=true` and a configured PostgreSQL ledger test connection.

Audit browsing and complete CSV export share one HTTP authority. Execution records remain the
existing retained host feed, with its brokerage-account guard; this is not a full WAL-history
query. Operations timelines require their read permission and exact book/account-to-fund
tenant/company ownership before timeline loading. Mismatched returned identities refuse the
read. Export preserves submitted filters, selected columns and deterministic ordering, labels
the two source namespaces, and refuses an oversized response rather than returning partial CSV.

Workstation chart evidence includes bounded verification histories for exactly owned provider
connections, projected from the existing credential audit without exposing credentials or actor
metadata. Pending audit publication or malformed audit data refuses an apparently complete
history. Retained account balance history uses the unconditional scoped trade-read account guard,
checks every returned snapshot's account, and returns exact decimal component strings with currency,
source and recording time. No account equity total or cross-currency aggregation is inferred.
The maintenance table export adapter reads the full retained execution population beyond the
browser's 25-row window, applies current failed/search/column filters, and includes execution
identity and export provenance. Source retention remains explicit.

Operator triage joins durable attention metadata to the permission-filtered ranked inbox. Assignment
uses the source casework authority where one exists; acknowledgement and snooze are personal and
never clear readiness gates. Commands retain versions, reasons, actor identity and replay receipts.
Blocked/critical work cannot be snoozed; observed escalation permanently cancels an existing snooze.
Account-scoped single and bulk commands carry the selected `FundAccountId`, recheck its retained
ownership, and rebuild that account's source inbox before acting. Exact retries retain the original
command identity; omitted account scope preserves legacy command fingerprints.
`POST /operator/triage/bulk` applies one assign, acknowledge or snooze to 1–100 items, each under
`{CommandId}:{index}` through the same per-item authorization and policy (a blocker still cannot be
snoozed); assign without an assignee, snooze without a snooze-until time, and Unsnooze are refused
with 400 before anything is written.
Production uses PostgreSQL through `MERIDIAN_OPERATOR_TRIAGE_CONNECTION_STRING` (falling back to the
ledger connection); missing persistence disables triage actions explicitly. Synthetic hosts use a
durable file adapter. No notification delivery is implied by assignment or acknowledgement.

Posted-period comparison reads require retained fund ownership for the exact tenant, company and
ledger book. The shared route recomputes filtered totals from immutable journals with exact decimal
transport, policy/currency checks and source population identities. An open period compares the
same elapsed fiscal interval in a completed baseline; missing or too-short baselines remain
unavailable. `measure=ClosingBalances` instead compares cumulative balances: every posting in the
book's earlier periods (by posting period) plus the period's own postings to the cutoff, against the
baseline's full close; postings assigned to a period outside the book make the result Unavailable
rather than guessed. These comparisons never consume the strategy-run simulated ledger.

The Accounting workspace's open-breaks card carries a 14-day history from `OpenBreakHistory`: the
count at each UTC day end rebuilt from break detection, resolution and reopen times in the retained
queue (which keeps every status), with today's live count as the last point. A closed break without a
resolution time, or any day before a reopen (reopen clears the earlier resolution time), is null,
not guessed. No metric snapshots are stored.
The timing-drift card carries a 14-day history from `TimingDriftHistory`: at each UTC day end, the
workspace's most recent runs (six, newest start first) that had started by then, each judged by its
latest retained reconciliation created before then (`IReconciliationRunService.GetHistoryForRunAsync`),
with today's live count as the last point. Run start times never move (a restart is a new run), so the
population is known from today's list, except when that list may have been cut off by the run read
limit and holds fewer than six runs started by then; those days are null. Without a reconciliation
service the card carries no history. The other accounting cards (security gaps, audit ready) have no
retained timestamped source and carry none.

Journal-entry DTOs carry `Execution` lineage from the posting's own metadata: the order id from the
retained `source.orderId` tag (the execution journal's identifier) before the GUID `OrderId`, the
`FillId`, and the `strategy.runId` tag. Nothing is matched by symbol, amount or time.
`GET /api/ledger/books/{ledgerBookId}/execution-journal-entries?fillId=|orderId=` (exactly one) returns
that book's postings recorded from a fill or order, with the period-comparison read checks. Automated
fill accounting records the fill but not the order, so callers also look up fills.

The posted-account running-balance read requires the same authenticated tenant/company and
retained book ownership, including exact returned period, book and fund identities. Its optional
`accountingBasis` selector filters retained journal records before aggregation; the posted-row
browser drill-down supplies its selected basis. Omitting the selector preserves the legacy all-
basis API behavior. Running-balance amounts retain the existing decimal-to-JSON-number
transport; the exact-string comparison transport remains separate.

Close checklist history projects only versioned snapshots retained by canonical workflow commits.
Its shared read endpoint uses exact account/book/fund ownership, verifies mixed legacy/new audit
chains, reports coverage and missing versions, and splits observations across unknown intervals.
Legacy workflows remain history-unavailable until new committed observations exist; the endpoint
never turns current gate state into invented historical progress.
Reconciliation fee drafts receive server-selected `CurrencyEvidenceVersion = 1` and explicit
native-currency journal legs through the existing materializer. Other manual drafts retain their
existing functional and transaction-currency rules. Reconciliation fee drafts retain
their economic source identity and adjusting-entry flag through approval and posting; copies and
later comparison runs cannot book the same fee twice. Independent human review remains mandatory.
Browser saves cannot introduce source fee authority; preparation uses the existing trusted draft
intake, and later saves preserve that retained proof.
Linked reversal/rebook drafts retain source-journal lineage and use separate correction identities.

The opt-in `ThreeWayReconciliationService` retains independent posted-ledger, OMS and broker
operands for an exact authorized account/book/period/cutoff. Its ledger source captures journals and
full historical canonical lot basis in one database snapshot. The existing durable case queue and
statement scheduler own casework and daily execution; stale or missing sources remain blockers.
The browser reads the same protected service routes rather than supplying accounting snapshots.
`ThreeWayFillMatcher` pairs retained broker fills with posted trade-fill journals (activity id,
client order id, then economics) and classifies missing, quantity, price, fee and timing-only
differences with broker activity and journal entry evidence ids. Fill checks are added only when a
source captured fill evidence; incomplete coverage is recorded as `NotCompared`, never as clean.
An optional `BrokerRefreshInterval` lets the schedule runner sync the broker before capture, and
`ThreeWayCorporateActionMatcher` reports broker corporate actions the ledger has not booked.
`ThreeWayReconciliationMetrics` publishes run, check and per-account health series to `/metrics`.

`GET /api/ledger/books/{ledgerBookId}/periods/{periodId}/exports/general-ledger` downloads one
`general-ledger.v1` ZIP from a consistent journal/disposal/open-lot snapshot. CSV, exact text-cell
XLSX, Parquet, symbol P&L and the agreement/hash/evidence manifest share the same captured inputs.
The route requires an authenticated session, `ExportData`, ledger-report read authority,
tenant/company scope, and retained ownership of the book's exact fund. It never falls back to an
inconsistent store.
Approved close marks additionally require Security Master read authority. With that permission,
the latest exact-date close revision is used only if approved; `closePriceSnapshotId` can pin a
specific retained approved revision. Historical Security Master identity/currency and historical
open basis are bound into the export. Unsupported or incomplete P&L operands remain unavailable
with explicit reasons. Responses use `Cache-Control: no-store` and `X-Ledger-Snapshot-Sha256`.

Accounting exposes `POST /api/ledger/automation/grants`,
`GET /api/ledger/automation/grants/{grantId}`, and
`POST /api/ledger/automation/grants/{grantId}/revoke` to `AdminMaintenance` operators.
Activation requires an authenticated actor, exact session tenant/company, an open retained USD
book/period, the current accounting-mapping revision, and policy rules explicitly allowing
evidence-backed automatic fills, commissions, and identified fees. Only synthetic source mode
is supported. Actor and tenant come from the session; assistant activation is refused. Nothing
automatically activates a grant, and historical exact replay remains available after revocation.

Portfolio cash-ladder composition supplies the configured business-day calendars to the shared Instruments scenario engine. Declared issuer-call and holder-put scenarios use retained projection terms and calendar hashes; floating shocks consume retained per-reset inputs. Scenario blockers remain visible through the existing decision-readiness response; no new approval or payment authority is introduced. The optional `engineVersion` query names the engine version the caller expects; any version other than the current one, including the retired `portfolio-cash-ladder-v1`, returns a blocked ladder with no contributions that names the unsupported version rather than falling back silently.

Direct-lending `POST /api/loans/{loanId}/unapplied-cash/apply` and `/unapplied-cash/refund` (PRD-115) are
governed like the other loan mutations: `ManageDirectLending`, the direct-lending mutation rate limit,
fund-scoped write tenancy and command-id idempotency. They return the updated servicing state, 404 for
an unknown loan, and a validation problem when the amount is not positive or exceeds the held cash.

Shared cash-flow preview endpoints expose calculation-only exercise and prepayment scenarios with view permission. Separate retention endpoints require modification permission, bind retries to immutable run IDs, and retrieve the complete replay evidence. Loan retention preserves the existing tenant write gate. Loan preview and retention share the actor-scoped direct-lending mutation budget; exhaustion refuses the request before calculation or retained-evidence access. See [contractual projection](../../docs/domain/contractual-cash-flow-projection.md).

Provider ownership endpoints derive tenant and actor from authenticated context and require credential,
provider and configuration administration. Creation, migration preview, transfer/rollback and host
binding use shared Application services. Lifecycle vault operations revalidate ownership under short
configuration leases; network verification stays outside so rotation can proceed, and returning
results still require the current generation. Security Master snapshot-lot economics use
`Position.ExactQuantity`, including legacy fractional short direction, rather than rounded positions.
Legacy lifecycle secret access requires existing readable configuration. Any retained host binding,
including dangling or aliased selections, prevents provider-wide fallback. Default QuickBooks, Xero,
NetSuite, Plaid, IB Flex and module compatibility runtime composition uses the legacy-only ownership
guard; owned families cannot activate unassigned or options credentials after rollback. Explicit selected-connection verification
continues through the scoped lifecycle. Accounting imports and Plaid item workflows still require a
tenant-aware runtime before owned-provider rollout. Module tests refuse before provider configuration
or probing, and unavailable owned credential metadata does not fall back to environment values.

Source comparison requires a completed recovery checkpoint with matching run/import IDs, artifact hashes and counts, plus executed mapping proof shared by the import and match artifact. Failed or running recovery cannot clear observations. Named SLA calendars load once per host from DataRoot/reconciliation/sla-calendars.json; see the reconciliation operating procedure.
An unfinished recovery refuses publication so the report workflow can retry after completion.
Transaction lineage uses the retained external transaction identity; changed break classifications,
mapped activity, symbols and currencies remain comparison evidence rather than forking its occurrence.

Provider module status and connection tests select one complete credential record, matching runtime ownership. A retained partial or empty record cannot borrow mapped environment fields; only proven absence allows the separate mapped record. The compatibility vault adapter exposes record presence without exposing additional secrets.

Alignment creation and preview share the same bounded, source-attributed OHLCV transformation.
Preview returns coverage and differences with sample rows. Creation returns the complete aligned
rows. The optional preview content hash binds creation to the observed transformation.
The legacy replay start route performs an
explicit `event_count` scan with `playbackSupported: false`. Timed playback, pause, resume, seek
and speed changes return HTTP 501. Start and speed requests reject nonpositive or nonfinite
multipliers. Scan history is bounded to 64 entries, evicts finished scans at capacity, and refuses
additional work while every retained scan is active. File listing, previews, scan status and
scan cancellation remain available.

Replay file previews return an explicit empty JSON error response for malformed persisted events,
including source file/line evidence, and distinguish active/unavailable captures from corruption.
Quant Lab parameter discovery returns HTTP 400 when any globals `Param` metadata is incomplete;
partial extraction cannot authorize the browser run command.

Banking workspace balances, latest source transactions and statement dates use retained header,
revision and sequence authority. Missing or ambiguous balances remain null. Provider bank cash-flow
comparisons project complete authoritative statement revisions before summing; ambiguity produces an
unavailable comparison instead of duplicated income. Governance cash-flow reads return HTTP 409 with
an explicit evidence-unavailable problem when relevant statement authorities conflict.

Fund-structure graph responses require scoped authority for every serialized summary and typed
structural reference, including parent and child IDs retained outside the node presentation filter.
The shared read guard also checks every supplied selector. A narrow account/entity grant cannot
authorize a broader organization graph payload; insufficient authority returns HTTP 403. Matching
organization/business reads remain available with authority for the full serialized scope, alongside
administrator unscoped reads and authorized single-node reads through the focused legacy graph.
Authorization uses current identity grants and
lineage independently of the query's historical `AsOf`; historical data does not supply present
permission. Batched checks reuse the Identity-owned scoped authorization service.

Legacy fund-account queue status, family-office reconciliation and workspace summaries consume the
shared batched retained-result contract. Superseded failures and unverified checks do not count as
active breaks; missing independent evidence still prevents queue sign-off. Family-office readers
recognize the native verified `Matched` outcome while retaining blockers from other active scopes.
Workspace account counts and reconciliation rows share one validated read cut. The reader brackets
the batched result query with immutable, append-only run-history reads, retries a changed run set,
and refuses persistent churn rather than publishing counts against different history. Report-pack
summaries reuse that same captured evidence; they do not reread the run and break lists separately.

Bank-statement CSV imports accept optional positive `line_sequence` and `statement_revision`
columns. Missing sequences retain source file order; missing revisions use 1. Each file must have
unique sequences and one revision, shared by manual uploads and scheduled feeds. Corrected files
declare a higher revision. A file that declares `statement_revision` must also declare its
statement date, through a `statement_date` column or the upload or schedule statement date,
so a re-dated correction still supersedes the original. A declared statement date that differs from the date the
file implies gives the import its own batch identity, so a corrected header can be re-imported
with the same bytes. Provider shadow cash comparisons use the same statement authority as
account reconciliation instead of choosing a balance from arrival order.

The external GL posting endpoints and hosted dispatcher use the PostgreSQL ledger. The routes
derive tenant, company and operator identity from the workstation session. Final ledger report
certification and release check receipts when the book requires external GL confirmation.

`ProviderConnectionLifecycleService` verifies retained Xero, NetSuite and QuickBooks
connections through credential-bound adapters. Each adapter reads and rotates only the
selected connection's secrets; provider-wide credentials never supply scoped verification.
Verification must match both the retained external account and current credential generation,
and the lifecycle retains the authenticated operator identity once for the result.
Xero tenant GUID formats and NetSuite account case/underscore aliases compare by provider
identity; successful results retain the selected connection's exact external-account text.
QuickBooks realms and other provider identities keep ordinal comparison, and vault ownership
keys and exact ownership checks remain unchanged.

Late-adjustment review requires the authenticated operator's built-in role or named role profile
to match the review role retained on the adjustment's materiality policy, alongside ledger mutation
permission and an independent requester/reviewer. Administrative mutation permission does not
substitute for that review role. Daily valuation carries its entity through ledger carrying-value
lookup, retained evidence, draft dimensions, intake, and lifecycle validation.
Previously retained entity-scoped valuation drafts without entity-bound mark evidence require a
fresh valuation assessment before approval or posting.

`LedgerEndpoints.FactorPaydown` prepares exact-decimal previews from authoritative open lots and
book/period ownership. Creating a draft requires the reviewed preview fingerprint, rechecks source
and lot versions, then uses the existing Asset Accounting Event Spine projection and candidate
builder and persists the same journal identity in the manual review workbench. Interrupted handoffs
resume from retained lineage; retries repair a missing workbench mirror without duplicating it.
After a failed candidate build, a fresh preview can bind a replacement undrafted preparation to
the retained predecessor's version and fingerprint. Only the same authenticated preparing actor
can submit that reviewed recovery; the spine revalidates current lots and authority before its
version-checked append. Old previews refuse, recovered exact retries retain the same draft, and
Drafted or Posted events cannot be replaced through this path.
The immutable `AssetAccountingDraft` context preserves source fingerprints, lot instructions and
evidence through review submission. Generic manual edits and corrections refuse these drafts. Draft construction also requires the exact reviewed factor event, lineage and retained
evidence already associated with the authoritative position. An acquisition-only position is not
eligible: read-only preparation does not invent source authority.
Approval and posting use the existing authenticated lifecycle route only when the caller-specific
protocol-1 capability reports support. An independent `AdminMaintenance` approval retains exact
canonical decision bytes, candidate fingerprint and scope in the durable draft/audit command receipt.
The same approver posts: scoped Evidence Vault publication reuses the one exact approval document,
reopens and verifies its original bytes, then delegates exclusively to the canonical candidate
posting service. The canonical `Approved` stage attests when review and retention are both complete;
its timestamp is the later of the actual decision and artifact capture times. The decision receipt
keeps the original human approval time and the Vault keeps its actual later retention time.
A durable approved-state checkpoint precedes that financial side effect; uncertain
responses resume the exact original command while other mutations remain blocked. Actual canonical
journal/atomic-lot receipts alone establish posted status, and recovery verifies the retained journal
before repairing a missing queue/audit outcome. Missing source, Vault or posting authority stays
read-only or blocks posting. Factor prepare/draft routes themselves never approve or post changes.
The manual workbench resolves optional asset posting/source dependencies only when a typed asset
capability, action or financial recovery needs them. Ordinary manual and reporting hosts therefore
do not activate an unconfigured asset graph. Activation preserves dependency-resolution failures;
it never supplies substitute policies or silently treats a broken configured graph as available.

`LedgerEndpoints.AccountOversight` provides shared account-owned ledger-book routes for durable
cash cases, retained replay/assignment, independently approved close-price sets and cash forecasts.
Authenticated tenant/company and retained book ownership establish exact scope; client actor and
tenant assertions cannot establish authority. `AccountCashForecastEvidenceAdapter` supports typed
balance/flow/FX JSON from independently reviewed account Evidence Vault documents. It verifies
original bytes, hashes, review provenance, version and every economic field before capture;
unsupported inputs fail closed. File histories require explicit administrative provisioning.
Corrupt or missing retained history and writer-lock timeouts in either file store return HTTP 503.
See [bounded account oversight](../../docs/operators/account-oversight.md) for route and source
format contracts. These seams do not grant accounting-close or payment authority.
The browser receives exact decimal text through this HTTP transport without changing retained
domain digests. Scoped access context supplies current session capabilities; close-price history
loads all exact account/book/date versions after durable evidence validation.
Close-price capture accepts an optional stable request identity. Identical retries recover the
retained snapshot before price evaluation; changing its immutable command conflicts. The HTTP
actor remains session-derived on both initial capture and recovery. When only the unconfigured
`NullSecurityMasterPricingService` fallback is registered, close-price routes answer 503 instead of empty history.

Security Master override PATCH and decision endpoints return HTTP 409 when another instance
advances the durable workbench generation. The governed workbench endpoints use their existing
conflict response for the same condition. Operators must reload before retrying the edit or review.

The OTC contract model is served by two `SecurityMasterEndpoints` partials.
`SecurityMasterEndpoints.OtcContracts.cs` maps master agreements, collateral agreements, netting
sets and contracts; `SecurityMasterEndpoints.OtcCollateral.cs` maps exposure snapshots (compute
and append under `/otc/netting-sets/{id}/exposure-snapshots`, list and read), collateral balances
and margin calls (issue, and one `/transition` route with an action enum for agree, dispute, settle
and cancel). The collateral routes map only when `IOtcCollateralStore` and `IOtcExposureService`
are registered, so a host without the Security Master database leaves them unavailable. Reads need
`ViewSecurityMaster` and answer 404 for an unknown snapshot or call; writes need
`ModifySecurityMaster`, pass the mutation rate limit, stamp the session actor over any body
`UpdatedBy` and answer 400 on a rule failure. Computing a snapshot for an unknown netting set is a
404; issuing from an unknown snapshot or transitioning an unknown call is a 400, because the store
refuses it as a rule failure. No browser or WPF screen consumes these routes yet; the workstation
collateral exposure read model is unchanged.

Trading readiness includes every supplied acceptance gate in aggregate status and evidence
summaries, including broker execution reconciliation and portfolio recovery. Every non-ready
acceptance gate contributes a live-operation blocker independently of aggregate status, so new
gate IDs cannot disappear from the shared browser and desktop readiness contract.

`LedgerEndpoints.AccountOpening.cs` reviews and posts an account's opening balances. `BrokerFillLedgerScopeReader` gives
broker fill posting the lots of a posted opening. See the [operator guide](../../docs/operators/account-opening.md).

`LedgerEndpoints.StatementTrades.cs` reviews and posts purchases and sales from accepted statements. `BrokerFillLedgerScopeReader`
also holds fills of a security whose statement trades are posted. See the [operator guide](../../docs/operators/statement-trades.md).

`MonthCloseReadService` (`src/Meridian.Application`) lists what one month of a book still needs (`W15-BOOKS-001`). It reads the same controls and close
decision as the lock and adds the comparison of the books with the month-end statement
(`StatementAgreementService`). `ExpectedStatementService` lists the statements an account needs. See the
[operator guide](../../docs/operators/monthly-close.md).

`LedgerYearTaxRecordBuilder` (`src/Meridian.Reporting.ReadModels`) builds the `W15-BOOKS-001` year-to-date tax record from one ledger
snapshot, reusing the per-journal disposal results below. See the [plan](../../docs/engineering/plans/entity-books-plan.md).

`LedgerDisposalTaxReadService` serves the bounded W10-TAX-001 retained-disposal slice through
`GET /api/ledger/periods/{periodId}/journal-entries/{journalEntryId}/tax-results`. The existing
journal-detail browser surface consumes the same shared contract available to other clients. The
endpoint reads only the requested journal within its authorized book and period.
The service certifies economics and holding-period character with `CanonicalDisposalHistoryProjector`,
keeps economic gain, recognized gain and deferred loss separate, and exposes the exact retained
batch policy revision. It never substitutes the current mutable account policy or rematches purchases
on a read. Missing canonical/policy evidence stays explicit; a partial deferral without attribution
across multiple loss parcels leaves their recognized amounts null while preserving certified disposal
totals. Single-loss and fully deferred parcels have unambiguous attribution. Amounts and parcel
quantities cross the browser boundary as invariant decimal strings; display formatting preserves
every retained digit without floating-point conversion or client tax calculations.

Settled means no relieved parcel has a loss, or retained matching exactly covers both loss quantity
and amount. Replacement quantities exceeding the loss parcels fail certification, including for
face-based lots and mixed gain/loss disposals. A known, unsaturated replacement window is provisional
through its inclusive end date and remains provisional afterwards with re-evaluation required.
Neither read time nor batch recording
time proves finalization. Refresh only reads newly retained evidence. Historical loss rows without
retained wash-sale settings remain missing-evidence; this slice adds no finalization workflow,
policy changes, pending-disposal comparison, or WPF surface and does not complete W10-TAX-001.

`ConsolidationWorkbenchService` exposes gross, incremental proposed, posted and actual consolidated
balances with exact source drill-through. The consolidation HTTP routes resolve authenticated scope
and use authoritative PostgreSQL sources. Drafts enter the existing journal queue; the manual
workbench guards submit/approve/post and recovery against changed sources, preserves server evidence
through edits and routes corrections back to the consolidation calculation. Composition supplies a
deferred posting authority that retains ownership and policy locks until ledger commit. Draft
intake rejects intercompany chart accounts with symbol or financial-account scopes. See
[first-slice limits](../../docs/domain/intercompany-consolidation.md).

Ledger managers who can prepare consolidation drafts can also load the manual-journal review
workbench. Both its permission declaration and fund ownership guard accept `ManageLedgerReports`;
read-only ledger report permission remains excluded from pre-posting workflow.

`OnboardingEndpoints` exposes tenant/company-scoped workspaces under
`/api/accounting/onboarding/workspaces`. Authenticated identity owns configuration and capture;
designated independent reviewers record decisions. Exact source selection comes from retained
imports and certified mapping content versions. `OnboardingComparisonSource` composes the existing
opening reconciliation, provider/ledger/NAV, close-readiness and Evidence Vault services. Missing
or mismatched dates and sources remain explicit blockers. No import fallback or posting command
is exposed by onboarding.

Shadow-mode routes under the same workspace prefix designate or withdraw a shadow book, import
incumbent opening balances, explain differences, issue the parallel-run certificate and promote.
`OnboardingOpeningStateSource` supplies Meridian's own start-date balances, NAV components and
positions. `IBookOfRecordGuard` is registered over the onboarding store. `ClosePublicationReadinessGuard`
resolves it lazily and blocks hard-close with `CLOSE_SHADOW_BOOK`, and governed report release refuses
a shadow book. `FileOnboardingWorkspaceStore` enforces one active shadow trial per ledger book inside the
save's writer lease and returns a concurrency conflict to the losing designation. With a ledger
database, storage composition replaces the file store with `PostgresOnboardingWorkspaceStore`, whose
partial unique index enforces the same rule across processes. The command-center read service resolves
the book-of-record guard lazily to report the `shadow-agreement` close-readiness contributor.

`FileOnboardingWorkspaceStore` persists full comparison payloads and frozen readiness packets using
atomic file replacement, writer leases and expected-version checks. Retained history cannot be
replaced or truncated, and corrupt storage fails closed. Packet reads verify SHA-256; historical
replay uses retained inputs without consulting current imports or mappings. New evidence submitted
with assignments or review must already be retained in the comparison or pass scoped Evidence Vault
content verification. The browser consumes this shared state; authority transitions stay separately
governed. See [bounded onboarding](../../docs/operators/external-gl-providers.md#bounded-onboarding).

Accounting close preparation exposes scoped template capture, retained template versions, preview,
and creation under `/api/ledger/close-management`. Each request authorizes the source workflow;
preview and creation also authorize the target book against the authenticated tenant and company.
Mutation actors and action origin come from the trusted session. Target dates, policies, and locks
are resolved by the shared preparation service from ledger authority. The browser submits choices
and a retained preview identity; it cannot submit approved evidence or a prepared plan projection.

Trading recovery uses `LiveBrokeragePortfolioSyncService` to publish account-scoped Alpaca
holdings, cash, buying power, currency and completeness to the existing exposure provider.
A linked identifier is accepted when the gateway recognizes it as a name of the connected account
(Alpaca's account number or its internal UUID), and two names for one broker account cannot bind it
to two local accounts. Authorized account discovery also matches a retained link against a catalog
entry's declared aliases, without widening the authorization filter.
Broker holdings replace local projections for that account; remaining OMS exposure stays reserved.
The mandatory brokerage risk rule blocks missing, stale, interrupted or inconsistent evidence.
An order/fill change, reconnect or restart requires synchronization again. The shared readiness
payload exposes recovery evidence and affected authorized strategy runs; the recovery POST resolves
the retained account link and requires scoped trade-write authority before broker I/O.
Synchronization reconciles the complete broker order book before and after its final portfolio
read. Both reconciliations must be clean and their canonical order fingerprints must match, so an
unfilled external order or changed price cannot hide behind unchanged holdings and cash. Failed
final reads revoke readiness and retain the latest discrepancy report for inspection.
Malformed duplicate-symbol observations remain readable in legacy symbol-keyed portfolio views,
which aggregate their net quantities and P&L. Risk still consumes the original rows and gross
exposure; duplicate evidence remains inconsistent and cannot authorize trading.
See [Alpaca recovery](../../docs/operators/provider-onboarding-alpaca.md#account-portfolio-recovery)
for the fixture and paper-sandbox procedure.

Shared endpoint composition accepts an explicit `IConfiguration` for authentication, persistence,
rate limiting and LEAN settings. Each host retains its own provider catalog and LEAN result records;
fixture hosts can coexist without publishing configuration or endpoint state to the process.
Omitting configuration retains the production environment-based startup contract.

`ReportingIncomeComparisonService` and the `/api/fund-structure/reporting/comparisons` endpoints
provide explicit baseline/current retained-run selection, including governed original/restated
publication labels. Candidate discovery pages through retained history and applies both tenant and
immutable report access policy. The shared Reporting engine supplies all movement explanations;
workstations consume those results without recalculating causality. Authorized candidates load
governed publication evidence in batches of at most 200 within one transaction per batch; comparison
creation reads both governed inputs together. Complete retained history remains discoverable.

Creating a comparison retains both complete manifests, exact supporting rows, methodology
explanation, compatibility decisions, and an explanation-version identifier in the existing
`IReportingArtifactStore`. The response is returned only after the tenant/hash/length receipt and
readback content verify. Reads and contribution drilldowns authorize both retained manifest scopes
against the current caller's claims, verify the content address and envelope format, and use the
retained bytes even if source rows or live run history later change. The endpoint deployment gate
is the existing authoritative Reporting capability. The comparison service is registered only with
configured durable Reporting artifact/governance stores, so local hosts without Reporting authority
still start while comparison routes remain unavailable; no in-memory production fallback is added.

`LedgerReportingAuthoritativeSource` also retains functional currency, optional transaction
currency/FX values, dimensional account ID, journal recording time, activity, and accounting-policy
references with the exact journal/line IDs. Explicit functional currency inconsistent with the
certified book blocks capture; missing transaction FX metadata is never invented.

The Financial Statement Control Pack template (`financial-statement-control-pack`) binds
one book, basis, scope and cutoff to a retained close version for Final runs. It publishes
an XLSX statement table and a matching Parquet companion, with a signed mapping manifest
for the trial balance, income statement, balance sheet, cash bridge and partners' capital.
Supply `fiscalYearCloseReceiptId` in template parameters for an annual pack with its
separate closing transfers and next-year opening amounts. Supply `bookFxSettlementSetId`
when a report depends on a retained cross-book settlement set. The exact approved set must
be complete and its journals must be in the selected book's retained population at cutoff.
For a final period pack, supply `comparisonPeriodId` to include one earlier hard-close period
from the same book. Both closes are retained with the report. The earlier population must
match the current period's retained opening history. Comparisons with divergent restated
history or an annual fiscal close require separate review.

`RecurringJournalRunner` joins `AutomatedJournalScheduledWorker` and the existing journal-intake
path to create one retained human-review draft per recurring occurrence. It holds the durable
claim lease through intake recovery, preserves exact definitions and evidence, and projects both
workstation queues from `IRecurringJournalQueueSource`. `RecurringJournalPeriodAuthority` resolves
the existing PostgreSQL ledger's book/period and fund ownership; `RecurringJournalSubjectAuthority`
verifies active entity/account membership against retained PostgreSQL fund structure. Unavailable
authority blocks generation. The recurring endpoints provide explicit initialization, versioned configuration and
audited restoration of exact prior definitions. Initialization provisions whichever
`IRecurringJournalStore` the host composed; with a ledger database it is `PostgresRecurringJournalStore`,
which imports any verified file-retained state once so retained claims and draft identities carry forward. Workbench resaves cannot replace retained recurring
provenance, and its source evidence is required through approval and posting. Submission and lifecycle
commands hold the recurring registry lease, reject unavailable state or definition drift, and validate
the retained ancestry of governed correction drafts. See
[Recurring Journal](../../docs/domain/recurring-journal.md) for deployment and recovery boundaries.

Reporting delivery readiness captures heartbeat, failure count, and the initial-start window
together after resolving deployment dependencies. The scheduling gate uses that same observation,
so a successful first delivery cycle cannot leave a stale peer blocker. Bootstrap requires valid
worker options; failed, stopped, or stale workers and unrelated deployment blockers remain refused.

Scoped credential lifecycle requests require exactly one retained connection ID match. Duplicate IDs
are refused before status, mutation or verification can select an account; discovery also omits them.
Providers without an available live verifier return NotVerified/Blocked even when credential fields
are complete. Presence checks no longer create verified timestamps or successful-verification records.

Provider-routing connection discovery, bindings and trust summaries filter by retained ownership
using the authenticated workstation tenant. Binding failover IDs are limited to the same visible
connection set. Each service applies ownership against its captured configuration before returning
bindings or evaluating trust; foreign connections do not trigger health queries. Request headers and
query parameters cannot select another tenant. Route preview uses the same authenticated tenant
before candidate selection and failover expansion. Production setup and default-runtime resolution
require the retained connection, tenant, account and environment; missing or changed ownership cannot
fall back to provider-wide credentials. Whole-configuration writes use the Application-owned final
credential guard, including retained sections and backups, while legacy reads remain available for
explicit migration and purge.

The workstation Data payload (`/api/workstation/data` and `/api/workstation/data-operations`) reads
routing connections, bindings and trust snapshots through the same tenant-scoped service methods, so
routing summaries never include another tenant's or an unassigned connection. A request without tenant
scope receives no routing rows. Duplicate or case-variant connection IDs are excluded from route
preview candidates, and duplicate certification rows leave a connection uncertified, instead of failing
the read.

`GET /api/providers/connections` without a connection ID returns provider-level readiness for the
authenticated tenant: a provider whose provider-wide row is not ready takes the better credential state
among that tenant's own retained connections (every owned connection is evaluated, and a ready
provider-wide row is never replaced), so a scoped save is reflected in Settings. Other tenants' and
unassigned connections never contribute. `?scope=provider` returns provider-wide rows only, for flows
such as the add-provider wizard that read and write the provider-wide record. Ownership checks compare canonical provider IDs,
so a connection retained under an alias such as `alpha-vantage` or `qbo` still resolves.
The workstation Data and data-operations payloads use the same tenant readiness for their provider rows.
A scoped status read for an owned connection whose provider has no credential catalog entry answers 404,
as the credential mutation routes do. Provider comparison and failover route previews use only the
authenticated tenant's connections and return an empty, non-routable preview without tenant scope.
A tenant-authorized provider-ledger reconciliation routes its capability checks with
`ICapabilityRouter.RouteForTenantAsync`, so another tenant's connection cannot satisfy them.

Provider readiness resolves configuration, credential and telemetry aliases through the shared
ProviderSdk family identity map before joining evidence. Accepted names such as `ib` and
`interactive-brokers` project one `ibkr` readiness row. An explicitly disabled module family
overrides enabled source rows and retained healthy connection evidence, so configuration aliases
cannot promote a disabled factory to readiness. Named data-source connection IDs do not create
extra provider families or override another family's source settings. Provider setup navigation
resolves the same shared aliases before choosing a family-specific settings route.
Telemetry joins resolve a recognized provider-family type, then exact configured source ownership,
before falling back to a legacy family-valued metric ID (including records whose type is `Streaming`).
A connection named `alpaca` for the IB family therefore cannot contribute IB failures to Alpaca readiness.
Health and diagnostic lookups resolve the same aliases before joining runtime connection snapshots.

The shared workstation registers credentialed Xero and NetSuite accounting
providers alongside the existing fixtures. Their HTTP client disables redirects;
provider-neutral credential setup and connection verification expose them to
both workstation lanes. Transport and export-control policy stay in Data Integration.
Connection verification records the provider's expected credential generation once
with the requesting actor. Concurrent replacements reject stale results and return
a blocked verification response without changing the replacement's status. Alpaca applies the same
generation check to both successful and failed tests, including scoped connections, deletion and
recreation. A stale test cannot verify or attach an old error to the replacement credentials.
When a scoped verifier rejects a malformed credential before reporting a generation, the lifecycle
uses the generation it already read, so the validation failure is recorded instead of a
spurious credential-change conflict.

Strict tenant read posture also enables the fund-scoped write tenant gate. A multi-company
deployment with permissive reads refuses startup even when PostgreSQL is configured; login and
session resolution recheck the account scope after runtime account changes. Unpartitioned
fund-structure stores refuse multiple companies in migration compatibility mode. Under strict
enforcement, shared migration wrappers refuse every unpartitioned local read and mutation with an
explicit retained-data migration message, while leaving server-backed capabilities available.

The provider setup compatibility store no longer imports a legacy plaintext sidecar. A retained
`provider-credentials.json` is never read or erased; its Unix permissions are restricted to the
owner on first access, and a failed restriction refuses the credential operation.

Statement intake publishes durable run-over-run break observations from retained canonical rows
and immutable match artifacts after exact accounting/access scope validation and case publication.
Missing business identifiers or ambiguous source rows remain explicitly untracked; incomplete
identity coverage never clears prior observations. Replays preserve original match populations even
after casework disposition. Browser queue details surface source lineage separately from case status.

Period creation requires a resolved authenticated actor and overwrites any client-supplied
`CreatedBy` before calling the shared ledger service. The actor is retained in the same-transaction
PostgreSQL ledger audit. `WorkstationEndpointsTests.LedgerAuditActor` exercises spoofed client
attribution against the real period service and PostgreSQL store.
`GET /api/ledger/audit-integrity` (`AdminMaintenance`) runs `AccountingAuditIntegrityService` over the
composed accounting-action and ledger-event audit chains without appending, reporting each as
`verified`, `broken`, `not-configured`, `unavailable`, or `not-started` (nothing chained yet; never counted as verified) with counts and break position only.
A chain of either kind written under a newer schema is `unavailable`, not `broken`, and a ledger
break still reports the genesis facts that predate chaining. One run is admitted per host at a
time (a concurrent request gets 409) because the scan holds the same head locks appends take. The
route carries no shared rate-limit policy, so unauthorized callers cannot drain the per-address
mutation permits; only authorized callers reach the single-flight gate.
Generated-candidate posting and manual journal lifecycle routes also require a resolved authenticated
actor; permission alone cannot authorize use of a client-supplied posting identity.

Rejected mutation leases return HTTP 429 with a positive `Retry-After` delay. The lending
runtime test exhausts the shared projection/reconciliation budget and verifies rejection
before mutation; `forceEnable` allows this test to exercise the real limiter without changing
process-wide environment settings.


Direct-lending projection and reconciliation endpoints preserve `X-Command-Id` through the
shared service into committed run identity handling. Repeating a command on the same loan
returns the retained run; reusing a projection command with a different explicit date returns
409. In-memory workflows follow the same retry rule. The two HTTP write routes require a non-empty UUID in `X-Command-Id` and return 400
before mutation when it is missing or invalid. Internal calls without an identity retain
legacy new-run behavior and must not be treated as safe automatic retries.


The shared workstation graph owns first-run state, the curated starter catalog,
versioned sample provisioning, and outcome-based activation evidence. Browser and WPF
clients consume these endpoints instead of defining client-only setup policy. Initial
local-account creation reuses the governed identity store through a loopback-only,
one-use bootstrap token.

The first-run recommendations returned to clients are derived from the starting-data choice the
user made during setup: `provider` leads with provider setup, `upload` leads with statement
import, and `sample`/`skip` lead with the starter kit's desk. Activation outcomes beyond
`workspace-opened` (and `data-imported` for sample workspaces) are only recorded when a client
reports the completed work to `POST /api/workstation/first-run/outcomes/complete`, so the
checklist reflects finished work rather than page visits.

## Provider data quality rules

`GET /api/providers/{providerName}/validation-profile` returns the effective and default values,
profile source, startup streaming values, and retained audit history. `PUT` requires an authenticated
actor with `ManageProviders` and `ModifyConfig`. A relaxation requires a reason and explicit
confirmation. A reset removes the override. The profile and its before/after audit entry are
saved together, and a stale requested revision returns a conflict before either can change.

## Bank links and investment observations

The pending link panel in **Your connections** uses session-scoped management endpoints.
An interrupted exchange can be checked using its retained token. An uncertain removal
cannot be repeated. Investment reviews use a separate single-account mapping and
read a retained direct-broker projection only for the configured active link.
See [Plaid provider operations](../../docs/operators/plaid-provider-operations.md)
for consent, access loss and local cleanup.

## Plaid balance evidence

Plaid Item sync reports whether each mapped bank account received current balance evidence. The
service checks Item/account scope, competing links, active bank-account mapping, currency and
storage precision before writing through PortfolioRecords. [Plaid operations](../../docs/operators/plaid-provider-operations.md)

## Provider connection templates

The browser Data workspace and WPF Add Provider wizard use the same tenant-owned template library.
The built-ins cover paper brokerage, historical equities, options chains, reference data, and research-only backfill.
The review shows the new connection settings, required capabilities, data semantics, recommended binding priority, and verification checklist.

Template JSON uses schema version 1 with separate provider and capability contract versions.
Import validates the full document before updating the library and reports fields with unsupported versions.
The portable format uses catalog values for scope, environment, data semantics, and checklist items.
Saving an owned connection as a template copies those settings and its binding recommendation. It requires a new template name and a portable scope.

Credential entry uses the existing scoped vault. The draft stays outside the connection inventory until the operator tests and saves it.
Alpaca verifies the account. Tiingo, Polygon, and OpenFIGI request a sample with the draft's credentials.
Credential-free providers and adapters without scoped verification show the coverage of their setup check.
The checklist describes the remaining data and entitlement checks. Activation and routing bindings are separate operator actions.

Abandoned drafts expire after 24 hours. The operator's next setup clears their expired drafts and the corresponding vault records.

## Shared close and lot convergence

`LedgerReportingAuthoritativeSource` reconciles corporate-action successor journals against the
immutable batches captured with them by the reporting snapshot, never a separate later read. It verifies predecessor closeout,
every new lot, both allocated currency bases, acquisition FX, holding dates and the refunded-only
`ScheduleD` tag against the approved instruction. Exact batch JSON, its SHA-256 hash and the
instruction fingerprint become evidence columns on existing journal rows in the retained Reporting
dataset/checkpoint. This adds no monetary rows and does not use later live lot balances to restate
past reports. Missing history, contradictory snapshots or mismatched owner/book/period scope block
authoritative reporting.

Manual-journal commands retain a durable intent before changing drafts or appending a journal.
The receipt includes the original actor, before/after drafts, exact posting write, deterministic
audit identifiers, and the command result. A retry repairs the audit before returning success.
Reversal and rebook retain both draft outcomes and both audit events in one command receipt.
If posting already committed, recovery verifies that exact immutable entry and completes only
the draft/audit handoff. If nothing committed, recovery re-enters current validation, approval,
version, and period gates before a new write. Conflicting state remains blocked.

Browser and WPF composition use `FileManualJournalMutationRecoveryStore` beside
`manual-journal-drafts.json`. Its exclusive operating-system file lease covers the entire
read/validate/write/audit cycle across service instances and processes. Every writer sharing
that draft snapshot must use the same `.mutations` directory; direct snapshot edits and
uncoordinated legacy writers are outside this protocol. Completed receipts are durable replay
evidence and must be backed up with the draft and audit stores. Old lifecycle rows without a
receipt are not retroactively assigned a posting actor. Focused crash/restart evidence lives in
`AccountingConfigurationServiceTests.ManualAuditRecovery.cs`.

Unscoped desktop commands resolve one retained fund/journal/tenant/company identity while holding
that lease. Current drafts and pending before/after images, including generated correction drafts,
participate in resolution. Ambiguous identities are rejected before recovery; explicit tenant or
company fields never match another scope. The resolved identity is used for both recovery and the
subsequent operation, while the original command key remains compatible with retained retries.
Equivalent scoped/unscoped retries probe a bounded set of original-format keys, including archived
keys, so evidence attachments replay their retained result instead of failing on the advanced version.
Automated intake repairs pending receipts before reporting an existing deterministic draft as a duplicate.
Governed close/reopen retries use the original ledger period version retained in their intent,
so reopening the period cannot change the recovery identity of an interrupted reversal draft.

Completed receipts use `ManualJournalMutationRecoveryOptions`: the active store defaults to 30 days,
1,000 receipts, and 64 MiB. Oldest receipts move to `archive/<key-prefix>/<key-prefix>/<key>.json.gz`
when any limit requires it. Archives preserve the full original envelope and integrity digest;
exact retries find them directly by command key and perform the same audit/posting checks. The
archive grows indefinitely and must be included in storage planning. Pending receipts, including
interrupted completion handoffs, are never pruned to satisfy a limit.

Upgrade all browser hosts, WPF installations, and other shared draft writers together before the
first archival run. Do not resume an older writer after archival: it cannot read archived receipts.
Back up and restore the draft snapshot, accounting audit store, and the entire `.mutations` root
(`pending`, `completed`, and `archive`) as one consistent data set while writers are stopped or the
shared lease is held. Archive publication verifies an atomic compressed copy before deleting the
active copy. Identical duplicate copies converge after interruption; conflicting or corrupt copies
block recovery and must be preserved for investigation. Fix storage/access failures and retry;
never clear pending receipts or delete an archive to make a command succeed. Retention maintenance
runs under the shared lease at session opening and after completion. The session verifies active
receipt bytes once and incrementally accounts for its own completions and archives while the lease
excludes other writers, avoiding a second full-store read/parse on each autosave. Tests in
`ManualJournalMutationRecoveryStoreTests` and `AccountingConfigurationServiceTests.ManualRecoveryArchive.cs`
cover retention limits, interruption, archived audit repair, and restoration of a copied data root.
The Operations Continuity compatibility close command delegates to the Accounting Close period-lock
executor. Both HTTP entry points enforce Controller authority, exact tenant/company/book ownership,
closing-entry review, reconciliation sealing, and retained reporting handoff. Operations mutation
permission alone cannot publish a closed workflow while its ledger period remains open.
Operations posture, approval, and compatibility close requests resolve report support from the
retained accounting package authority. A caller's readiness flag or invented package ID cannot
establish readiness; foreign scope, missing evidence, blocking validation, or support older than
the last ledger/reconciliation prerequisite change is refused. Pre-close support is reviewable;
final report certification remains an output of the completed hard close. The browser and desktop
shared publication guard re-resolves that authority at the mutation boundary and compares a retained
package and canonical scoped-journal content hash, so replacing a package under the same ID or
posting outside Operations invalidates prior review. Journal creation times newer than the package
require rebuilding support; the journal fingerprint also detects changes that retain an older
timestamp. Missing report or scoped-journal authority blocks publication. Refreshing report posture
retains the new revision and requires renewed affected approvals.
The guard also requires a live browser or desktop tenant/company session when a workstation
identity accessor is registered. Supplied close subject IDs and inherited worker authority cannot
replace a missing session. Internal callers without a workstation accessor must declare retained
worker tenant authority, and any supplied tenant must match it before evidence is read.

The tenant-guarded Financial Operations command-center endpoint now exposes the server-owned close projection to the browser. Its dependency graph includes ledger-book and close-plan authorities. Fund-wide workspace queries cannot attest period close readiness because they lack the complete declared close scope. Focused proof: `WorkstationEndpointsTests.CloseReadiness`.

The ledger open-lot maintenance routes expose survey, exception queue, retained source inspection, independent review, and versioned application under explicit administrative permission and exact registered tenant/company book ownership. Actors and governed action origins come from the authenticated session. Unknown ownership is blocking. Review and application use retained source identities, never replacement request-side acquisition facts.

Journal automation exposes a read-only valuation freshness preview and retains dated mark evidence through journal review. The same policy decisions feed browser and desktop position read models; absent observation history stays review required. Close subject ownership is resolved from authoritative book, account, and entity records through `CloseReadinessSubjectSource`.

## Credential migration recovery

The provider-module compatibility adapter does not import or remove a retained plaintext sidecar; it only restricts the file to its owner.
## Credential audit identity

Canonical credential save, verify and delete routes accept `connectionId` as a query parameter.
Provider configure accepts the query for an existing owned connection as well; it uses the server
tenant and actor, refuses environment reassignment, and preserves the retained routing configuration.
The connection-list GET accepts the same query and returns only that connection's status, using
retained account/environment metadata and scoped credentials. Provider-wide metrics never supply
health or fallback evidence for that scoped result, including after its credentials are deleted.
The shared lifecycle resolves its retained tenant, provider, external account and environment against
the server session before accessing scoped credentials. Missing, ambiguous, unowned or mismatched
connections are refused. Scoped Alpaca verification requires the returned account to match retained
ownership. The Alpaca brokerage routes (`/api/brokerage-connections/alpaca*`) have no provider-wide
path: `AlpacaBrokerageConnectionService` binds connect, status and revoke to the connection named by
`?connectionId=`, or to the tenant's single owned paper connection when the query is omitted, and
verifies submitted keys against the retained account and environment before storing them. Other scoped providers remain unverified until a connection-bound live verifier exists;
provider-wide accounting verifiers are not invoked for scoped requests. Omitting the query retains
the legacy path during the unfinished workstation/default-runtime cutover.

Canonical and compatibility credential routes require an authenticated actor in addition to tenant
scope and credential-management permission. Saves replace caller-supplied `RequestedBy` with that
actor; delete and verification pass the same identity into the vault audit. Accounting-provider
verification retains the initiating actor after any provider-internal verification event.
Alpaca verification requires a provider-returned account identity and reports fixed failure text;
response reason phrases, JSON paths and exception details never enter its returned errors or logs.
The Alpaca brokerage connect/revoke routes apply the same identity and verification rules.
Provider setup passes the server-resolved actor into credential persistence. Plaid operator mutations
require an authenticated actor and never fall back to a request identity; signed webhook authentication
remains independent of operator sessions.

## Cross-screen counts

`Services/CrossScreenCountDefinitions.cs` is the one definition of each count several screens show:
open orders are the orders the OMS reports open for the fund account in scope; provider health is
rows with status Healthy out of every provider the Data workspace lists; open breaks are break-queue
items not resolved, dismissed or signed off. The Trading, Data and Accounting headline cards count
with it (the Data card previously read the metrics store's own tally, which could disagree with its
list), and `GET /api/workstation/cross-screen-counts` returns all three for Settings, the shell and
WPF. Each count is gated by the permission of the route that owns its source, and is null when the
caller may not read it. `tests/fixtures/cross-screen-counts/cross-screen-counts.json` holds this
class and the browser's `lib/cross-screen-counts.ts` to the same expected values.

`Services/WorkstationKpiDefinitions.cs` is the one catalog of workstation headline figures: each
registered figure's label, the population it counts and what a change in it is measured against.
`GET /api/workstation/kpi-definitions` serves it for the WPF desktop; the browser's
`lib/kpi-registry.ts` mirrors it, and `tests/fixtures/kpi-definitions/kpi-definitions.json` holds the
two to the same values. The catalog describes figures, not data.

Prior-period comparisons (UX Phase E) all return `PeriodComparisonDto`:
- `GET /api/fund-structure/nav-comparison` (`FundOperationsWorkspaceReadService.NavComparison.cs`)
  rebuilds ledger NAV as of now and as of a prior date (default the end of last month) through the
  same NAV attribution the workspace uses, in total and by asset class.
- `GET /api/workstation/runs/{runId}/attribution/period-comparison` (in `Meridian.Strategies`)
  compares a run's per-symbol P&L for one month with the month before, from its daily snapshots.
- `GET /api/portfolio/cash-ladder/comparison` (`PortfolioCashLadderReadService.Comparison.cs`)
  rebuilds the ladder from the ledger's cash at the prior date (`PortfolioLedgerCashBalanceProvider`
  implements `IPortfolioCashBalanceHistoryProvider`). When the asset-operations service reports
  `SupportsTermsAsOf`, the prior ladder projects instruments from the terms recorded by the end of
  the prior date (`GetOperationsAsOfAsync`); otherwise it uses current terms and says so.
- `GET /api/fund-structure/nav-trend` (`FundOperationsWorkspaceReadService.NavTrend.cs`) returns
  `FundNavTrendDto`: ledger NAV at up to 24 month-ends (default 12) plus today, from one ledger book.
  Months before the first NAV component are left out, with a note. Each point also carries securities
  exposure from the same attribution: long is the `Securities` balances, short the `Short Securities
  Payable` balances, with gross and net, at the ledger's last posted mark.

The report-pack portfolio cuts (`ReportPackRunReadService.ReportedPeriods.cs`) read only the latest
published or restated version per fund, account, template and period. A fund's cut uses its latest
period; its prior P&L is the previous published period's P&L lines. With no prior period, Prior is 0,
the readiness text says so and the slice is tagged `no-prior`. The report writer's dataset sources use
the same cuts.

The providers the Data workspace lists are the providers in use: those with metrics, a saved
connection, a routing connection or a trust snapshot. Each one's status comes from
`ResolveProviderStatus`: the worse of its listed status (connection health, or the trust rationale)
and its readiness status from `ProviderReadinessService`, when the caller may read readiness. So
readiness can block a provider whose connection looks healthy, but can never hide a listed warning,
and the readiness catalog's not-yet-configured providers are not listed and do not count. A provider
is also not listed Healthy on evidence older than three days (`CapHealthyOnStaleEvidence`): its newest
last-success, verification or readiness evidence time decides, and no timestamp is unknown, not stale. The
browser's Data page applies the same rule to the same population, so its "Providers healthy" figure,
its health cards, Settings and the shell's trust strip agree.

## Paper futures daily settlement

`Services/PaperFuturesSettlementService.cs` settles the daily variation margin of every open paper
futures position once per NYSE trading day, after the regular close. Each pass walks the active
paper sessions and, for each variation-margin position, settles every closed trading day after its
last settlement and after it opened, oldest first (at most `MaxCatchUpTradingDays`, default 5), at
that day's `IMarkPriceSource` mark; the close stands in for the exchange settlement price. A day
with no price is skipped with a warning, never settled on a stale price. Settlements go through
`PaperSessionPersistenceService.RecordSettlementAsync`, which persists before applying and ignores
a day already settled, so repeated passes are safe. The job is off unless
`PaperTrading:FuturesSettlement:Enabled` is true, and stays idle without a registered mark price
source. `AddPaperFuturesSettlement` registers it; the host calls it next to the paper sessions.

## Operator default scope

`GET`/`PUT /api/workstation/operator/scope-preference` read and save the signed-in operator's
default operating scope. `Workflows/FileOperatorScopePreferenceStore.cs` keeps one record per
tenant, company and user under the data root (`workstation/operators/scope-preferences.json`)
through the snapshot store's atomic replace; values are trimmed, capped at 128 printable characters,
and an empty scope clears the default (an entity or fund alone is a scope). Both routes require an
authenticated session and only ever read or write the caller's own record.

## Operator presentation preferences

`GET`/`PUT /api/workstation/operator/preferences` (`Endpoints/WorkstationEndpoints.OperatorPreferences.cs`)
read and replace the signed-in operator's presentation preferences: appearance, density, display time
zone, page-descriptions setting, browser shortcut overrides, WPF desktop shortcut overrides and pop-up
notification choices with quiet hours.
`Workflows/FileOperatorPreferenceStore.cs`
keeps one record per tenant, company and user (the same key as the default scope) under
`workstation/operators/preferences.json`, through the snapshot store's atomic replace. A save
replaces the whole set; an empty set clears it. The exception is `DesktopKeyBindings`, which the
desktop owns: a save that leaves it null (every browser save) keeps the stored set, and an empty set
is stored as "every desktop shortcut on its default". Values are validated: appearance and density from
the shared `OperatorPreferenceVocabulary` sets, the zone by IANA-name shape (at most 64 characters; the browser confirms it against its
own zone data), at most 32 browser shortcut overrides with hyphenated lowercase ids and printable combos
of at most 64 characters, and at most 64 desktop shortcut overrides with letter-and-digit action ids,
key names and comma-separated modifier names (entries with nothing set are dropped), and
notification quiet-hours times as 24-hour `HH:mm` (a notification set with nothing chosen stores
nothing). An invalid value returns 400 naming the field and keeps the stored set.
Both routes require an authenticated session, only touch the caller's record, and return 501 when
no store is registered. The values are display-only and never change stored or ledger data.

## Operating-scope options

`GET /api/workstation/scope-options` (`Endpoints/WorkstationEndpoints.ScopeOptions.cs`) lists the
entities, funds and fund accounts the caller may scope to, for the browser scope picker and the
scope bar's names. The route is open to any authenticated workstation session with tenant and
company scope (`RequireAuthenticatedSessionOrScopedLocalOperatorRead`, tenant + company filter),
but the payload carries only nodes the caller could already read on an existing route:

- It reads the active organization structure from `IFundStructureService`, which serves only the
  caller's tenant snapshot and refuses an unresolvable tenant (403 through the API exception handler).
- `AdminMaintenance` sees every node, as on `/api/fund-structure/graph`.
- Otherwise a node is visible only when the caller holds a permission globally **and** a scoped
  assignment grants that permission at the node or an ancestor (`EndpointAuthorization.AuthorizeScopedManyAsync`,
  one batched decision per permission and node kind). Permissions map to the kinds existing reads
  already authorize: `ManageFundStructure` → entities, funds and accounts (graph response guard);
  `ManageDirectLending` → accounts (`FundAccountEndpoints`, which never return the fund record);
  `ViewTrades` → accounts
  (brokerage household and portfolio aggregation); `ViewLedgerReports` / `ManageLedgerReports` →
  entities (entity timeline).
- A fund's entity ids and an account's fund and entity ids are dropped when they point outside the
  visible set. When an account's fund or entity is dropped, the account's `fundWithheld` /
  `entityWithheld` flag is set instead (additive, default false), so a client can say "not visible
  to you" rather than "none recorded". The flag discloses only that the account has an active fund
  or entity; never its id or name. It is always false for `AdminMaintenance`. A caller holding none of those permissions gets empty lists without the structure
  being read. A host without `IFundStructureService` answers 503.

## Operator surface visits

`GET`/`POST /api/workstation/operator/visits/{surface}` read and record the signed-in operator's
last visit to a workstation surface, the baseline for "since your last visit" markers.
`Workflows/FileOperatorSurfaceVisitStore.cs` keeps one record per tenant, company, user and surface
(`workstation/operators/surface-visits.json`) through the snapshot store's atomic replace. Recording
returns the visit it replaced as `previousVisitAt`; reading records nothing. A surface id is a
lowercase slug of at most 64 characters. Both routes require an authenticated session and only
touch the caller's own records.

`GET /api/workstation/operator/books-brief?since=<ISO time with offset>&fundAccountId=` lists the breaks that
opened, reopened or closed and the corrections posted from the journal workbench after `since`. The caller
passes the baseline it holds; the route records no visit. Each part has its own state (`Read`, `Partial`,
`NotPermitted`, `Unavailable`) and gives a total only when it is `Read`. A break opened when the queue stored
it (`RecordedAt`), because several sources set `DetectedAt` to a business date; a new case for an occurrence that
an earlier case opened is counted as `FoundAgain`, not `Opened`. Consolidation eliminations are left out.
Breaks need the break-queue permissions. Corrections need the workbench read permissions, and a fund the tenancy registry records as the
caller's. It returns no change in account value: `GetValueBridgeAsync` withholds a period in which a UTC day
has two balances, or whose last day is not fully read, so most rows would say only that the change cannot be
explained (`ValueBridge_BalancesSyncedOverFiveDays_CountsThePairsThatCanBeExplained`). See
[What changed in your books](../../docs/operators/books-brief.md).

## Valuation mark corrections

`POST /api/ledger/journal-automation/valuation-mark-corrections` re-checks posted valuation marks
against their source. `ValuationMarkCorrectionService` reads the `ValuationMarkEvidence` retained
on posted (or close-locked) fair-value journals whose valuation date falls in the requested window
(at most 366 days), re-resolves each mark through the same registered historical-close source the
daily valuation run prices from, and reports the marks that no longer match: `PriceChanged` (price
or observation date differs, with the difference), `SourceChanged` (same price and date, different
source record) and `MarkUnavailable` (the source no longer returns an admissible close). Only the
latest posted mark per position and valuation date is compared, so an already-posted re-mark
supersedes the mark it corrected. The check is read-only: it drafts and posts nothing. A re-mark
is produced by rerunning the governed daily valuation, which drafts a new journal because its
input fingerprint changed. Nothing schedules this check or raises a work item from it yet.

`GET /api/ledger/posted-price-changes` is the read behind Accounting → Price changes. It takes
`fundProfileId`, `ledgerBookId`, `from` and `to`, needs ledger read permission, and wraps the same
check with the amount each journal posted, the period state and any saved review. `isComplete` is
false, with `problems`, when a price, evidence, period or review could not be read; an unknown
period is never reported as open. `correction` names an existing prior-period adjustment of the same
journal, so the screen links to it instead of offering a second one. `POST /api/ledger/posted-price-changes/reviews` records "accepted
as posted" with a reason. It rereads the source first and answers 409 when the change is no longer
the one reviewed. `FilePostedPriceReviewStore` keeps one immutable file per tenant, company and
exact old/new values under `accounting/posted-price-reviews`, so a further revision has no review.

`GET /api/workstation/strategy/research-using-price?symbol=&date=` lists the caller's retained
backtests and Strategy Builder studies covering that symbol and up to four dates. It uses the
retention dependency sources, which scan every tenant, and names only records the caller owns.

## Break adjusting journals

`POST /api/workstation/reconciliation/break-queue/{breakId}/adjusting-journal` prepares the
journal that corrects a break and ties the two together. `ReconciliationBreakAdjustmentService`
saves a two-line adjusting draft through the manual journal workbench (amount defaults to the
break's absolute variance; the caller names the debit and credit account paths, date, period and
reason) and then links the break to it with an audited `LinkEvidence` casework command.
The link runs both ways: the draft retains `ReconciliationBreakId` and a
`reconciliation-break://{breakId}` evidence link, and the break retains a
`manual-journal://{fundProfileId}/{journalEntryId}` evidence link. `ReconciliationBreakId` is
server-retained like the other draft control facts: only governed preparation can state it, and a
client resave cannot set, change or clear it. Preparation is idempotent per break and never
approves, posts or resolves anything; the break must be open or in review and retain a fund
profile and ledger book. While a linked adjustment is still Draft, NeedsFix, Submitted or Approved,
the single-case resolve route and the casework Resolve and SignOff routes (single and bulk) refuse
the break; a posted, rejected, reversed or rebooked adjustment does not block. The legacy
`break-queue/bulk` route and the Operations Continuity break-resolve route are not yet guarded.

## Bulk break triage

The break queue's bulk assign, route and resolve actions use
`POST /api/workstation/reconciliation/break-queue/bulk/dry-run` and `/bulk/execute`, which run each
case as its own casework command (`{bulkActionId}:{breakId}`) and retain one audit entry per case.
The endpoint stamps the actor and source from the session. When `AssignToCurrentOperator` is set on
an Assign request, it also replaces the assignee with the authenticated operator, then clears the
flag before the queue hashes the request. `WorkstationEndpointsTests.BulkCasework.cs` covers the
dry run, the per-case audit and the session assignee. Fresh executions must submit the returned
`bulkActionId` as `previewBulkActionId` and include the eligible cases in preview order. Validation
uses the case versions retained by the server. A changed case blocks the reviewed batch, whose
terminal result remains available through the bulk result route.

Governed statement intake publishes retained rule and operand evidence from the verified match
artifact. Completed, comparable runs may attach split or merge proof from accepted transaction
groups. Multi-source ambiguity prevents a run from establishing source absence.

## Return figures on the brokerage performance seam

`PerformanceReturnFigures` maps the F# `ReturnMeasurement` kernel onto `PerformanceReturnFigureDto`
and is reused by later fund, share-class and investor lanes (W10-PERF-001). For the existing
brokerage performance route, `BrokeragePortfolioSyncService.GetPerformanceAsync` adds time-weighted
and money-weighted figures from balance-snapshot equity; the method lives in
`BrokeragePortfolioSyncService.Performance.cs`, a partial split that keeps the service file under
the no-new-god-file cap. Only `Deposit`, `Withdrawal` and `Transfer`
cash categories are external capital; dividends, interest, fees, premium and trade cash stay in the
return. An `Other` transaction makes every figure `ReviewRequired`, and each figure is labeled
`brokerage-balance-snapshots` as not ledger-derived.

## Portfolio cash-ladder currency evidence

`PortfolioCashLadderReadService` requires currency evidence for every opening cash balance and
every contribution selected by `PortfolioCashLadderEngine`. Validation follows the engine's
latest projection run, date window, held quantity, scenario, and recognized capital activity before any
amount scaling or scenario arithmetic, including future principal pulled into an early-call
scenario. Coupons discarded after the selected call date do not require currency or FX evidence;
coupons due on or before the call and pulled-forward principal still do. An unused historical or
out-of-window flow, or an excluded capital kind, cannot block otherwise
complete cash evidence. A contributing amount with missing currency, or a foreign-currency
amount without an authoritative FX source, returns the shared blocked result with no buckets
or breach flags. Browser and WPF consumers receive the same decision state.
### Tenant composition

The workstation replaces the core retained-worker tenant accessor with its request-aware adapter
while preserving explicitly configured host adapters and options. The in-memory fund-structure
startup refusal checks the effective authentication account source, including configured
environment accounts and development demo fallback, so a multi-company login source cannot
silently run against an unpartitioned graph. This startup check does not certify account changes
after startup or activate strict reads automatically.

Canonical Reporting verifies unified successor receipts against the complete journal and retained
reviewed instruction. It preserves exact evidence JSON and fingerprints on certified journal rows
and adds verified predecessor/successor snapshots to `corporate-action-lot-evidence.json` in the
signed ledger report pack. Those lot reports are retained in the ledger population, so replay
renders the same evidence. Whole-unit split legs sharing a security and position remain separate
through their reviewed lot labels; only refunded successors receive Schedule D treatment.

Bond routes expose explicitly dated analytics, bounded reference pages, settlement preparation and reviewed migration. Submission carries preview fingerprints rather than browser-rounded economic amounts, rechecks inputs on the server and stages a normal workbench draft. Administrative cutover requires a fresh complete inventory hash. These routes preserve permission declarations and server-resolved actors.

## Purpose

Guarded statement preview/commit routes expose retained, scope-authorized normalized rows and paged
outcomes. Accepting a valid row as a break keeps it in the import and creates an idempotent,
row-addressed operator review case after accounting intake authorization. These cases retain the
operator rationale and source identity, block close/report/delivery, and require normal governed
casework; acceptance never resolves a discrepancy. Supplemental projections without exact row
mapping cannot be silently excluded. Review identity and dispositions survive workflow recovery.

UI shared contains shared UI read models, endpoint adapters, and compatibility shims for browser
and desktop surfaces.

`DemoTenantProvisioner` publishes its deterministic reconciliation casework through the same
tenant/company-scoped queue contract as production workflows. Seeded demo breaks carry the fixed
`DemoTenantBlueprint` tenant and company identifiers; authenticated demo hosts must resolve that
scope to read the cases, and legacy unscoped queue rows remain inaccessible.

Certified reporting retains one complete as-of ledger population in its source checkpoint.
The PostgreSQL adapter captures journals, accounting-period authority, and tax-lot history in one
repeatable-read, read-only transaction. Period activity, opening balances, financial statements,
and generated trial-balance amount bindings derive from that population. Primary-document rendering
replays retained inputs after restart; release readiness separately revalidates current authorities.
The retained content digest and source checkpoint are checked before replay or amount inspection.
Downloadable artifacts (the retained manifest and the evidence vault) carry the population's identity
and digest only: the population is the whole fund/book history even when a report is scoped to one
investor or entity, so its replay payload stays in the server-side run manifest.

Generated trial-balance amounts on governed run details use the shared `ledger-amount` proof packet
with exact `report:{runId}:{amountId}` identities. Report access, fund/book/period ownership,
contributing journal lines, original posting-period source subjects, retained source bytes, digests,
and human review must all verify. Incomplete or altered support blocks the entire amount and
withholds source routes. Guarded manifest opening rechecks the complete report proof.
See [amount provenance validation](../../docs/testing/w10-amount-provenance.md).

## Layer responsibility

Template governance and reporting access-policy rules are owned by `Meridian.Reporting`.
`ReportTemplateRegistryService` and `ReportAccessPolicyEvaluator` remain compatibility adapters
for current workstation callers, translating the existing access context and delegating to the
Reporting implementation. `IReportTemplateGovernanceStore` retains its original methods and
the registry adapts that port without changing explicit-interface implementations or mocks.
`FileReportTemplateGovernanceStore` also implements the Reporting-owned storage port while
retaining the same snapshot format and atomic-write behavior. Endpoint authorization, DTOs, and
workstation registration stay in this module.

This module owns cross-surface operator-facing projection types and shared endpoint helpers. Preserve
compatibility across `src/Meridian.Ui.Services`, `src/Meridian.Ui/dashboard`, and
`src/Meridian.Wpf`.

Leaf reporting comparisons, access-policy evaluation, journal disposal-tax reads, partners-capital
reads, retained ledger-population replay, and amount binding compile in
[`Meridian.Reporting.ReadModels`](../Meridian.Reporting.ReadModels/README.md), whose project now
owns their source files. Their public namespaces remain stable, and Ui.Shared forwards their public
identities.
That assembly depends only on Contracts, Ledger, Reporting, and Storage.Accounting; it can build
without endpoint or workstation orchestration. The larger cross-domain workflows remain here.

## Key folders and files

- `Services/FundOperationsWorkspaceReadService.*.cs` - feature partials for accounts,
  reconciliation, ledger/NAV, report packs, portfolio reporting, live views, and structured exports.
  The main file keeps workspace orchestration and constructor dependencies.
- `Services/FinancialRecordExplorerReadService.*.cs` - feature partials for ledger/portfolio
  records, run sources, querying, security instruments/evidence, report provenance, graphs, and
  formatting. The main file keeps explorer dispatch and shared state.
- `Endpoints/LedgerEndpoints.*.cs` - ledger route features and shared authorization, service
  resolution, and report projections. `MapLedgerEndpoints` remains in the main file with its
  registration order intact. These partials retain one service/type and its existing public API.
- `Services/HostStartupEscalation` - the rule a host uses to decide whether a fault raised while
  starting hosted services must take the application down or may be degraded past. A component that
  fails to start is degradable; a guard raising `Meridian.Application.Composition.StartupRefusedException`
  has refused the composition, and continuing past it runs exactly the posture the guard exists to
  reject. It unwraps aggregates and inner exceptions, since hosts may start services concurrently and
  a wrapped refusal is still a refusal. It lives here, rather than inline in each shell's catch
  clause, so the rule is exercised by tests: the WPF startup path cannot be run off Windows, and an
  inline predicate there would be reviewed and never executed.
- `Services/InMemoryFundStructureTenancyGuard` - refuses to start a multi-company deployment on the
  unpartitioned in-memory fund structure (W9-GOV-008 criterion 2), raising the same refusal type.
- `Services/StartupRefusalPreflight` - runs the composition's
  `Meridian.Application.Composition.IStartupRefusalGuard`s on their own, for a host that must decide
  every refusal before it shows a shell. Deliberately not the same as starting the host:
  `IHost.StartAsync` returns only once every hosted service has started, and one that reads a slow or
  unreachable data root would gate the window indefinitely -- an operator who never gets a shell is
  not better off than one who briefly gets the wrong one. It lets a refusal through untouched,
  because the caller owns what a refusal means for its lifetime and swallowing one in a shared helper
  is how a guard comes to have no effect at all -- and it reports a guard that fails for any *other*
  reason as a refusal too, since a guard that cannot tell whether the composition is safe has not
  said that it is. Constructing the guards is inside that same wrapper: resolving them runs their
  constructors and their dependencies', so a broken one would otherwise escape before any per-guard
  handling could see it. Lives here, like `HostStartupEscalation`, so the behaviour the WPF shell
  depends on is covered by tests that run off Windows. Only guards that answer cheaply belong in it:
  ADR-019's `ProductionRegistrationGuardService` is a refusal guard but stays unmarked, because in a
  production posture it resolves every factory-registered singleton.
- `Endpoints/` - shared workstation endpoint mapping and projection helpers, including
  host liveness/readiness/startup probes, fund-structure ownership lifecycle, portable packaging,
  archive-maintenance, and data-quality monitoring routes.
- `Extensibility/` - shared extensibility catalog service, tenant-template activation service, and
  provider adapters that expose configurable workflow registrations through
  `Meridian.Contracts.Extensibility`.
- Shared read models - DTOs and compatibility shims consumed by browser and desktop clients.
- `Streaming/` - `QuoteStreamBroadcaster`, `ReportRunStreamBroadcaster` and
  `StreamConnectionRegistry`, the server side of the workstation quote stream
  (`Endpoints/WorkstationEndpoints.Stream.cs`) and the reporting-run stream
  (`Endpoints/FundStructureEndpoints.ReportingRunStream.cs`).
  `GET /api/workstation/stream?symbols=AAPL,MSFT&detail=AAPL` adds one symbol's quote, last 200 trades
  and top 10 book levels to each `quotes` frame as `detail` (`MarketDetailSnapshot`). The three are read
  one after another from their collectors, not under one lock. Trade and depth changes also wake the
  stream, through `IQuoteUpdateNotifier`. `detail` is null when the host has no collectors for it.
- `Workflows/` - `WorkflowRegistry`, `WorkflowLibraryService`, workflow presets and the file-backed
  operator preference, scope, surface-visit and personal-workspace stores.
- `Evidence/` - besides the statement-reconciliation files below, the evidence graph and packet
  validation services and `FileEvidenceArtifactStore` (the evidence vault).
- `LeanAutoExportService.cs`, `LeanSymbolMapper.cs` and `Endpoints/LeanEndpoints.cs` - the LEAN
  engine integration and data auto-export.
- `Evidence/StatementReconciliationReportWorkflowService.cs` - tenant/company-scoped persisted coordinator for
  statement retention, import, Evidence Vault linkage, reconciliation gating, restart recovery, and
  hash-verified JSON/CSV reconciliation support artifacts.
- `Endpoints/ReconciliationWorkstationEndpoints.StatementReconciliationReport.cs` - authenticated start, status,
  resume, and integrity-checked artifact-download adapters for that bounded workflow.
- `Services/ReportingDeploymentReadinessService.cs` - independent fail-closed Reporting deployment
  capability over the resolved production persistence, rendering, recipient, and migration graph.
- Project metadata - UI shared dependencies and build settings.

## Important workflows

The time-series alignment service selects one revision per streaming window at one source
resolution before aggregating. It uses corrected trades and decimal quantities, separates
reporting facilities, and includes the correction chain in the retained observation identity. The
original receipt orders simultaneous Alpaca prints. The exchange-local trade ID does not supply
a global trade sequence. Quote snapshots use the start of the read as the capture time.

Live endpoints expose decimal effective trade size alongside any exact source measurement.
Quote snapshots retain separate venue identities and side availability. A complete withdrawal
clears the symbol's quote availability while preserving the timestamp of that state change.

### Account-scoped execution workflows

The shared host composes equity session/coverage policies, authoritative previews, a durable operational journal, reconciliation/notification workers, an independent disabled-by-default webhook outbox, and retained strategy comparison. Browser Orders, Settings and Strategy reuse these authenticated services. Unavailable baseline, activity or cost evidence remains unassessed. See [execution workflows](../../docs/engineering/execution-workflows.md).

Order authority: the order ticket and position actions submit under typed authority
(`OperatorTicket`, `PositionAction`) with an account grant once the operator is verified for the
named account; accountless operator orders stay untyped, which live routing refuses. Client
metadata naming `runId`, `sessionId` or `orderOrigin` is refused with 403 on submit and preview, and
removed from broker-reported position metadata. The order ticket's `correlationId` is minted by the
server; a client's value is kept as `clientCorrelationId`. A risk-escalation release submits under
the authority retained with the parked entry, plus the approver's grant for the account, which the
approve endpoint verifies, so an approval given long after parking can still release the order. Live manual orders, position actions included, are
refused until a reviewed manual-intent contract exists. The workstation registers
`StrategyRunAuthoritySource` for the OMS. The trading workspace payload carries
`ManualOrderEntry`, which mirrors the OMS's mode for the active gateway so the order ticket can
disable live manual submission with the reason up front, and each working-order row carries its
`Origin`. Both kill-switch entry points, `/orders/cancel-all` and opening the circuit breaker, sweep under
`KillSwitch` authority naming the operator. Cancel-all correlates to its action id and records an
unresolved identity as `unidentified-operator` rather than refusing the sweep.

The broker-backed blotter reads the retained observation for the authorized fund account and uses
the broker observation's timestamp. Stale observations remain visible with position actions
disabled. Close and upsize resolve the position again against fresh, reconciled evidence for that
account before sizing the request. A keyed action requires the observation that issued its key, so
a new observation calls for a fresh selection in the blotter.

The `execution-webhook` client dials only public addresses: it resolves the host, refuses loopback, private, link-local and other internal addresses at connection time, pins the connection to the validated addresses, follows no redirects and uses no system proxy.

`GET /api/config` requires configuration-read permission and masks every configured backfill
provider credential in a cloned response projection. Persisted credentials remain unchanged.
Connection services use the injected `IHttpClientFactory` for credential verification and OAuth
exchanges; manually constructed instances can inspect local status without a factory, but cannot
silently create an unconfigured network client.

The seeded development launcher identifies its host through the `/readyz`
`x-meridian-dev-session` response header. `StatusEndpoints` captures `MERIDIAN_DEV_SESSION`
at route registration only when `MERIDIAN_DEMO=true`; ordinary hosts and unmarked demos omit
the header. Readiness status and access policy are unchanged. Focused coverage lives in
`tests/Meridian.Tests/Ui/StatusDevelopmentSessionTests.cs`.

`RiskRuleRuntimeService` reports rule status to the workstation *and* supplies the limits the
enforced rules read, so the dashboard and the gate cannot disagree. It implements
`Meridian.Execution.PreTradeRisk.IPreTradeRiskLimits`, which the Execution-owned
`AddPreTradeRiskRules` composition and `DrawdownGuardrailRule` read; the order-rate rule is bound
the other way round, through `RiskRuleRuntimeService.OrderRateUsageProbe`.
The drawdown circuit breaker fails closed: without registered portfolio state the drawdown
cannot be measured, so it rejects the order instead of approving it. Hosts register
`IPortfolioState` on every path.

**Composition invariant: the probe must close over the same `OrderRateThrottle` instance that the
validator enforces with.** `WorkstationServiceCollectionExtensions` constructs the throttle once,
assigns the probe from it, and puts that instance in the rule list. Binding a second instance, or
leaving the probe unset in a host that does compose a throttle, silently reverts the status to
counting audit history — which cannot see a reservation held by an in-flight submission, so it
reports available capacity during exactly the window in which the throttle is blocking. The audit
fallback exists only for hosts that compose no throttle at all.

`ProviderDataReadModelService` aggregates optional provider read interfaces into one typed, live-updating projection for both workstation lanes. Each news, scanner, P&L, calendar, market-rule, and instrument row retains a stable provenance key plus provider connection and entitlement evidence, keeping adapter-specific state outside UI code.
Each projection watch owns and drains its provider subscriptions when the workstation stops
reading or cancels. Provider stream failures surface to the reader and cancel sibling subscriptions;
they do not look like clean completion. Throwing cancellation callbacks cannot skip the drain:
the first feed or snapshot error remains primary; otherwise the cleanup error surfaces after cleanup.
A capacity-one queue coalesces refresh notifications while
each emitted projection reads the latest provider snapshots. The notifications contain no financial
observations or authoritative records. Providers must cooperate with cancellation for shutdown to
finish; the service does not forcibly terminate them. Deterministic synthetic coverage lives in
`ProviderDataProjectionLifecycleTests`, including interrupted reads, feed failure, burst coalescing
and scoped cancellation. No payload, provenance, or tenant-selection contract changes.
Interactive Brokers request and durable-result projections require the authenticated tenant and
company. Unowned legacy rows are excluded, durable keys include provider connection and immutable
request correlation identity, and workstation IB/result projections never fall back to a
cross-tenant result set. Scoped live projection watches also consume the provider's tenant/company
watch surface, so another company cannot trigger or populate an operator refresh. Missing company
scope is rejected by the shared tenant/company filter as typed `403` Problem Details before either
endpoint resolves provider data. The shared service's legacy unscoped snapshot and watch surfaces
exclude tenant/company-aware providers entirely rather than invoking their compatibility methods.

`POST /api/auth/login` carries its own `login` limiter (10 requests per minute per client address,
same bypass policy as the mutation limiter). It follows `returnUrl` only when the value is a
path-absolute local URL, falling back to `/workstation/`, and refuses requests the browser marks
as cross-site (`Sec-Fetch-Site: cross-site`, or a foreign `Origin` when Fetch Metadata is absent)
because sign-in is exempt from the CSRF token check.

The global API throttle gives each validated login session user 600 reads per minute and a separate
120 writes per minute, because one workstation page load issues about 60 reads. API keys and callers
without a valid session keep 120 requests per minute per key or client address.

The shared mutation and global API throttles accept `MDC_DISABLE_RATE_LIMIT=true` only in an
explicit Development/Test host outside production, packaged and customer postures. Both resolve
one shared bypass policy from the final host registrations; absent policy or host environment does
not authorize a bypass. Direct-lending writes retain a separate 20-command/minute operator budget,
leave loan reads available when that budget is exhausted, and return a positive `Retry-After` delay
before invoking a rejected command. Actor and IP partition keys are namespaced separately from
the unlimited development partition, so disabling the override cannot retain an unlimited budget
for an operator whose name matches that internal partition. The budget follows the server-resolved
actor, including API-key and optional local-principal requests that have no authenticated claims
principal; changing addresses does not create another budget. An IP partition is used only when
the request has no resolved actor.

Shared operational endpoints use stable RFC 7807 Problem Details types for validation,
authorization, conflict, unavailable-runtime, timeout, and internal failures. API-key, login-session,
CSRF, and rate-limit middleware emit that same contract instead of ad hoc bodies. Backfill, schedule,
and failover routes require tenant and permission scope and propagate request cancellation. Provider
planning requires effective backfill configuration, schedule-now requires the execution runtime,
and failover state and health require live runtime snapshots, degradation scoring, and calibration
governance evidence; missing dependencies return `503`. Forced failover waits for a committed
handoff before reporting success, and raw exception details are logged but not returned.

The lifecycle control plane publishes unauthenticated, sanitized `/livez`, `/readyz`, `/startupz`,
and `/startup` surfaces for local process supervision and pre-login progress. Authenticated browser
and WPF operator controls use the loopback-only `/api/system/lifecycle`,
`/api/system/shutdown`, shutdown-operation, and latest-receipt routes. Clients consume the shared
`Meridian.Contracts.Lifecycle` payloads and never infer readiness or terminate processes locally.
The comprehensive `/health` route remains authenticated. Prometheus `/metrics` is the only
unauthenticated rich monitoring payload and is supported only behind the loopback-bound compose
posture enforced by `validate-monitoring-deployment.py`; the compose healthcheck calls `/readyz`.

`FundStructureSetupWorkflowService` backs `/api/fund-structure/setup-drafts/validate` and `/api/fund-structure/setup-drafts/create`, composing `IFundStructureService` commands once for browser and WPF entity setup instead of duplicating setup sequencing in clients.
Ownership lifecycle mutation routes under `/api/fund-structure/links/{id}` require the session-derived `ManageFundStructure` permission before updating, expiring, or replacing governance-impacting ownership links, and the underlying ownership/cash-flow policy is owned by `Meridian.Entities.FundStructure`.

Auth endpoints expose governed user-account administration, password reset, account disable, session
revocation, account audit, role-profile administration, and scoped access assignment administration from
the shared workstation host while delegating identity state to `Meridian.Identity`. `EndpointAuthorization`
keeps global route checks and adds scoped authorization helpers so governance-core routes can
require a permission on a specific organization, fund, portfolio, legal entity, or account. Scoped
authorization fails closed when its service is unavailable; a global permission alone is not a
substitute for a scope decision.
`LoginSessionMiddleware` now also attaches a request tenant scope through
`CurrentTenantIdKey`, currently derived from the authenticated company id until tenant ids diverge
from company ids. `IWorkstationTenantContextAccessor` is the shared endpoint/service seam for
resolving actor, company, tenant, role profile, and permission context; production endpoint work
should use that accessor instead of reparsing `HttpContext.Items` or trusting client-supplied actor
and company fields. The `/api/workstation` route group also requires that tenant scope before any
workstation endpoint handler runs, so browser and WPF clients must operate through an authenticated
tenant-scoped session rather than relying on client-supplied organization fields.
Session and CSRF cookies are marked `Secure` by default, including `ProductionApi` loopback
reverse-proxy traffic. The supported `LocalWorkstation` HTTP binding omits that flag only when both
ends of the connection are loopback, allowing the packaged browser login to return its
`SameSite=Strict` cookies on localhost.

Preserve cross-surface compatibility when evolving shared read models. Keep ledger/reconciliation
source-of-truth services authoritative. Statement connector endpoints expose file and remote
preview plus persisted fetch-schedule CRUD/run operations over shared DTOs; schedule upserts default
an omitted source kind to `broker`, while explicit `custodian` values pass unchanged into Financial
Operations. The bounded `POST /api/workstation/reconciliation/statement-reconciliation-report`
route uses `IStatementReconciliationIntakeAuthority` to verify active account/source ownership and
resolve one exact fund, primary ledger book, open accounting period, and as-of scope before retaining
input. It then persists the source before import, checkpoints every completed stage, retains
Evidence Vault lineage, starts or reuses the exact non-closed Operations Continuity workflow, and
publishes each source break/case obligation into `IReconciliationBreakQueueRepository` with that
accounting scope. Queue-owned terminal casework synchronizes the disposition back to the statement
break/case and attaches the same evidence to Operations Continuity; the report coordinator will not
render until every source obligation has exactly one completed canonical handoff. Status, resume,
and artifact-download routes enforce the authenticated tenant/company scope and re-hash retained
JSON/CSV reconciliation artifacts before serving them. This adapter does not perform accounting
posting or close controls, reporting certification or approval, client PDF/XLSX packaging, release,
delivery, or delivery-receipt retention. Those actions remain owned by the existing Operations
Continuity, reconciliation casework, Reporting governance, document, and distribution services, and
statement workflow `Completed` is not a posted, closed, certified, released, or delivered outcome.

Security Master open-lot projection resolves each lot against its account-scoped snapshot position
before falling back to an aggregate position. It transports explicit `IsShort` direction and, for
legacy snapshots that predate the additive field, recovers direction from the signed account
position. That effective direction owns lot P&L, so mixed-account long/short books cannot silently
invert a short lot's economics in the workstation read model.

The lower-level
`POST /api/workstation/reconciliation/statement-runs` mutation derives `ImportedBy` from the
authenticated session and fails closed unless `FundAccountId` resolves to an active account whose
institution and external-account evidence match the statement source. `AdminMaintenance` may
override account scope; other callers require account-scoped `ManageDirectLending` authorization.
`SecurityMasterWorkbenchQueryService` is published under
`Meridian.Ui.Shared.Services` and composes Application Security Master services into the shared
workstation drill-in projection. It is one class in partial files named for the read model each
holds (instrument passport, reference-data controls, operating model, handoffs, provider confidence,
history, downstream impact, conflicts, trust posture, schedules, declared exercise, lots, JSON
readers). The schedule summary and schedule book carry the declared call/put outcome as a typed
`DeclaredExercise` member (status, evaluation date, blockers with codes); a blocked outcome puts the
passport's payment-schedule item, its obligation and cash-flow sections and close readiness under
review. CertificateOfDeposit and StructuredCredit rows that declare a schedule are read from it as
Bond rows are. Passport conflict panels and conflict severity are routed by
`SecurityMasterConflictRouting` and `SecurityMasterConflictFieldCategories` (whole path segments,
declared kinds, and the term keys the record's asset class declares), not by substrings; the
classification fallback shows a descriptor label only where it is a domain label. In the change
history, a classification difference that only brings an older version's asset class and family in
line with the current taxonomy is listed as "Taxonomy revision", not "Classification"
(`SecurityClassificationTaxonomy`). `POST /api/security-master/classification-drift/report`
(`AdminMaintenance`) lists active securities whose retained classification differs from the
current taxonomy; it is mapped only when a real drift-report service is registered. For a Bond that declares a call or put schedule, the snapshot's schedule
book takes its `Call`, `Put`, `CallNoticeDeadline` and `PutNoticeDeadline` rows and the next lifecycle
date from the declared outcome the asset-operations obligation timeline uses
(`AssetObligationProjectionService.ResolveDeclaredExerciseAsync`), not from the economic
`call.firstCallDate`. A blocked schedule adds no call or put row; its code and reason are appended to
the schedule summary and source summary. A fault while resolving is logged and shown as a
`DeclaredExerciseUnavailable` blocker; the snapshot does not fail. The service takes the host's
`IBusinessDayCalendarSource`, `IBondCalculationPolicy`, `TimeProvider` and logger as optional
constructor arguments, resolved from the container. Records that declare no schedule, CertificateOfDeposit and StructuredCredit keep the scalar
read. The Security Master alias upsert route accepts corrections to an
existing alias ID as a new revision; re-pointing an alias at a different security returns 409.
`SecurityMasterEndpoints.Curves.cs` maps the stored-curve routes (`/api/security-master/curves`,
`/curves/{curveId}`, `/curves/{curveId}/versions`, where `asOf` with an optional `knownAt` returns
the single latest match and `knownAt` alone every version recorded on or before it, and
`/curves/{curveId}/versions/{version}`) only when an `ISecurityCurveStore` is registered, and
`POST /api/security-master/{securityId}/valuation` only when an `ISecurityValuationService` is;
definitions and versions are written with the session actor under Modify permission and the
mutation rate limit (a rule failure is 400, publishing to an unknown curve 404, a write-once key
conflict 409), reads and valuation need View, valuation also takes the mutation rate limit because
a quoted-price evaluation retains a selection receipt, a route/body id mismatch is 400, an unknown
security 404, and a blocked valuation is 200 with its blockers. `FamilyOfficeReadService` composes the family-office
workstation overview from fund-structure, fund-account, reconciliation, and strategy-run read
services, and emits degraded guidance when linked accounts cannot provide balances, liabilities,
reconciliation state, or evidence completeness. Workstation endpoint registration is split by domain through
`WorkstationEndpoints.*.cs` partial files. Keep the root `WorkstationEndpoints.cs` file as the
coordinator, route new domain-specific endpoint edits to the matching partial file, and avoid
concurrent branches that both modify the root coordinator or the shared
`WorkstationEndpointsTests.cs` test body. For operations-continuity and reconciliation endpoint
changes, start with focused `MapWorkstationEndpoints_OperationsContinuity` /
`MapWorkstationEndpoints_Reconciliation` filters before broad workstation endpoint validation.
The canonical reconciliation queue publishes explicit assign, resolve, waive, and supersede
actions. Waive and supersede routes preserve the authenticated operator, approval and successor
lineage, typed Value/Quantity/CostBasis measures, blocked outputs, and disposition evidence hashes;
browser API contracts mirror these fields rather than inferring terminal state from queue status.
Queue reads and casework mutations never materialize cases from tenantless strategy-run or statement
lists. A source workflow must retain the exact tenant and company and publish the scoped case before
it can appear in the operator inbox or accept casework; legacy unscoped rows remain inaccessible.
Operations Continuity workflow list, detail, timeline, break-list, ledger-preview, close-readiness,
approval-policy, and close-calendar reads require the shared operations-continuity read permission
because those payloads expose Financial Operations evidence, blockers, assignments, and period-close
posture. The workflow list route accepts `ledgerBookId` beside fund-account, period, and status
filters, and returned summaries carry the retained workflow book scope so browser and WPF close
surfaces do not select a newer workflow from another accounting book.
Operations approval and accounting-record evidence subjects also carry the workflow ledger-book
scope into their subject DTOs and routes, and book-scoped subject lookups fail closed when the
requested `ledgerBookId` does not match the retained workflow.
The Financial Operations command-center endpoint forwards the contract-owned close-support
decision from Financial Operations, including period state, lock/reopen posture, NAV/report
dependencies, unresolved exceptions, approvals, and retained evidence gaps. UI Shared only maps the
endpoint and must not recalculate those close blockers independently for browser or WPF clients.
`FundOperationsWorkspaceReadService` passes Operations Continuity reviewed-automation posture through
the shared governance lifecycle projection so browser and WPF report-pack handoff surfaces render
the same automation guardrails and retained review evidence.
Financial Record Explorer endpoints are registered from `WorkstationEndpoints.FinancialRecordExplorers.cs`
under `/api/workstation/financial-record-explorers/{explorerId}` for `ledger`, `portfolio`, and
`security-instrument`, and `report-line-provenance`. `FinancialRecordExplorerReadService` composes
source-backed strategy run ledger, portfolio, Security Master, report-pack line provenance,
delivery history, evidence, reconciliation, reporting, and audit projections into the shared DTO.
When source ledger dimensions carry `IntercompanyAgreementId`, the explorer exposes an `Agreement`
filter with the same D-format UUID shown in record detail.
Personal explorer views apply only after tenant/operator ownership is resolved; unknown or another
operator's view ID yields no records. Their normalized search/filter values reach the shared
read service without an unresolved personal ID, while the response retains that view's active marker.
Run-filter-only requests preserve the resolved run's active picker entry, including runs beyond the
bounded candidate list. Explorer save requests trim presentation values and discard null filters or
blank/duplicate columns before the personal store enforces its unchanged field and collection limits.
Portfolio explorer column headers and record fields spell profit and loss "P&L" ("Realized P&L",
"Unrealized P&L"), the spelling the workspace metric cards already use.
The Security & Instrument Explorer remains productized as a thin shared-read-model surface: it uses
`SecurityMasterWorkbenchQueryService`, `IAssetOperationsQueryService`, and report-line provenance
from `FinancialRecordExplorerReadService` for instrument identity, provider evidence,
AssetOperations readiness, ledger impact, and report usage instead of asking browser or WPF clients
to rebuild those relationships locally. Security Master remains the canonical identity owner while
the Asset Operations seam contributes downstream roles, positions, economic state, and projection
lineage; the explorer composes those owners without creating a parent Instrument Master.
Shared workstation registration preserves a pre-registered durable Asset Operations projection
store and adds the in-memory fallback only when no store is present, preventing packaged
production composition from reintroducing a fixture implementation after host storage wiring.
The process-local operator-inbox mutation store is likewise omitted in production; the shared
endpoint continues to derive its actionable queue from durable readiness and reconciliation
sources. The in-memory report-pack security-line index remains production-safe because it is a
derived cache rebuilt from persisted workflow records and carries no source-of-truth state.
Corporate-action mutations posted through shared Security Master endpoints delegate validation and
append auditing to the application-owned
`ISecurityMasterCorporateActionCommandService`.
Corporate-action *source decisions* (accepting or rejecting a globally observed provider proposal)
are gated on the authoritative scope fan-out authority rather than on a constant. The read-side
posture reports decisions unavailable whenever `ICorporateActionScopeFanOutGate` is not composed,
which is a composition fact and not an operator-configurable toggle; that posture is advisory by
construction, since only the decision path can know whether a particular proposal passes. Both
decision routes resolve workstation tenant/company scope first. Acceptance asks the authority
inside the atomic command, after the idempotency receipt replay, so a committed retry still returns
its original receipt when holdings have since moved; rejection resolves nothing and so is gated at
the endpoint. Narrow scope fields (fund, account, portfolio, custody, ledger book, basis, currency,
jurisdiction) remain caller-forbidden and are now server-resolved from the assignment authority and
stamped by the acceptance command. A decision is applied only when the affected set is exactly one
scope owned by the caller; a fan-out that is incomplete, empty, reaches another tenant, or spans
several scopes is refused with its own problem code, because the durable acceptance path opens one
case in one transaction and applying to part of the affected set is not atomic.
The ledger explorer carries canonical `LedgerDimensionSetDto` scope into row cells, drill-in fields,
and dimension filter chips so browser and WPF users can inspect fund, entity, sleeve, strategy,
portfolio, book, account, investor, capital-account, instrument, position, tax-lot, cost-center,
counterparty, intercompany-agreement, and external-GL context without re-inferring accounting scope from display text. The
shared ledger report endpoints also canonicalize dimension query filters, returned row dimensions,
matching, and report signatures before browser or WPF clients render or certify scoped reports. The
shared Financial Record Explorer route also accepts server-applied `viewId`, `searchText`, and
`filter=<filterId>:<value>` query scope, so saved views and dimension chips can return a scoped
payload with matching rows, selected record, summary counts, and proof graph before browser or WPF
presentation code renders it.
The existing explorer route now renders the retained `PositionId` dimension as a shared Position
field when present. Browser and WPF clients consume the same server-built field and proof graph; no
instrument-accounting-specific explorer route or client-side ledger query is added.
For canonical Asset Accounting events the shared explorer resolves the typed spine and queries
`ILedgerJournalStore` with the exact ledger book, book aggregate, and indexed source event. It keeps
Expected, Projected, Drafted, Approved, Posted, Reconciled, and Reported distinct, and renders
retained source evidence -> Security Master/book position -> projection -> posting candidate ->
independent approval -> immutable `JournalEntry` -> reconciliation/report lineage. Journal impact is
absent unless the durable journal identity, book, period, balanced amounts, and Posted status match
the spine. The identities are present in shared selected-record fields and
relationships as well as the proof graph, so the browser and WPF generic explorers remain thin and
show the same durable chain after restart.
The report-line provenance builder emits an explicit instrument -> position or transaction ->
reconciliation -> journal -> report-line -> evidence/audit chain using retained provenance fields,
while `FileFinancialRecordExplorerSavedViewStore` persists operator-created views under the
workstation data root. Browser-created views use snapshot v2 ownership keyed by authenticated
workstation tenant, operator and table/explorer identity. Ownerless v1 views remain read-only
legacy tenant views with an explicit personal-copy action. All read/write paths validate table
access; atomic snapshot publication and a cross-host writer lease preserve concurrent updates.
Resolved personal views apply their search and filters once, without asking the legacy/system-view
reader to resolve the personal ID again. Responses retain that authenticated personal view as active;
requests without a view preserve the exact run selected by the reader. Missing or foreign personal
IDs remain fail-closed and cannot expose another operator or tenant's rows or view metadata.
Save responses use the persisted view metadata so storage normalization remains authoritative.
The retained programmatic tenant-view overload remains compatible and cannot overwrite a personal view. Missing projections return empty or blocked DTO state with disabled actions and
reasons, not synthetic operational balances.
Reference-data endpoint groups for bonds, options, equity, futures, FX spot, crypto, deposits,
certificates of deposit, commodities, swaps, and money-market funds adapt `Meridian.Instruments` services
to shared browser/WPF routes. Keep those endpoints as permission and HTTP adapters; instrument
contract/reference logic belongs in the Instruments design module.
The root workstation bootstrap endpoints return canonical `WorkstationDataPayload` and
`WorkstationAccountingPayload` contract types for Data and Accounting. Retained
`/api/workstation/data-operations` and `/api/workstation/governance` routes remain compatibility
aliases only and must not drive new contract type names.
Accounting and Reporting workstation payloads forward `fundProfileId` and `ledgerBookId` query scope
into the shared manual-journal workbench when that service is registered, allowing the browser and
desktop reporting surfaces to render the same private-capital fund-event ledger, capital-account
subledger, evidence, approval, and report-output projection without a UI-local read model.
Accounting report package build, certification, history, and export routes require the
authenticated workstation tenant and company scope before invoking the retained package service;
request-supplied tenant or company fields are compatibility input only and must not authorize or
select package scope.
Book-scoped Accounting payloads also apply `ledgerBookId` to reconciliation break queues,
calibration summaries, open-break metrics, and the accounting control center. Queue items without
explicit book scope are excluded from book-scoped responses instead of being inferred from fund,
route, or exception text.
Accounting configuration workspace responses also include the computed Rules Studio read model from
`AccountingConfigurationService`, covering rule rows, effective-dated/generated-posting coverage,
saved regression-test coverage, validation counts, promotion queues, activation readiness, and
server-owned required-action counters so browser and WPF accounting screens can behave like a
configuration studio without duplicating rule approval, regression-test, promotion, or validation
logic in clients. Book-scoped configuration reads and activation readiness now also verify
the selected ledger book against the registered ledger-book service when that service is available,
returning a critical `configuration.ledger-book-missing` issue instead of letting operators activate
rules for an unconfigured book. When the requested book is missing but the fund has registered
ledger-book scope, the same workspace carries a server-derived ledger-book setup candidate so
clients can call the shared ledger-book endpoint without reconstructing fund-structure node details
locally.
`FileAccountingConfigurationStore` persists accounting configuration workspaces by authenticated
tenant, company, fund profile, and ledger book. Its audit history is hash-chained against an
external head journal (`FileAccountingAuditChainAnchor`), whose records bind the chain head **and**
the declared genesis boundary -- the pre-chain event count is what bounds how many retained events
may sit outside the chain, and it lives in the snapshot being protected, so an anchor that did not
carry it could be satisfied by the same edit that defeated it. **That journal is at format version
2; a v1 journal written before the boundary was bound is refused by name on read** rather than
verified under the weaker rules or reported as tampering. Store write cycles (workspace saves and
audit appends alike) and chain verification hold a cross-process lock file beside the snapshot for
their whole read-modify-write span (`CrossProcessFileLock`, which delegates to
`Core.IO.ExclusiveFileLock`), so the browser host and the WPF shell composing this store over
one data root serialize against each other instead of interleaving whole-document replacements --
without it, the later writer silently discarded the earlier process's committed event and the
surviving snapshot then read as tampered against the anchor. The shared accounting endpoints stamp the resolved
tenant/company context on chart, template, posting-rule, rule-test, promotion, activation, read,
dry-run, execution, and audit requests so browser and WPF clients cannot spoof a different
configuration workspace through request body fields. Configuration audit history is filtered by the
resolved tenant plus company when those scopes are present, so same-company events from another
tenant remain audit context only for that tenant. Posting-rule journal candidate requests use
the same resolved tenant/company scope before invoking Financial Operations so generated
source-event drafts dry-run against, and resolve chart paths from, the authenticated workspace.
Manual journal draft, submit, evidence-attach, and lifecycle endpoints also stamp the trusted
tenant/company, actor, and report-group principal context onto shared-service requests so manual
journal audit events retain the operator's role/profile scope instead of trusting body-supplied
authorization metadata.
The shared composition also registers the accounting-basis projection-set service so browser and
desktop hosts can ask Financial Operations to produce per-basis, per-ledger-book posting candidates
for a single source event while keeping ledger posting behind explicit approval. The generated
candidate append endpoint is separate from preview/projection, requires `AdminMaintenance`, stamps
the trusted tenant/company/actor context, and delegates durable append to Financial Operations.
The canonical Asset Accounting candidate endpoint is also separate from the generic request path.
It stamps trusted scope, invokes `IAssetAccountingEventSpineService`, and requires the server to
re-read the retained projected spine, authoritative position/book/period/policy/rule pack, and typed
evidence before Drafted state can be appended.
Shared composition supplies the complete Security Master store for successor hash checks.
Successor candidates validate economic-date authority and retained account-scoped lot labels
through the same service used by the other hosts, before retaining a draft.
Trading operator readiness treats retained Live promotion evidence as a fail-closed shared control:
the promotion gate requires the full live approval checklist plus evidence-reference keys for each
W7 live-readiness item, including broker execution reconciliation, before a live promotion trace can
be reported ready. The shared payload also emits `ReadyForLiveOperation` and
`LiveOperationBlockers`, which stay separate from `ReadyForPaperOperation` so browser and WPF
clients cannot show a live desk as ready from paper-only evidence. It also emits
`LiveOperationRequirements`, a requirement-by-requirement W7 matrix derived from the same promotion
checklist and evidence-reference keys, so trusted data, paper validation, reconciliation, approvals,
accounting records, governed reporting, governance sign-off, exception handling,
rollback/kill-switch, audit retention, and broker parity share one service-owned projection. When
retained live-promotion evidence is incomplete, the blocker list preserves the exact missing
checklist or evidence-reference keys, such as governance sign-off or audit-retention evidence, so
operator clients can route review to the failing W7 item instead of showing only a generic
promotion blocker. Evidence references must also retain a value after `TOKEN:` before the shared
readiness surface marks a W7 item ready, and `LIVE_OVERRIDE_REVIEWED` must name the active
`AllowLivePromotion` override as an exact retained-evidence segment rather than a substring match.
The shared workstation trading endpoint accepts the same optional GUID `fundAccountId` query as the
standalone trading-readiness and operator-inbox endpoints. When present, the embedded readiness
payload resolves account-scoped brokerage-sync and broker-execution reconciliation evidence so
initial browser payloads and refresh-only calls evaluate the same W7 live-readiness account.
Execution order submission treats `OrderRequest.FundAccountId` as an account-scoped authorization
selector rather than a trusted client assertion: when the field is present, the shared submit
endpoint requires `ManageOrders` scoped to that account before forwarding the request to the OMS and
live-order readiness gate.
`TradingOperatorLiveOrderReadinessGate` adapts that service-owned W7 projection into
`Meridian.Execution.Services.ILiveOrderReadinessGate`, so live broker order submission requires the
approved live promotion target, retained audit reference, ready live-operation requirements, and a
retained snapshot version before the execution layer can attach live-readiness evidence to an order.
The gate also verifies that the readiness matrix covers every canonical Live checklist token and
rejects partial or malformed W7 payloads with the missing checklist item names. Each canonical Live
requirement must also be checklist-satisfied, evidence-satisfied, and backed by a nonblank retained
evidence reference before live broker order evidence can be attached.
Accounting-record and governed-reporting requirements must retain evidence references that identify
the linked ledger journal/run and report output, so live-order approval cannot rely on readiness
flags without an accounting/reporting evidence chain.
Execution position close/upsize endpoints also carry the optional `fundAccountId` action scope into
their generated `OrderRequest`, keeping broker-order readiness checks on the same account-scoped
readiness projection as the workstation payload.
The keyed close action refuses a `lotSelection` it cannot honour instead of accepting and ignoring
it: the close is an ordinary order with no lot instruction, so a specific lot is always refused, any
selection is refused for a broker-backed position, and for the paper book a method is accepted only
when it equals `PaperTradingPortfolio.LotSelectionMethod`. A request without the field is unchanged.
Accounting production-readiness assessment also treats tenant administration evidence as
tenant/company scoped: retained setup, admin-role, browser/WPF admin-studio, approval-queue,
dimension-mapping, sandbox, and runbook evidence must name the selected tenant and company before
the shared control plane counts those enterprise setup controls as complete. Tenant setup, admin
role-profile, scoped-access, reporting groups, accounting admin surfaces, chart administration,
Rules Studio test/promotion, close setup, provider mapping, tenant/company/report-group setup,
ledger-book administration, posting-rule authoring, approval queues, dimension mapping,
implementation sandbox, audit review, bulk import/export safeguards, performance validation, and
runbook evidence must also name the selected ledger book, so workstation setup surfaces cannot be
certified as production-ready from tenant-level evidence that does not prove the active accounting
book.
Tenant administration profile persistence fails closed with the same scope posture: configured
enterprise setup controls must retain evidence naming the selected tenant, company, and configured
control family on the same retained artifact, or retain a full tenant-admin certification artifact,
before browser or WPF clients can save the profile.
Production certification profile persistence fails closed with the same scope posture: profiles that
certify ledger-book-native workflows or dimensional reporting controls must retain evidence naming
the selected tenant, company, fund profile, and ledger book, including route/query markers such as
`ledgerBookId=<id>` on retained certification evidence, and each certified workflow lane must have
its lane marker on that same scoped artifact. Dimensional certification evidence must also identify
the explicit dimension scope on the same scoped artifact before browser or WPF clients can save the
certification. Direct production-readiness assessments apply the same same-artifact rule for
dimensional controls when tenant, company, fund, and ledger-book rollout scope are known, so split
support artifacts cannot certify ledger/query/report/export dimension coverage by implication.
Shared reporting run projections also carry the manifest or workflow as-of date with run id,
template, status, trigger, retry attempts, section counts, linked lineage, artifacts, and audit
actions, plus structured generated report-writer grid metadata when a run retained
`report-writer://.../grids/{gridId}` artifacts. This keeps report-run audit/version cards and
generated no-code grid evidence source-backed across browser and desktop clients.
Strategy-run ledger trial-balance and journal endpoints accept canonical accounting dimension
filters for fund, entity, sleeve, strategy, portfolio, book, account, investor, capital account,
instrument, tax lot, cost center, counterparty, organization, customer, vendor, project, and
external GL scope, including
`bookId`/`ledgerBookId`, `externalGl.<name>`, and
`externalGlDimensionKey`/`externalGlDimensionValue` query forms. They return the shared
`LedgerDimensionSetDto` on rows where the source run provides that scope. Filters for unavailable
dimensions fail closed rather than inferring accounting scope from display text.
Fund-operations regulatory trial-balance, warehouse-ledger structured exports, and report-pack
evidence bundle trial-balance CSV/XLSX artifacts also project the canonical fund-ledger dimension
envelope, including fund, entity, sleeve, strategy, investor, capital account, account,
instrument, tax lot, cost center, counterparty, organization, portfolio, book, customer, vendor,
project, and external-GL fields, so report consumers can load ledger facts without reconstructing
dimensions from account names or route scope.
Governed report-package access stays server-owned. `ReportingSecureDistributionApplicationService`
binds every delivery or access grant to one released run/package, immutable tenant and access-policy
scope, audience, artifacts, and retained-byte hashes. The authenticated operator artifact route and
the secure portal verify release authority and exact bytes before returning PDF/XLSX/CSV content.
Recipient bearers are issued once in URL fragments, exchanged in no-store POST bodies, and never
returned by grant list/detail routes; legacy query-token package routes return `410 Gone`.
Report-pack evidence packets also summarize matching delivery attempts as delivery-record and
delivery-evidence-packet nodes that route to the canonical `report-pack-delivery` packet, so the
parent Operational Evidence Graph shows delivery coverage without duplicating package internals in
browser or WPF clients. Delivery package nodes carry typed attempt/package metadata, and Evidence
Vault manifest export uses that metadata for `ReportPackDeliveryAttemptId` and
`ReportPackDeliveryPackageId` linkage before falling back to older summary parsing, keeping vault
search resilient when operator copy changes.
Data upload intake endpoints are registered under `/api/workstation/data/uploads/*`. The template
route serves the contract-owned catalog, and the preview route accepts bounded CSV uploads,
retains the source file under the resolved workstation upload root, and returns schema issues plus
preview rows without mutating trades, transactions, Security Master assets, entity structure, or
ledger/accounting records. Servicer position and remittance templates appear in the upload
lane. `/api/loans/servicer-statements/*` owns statement preview, import, review, apply and
outcome reconciliation. Resolve the authenticated actor and authorized scope on each
request. Configure source bindings and trusted submitters through
`MERIDIAN_DIRECT_LENDING_SERVICER_SOURCES`. The direct report endpoint accepts
positions only. Open remittance cases are visible through the shared operations model.
Bank statement import is the fund-account evidence mutation in this
endpoint family; keep it limited to `AdminMaintenance` or `ManageDirectLending` so Security Master
maintainers cannot alter retained bank evidence or reconciliation lines.
ledger/accounting records. Bank-statement CSV import uses
`/api/workstation/data/uploads/bank-statements/import` to validate a retained bank statement,
require a bank fund account, and apply the parsed lines through
`IFundAccountService.IngestBankStatementAsync`; the imported bank data remains reconciliation
evidence and does not post Meridian-owned ledger entries.

Provider integration endpoints are registered under `/api/workstation/provider-integrations/*`.
Template routes expose the Application-owned starter manifest pack, the setup-save command persists
draft manifests and connection instances, activation-readiness routes surface fail-closed readiness
blockers, the OpenAPI import route seeds tenant-scoped draft manifests from provider specs, dry-run
command routes execute manual CSV and REST validation through Application-owned services, the
schema-drift check route compares retained raw payloads with manifest response and mapping paths,
the sync-plan route reports due/manual/blocked capability state from schedule and retained run
history, the sync-run history route returns durable run evidence with staging and quarantine counts,
the run-due sync route starts due read-only REST/OpenAPI/hybrid capabilities through the
staging-first dry-run runtime, resolves configured endpoint dependencies from retained raw payload
evidence, and the connection monitor route adapts durable sync-run, staging, quarantine, and
validation evidence into browser/WPF-compatible payloads. The staging review route exposes accepted
staging records, reconciliation-ready counts, warning groups, and capability summaries without
promoting those records to Portfolio, Security Master, Ledger, or Accounting stores. The identity-resolution
route previews provider account and Security Master match posture for staged records, including
missing identifiers, unresolved securities, and review-required account mappings before
reconciliation promotion. Every supplied CUSIP, ISIN, SEDOL, FIGI, provider ID, ticker/symbol
and internal security ID is checked; disagreement blocks promotion. The identity-resolution
POST retains the authenticated operator’s selected active match and reason without rewriting
staged source records. The choice binds the complete source and matching-evidence hash; changed
evidence requires a fresh review. Settings shows all matches together and the retained decision. The promotion-readiness route composes that posture into ready,
review-required, and blocked rows for the reconciliation-staging handoff while remaining read-only.
The reconciliation-handoff route requires provider configuration permission, persists only
operator-approved ready rows as handoff evidence, and exposes handoff history for the same
connection without writing Portfolio, Security Master, Ledger, or Accounting stores. Duplicate
handoff attempts for the same staged record are blocked and returned with operator-safe issue rows.
Quarantine review routes expose grouped validation issues and persist operator review decisions without
changing the retained rejected raw records. Quarantine replay routes remap records approved for
replay after mapping changes and write accepted records back into integration staging or
re-quarantine unresolved records. Setup, OpenAPI import, readiness, dry-run, activation, sync-plan,
sync-run history, run-due sync, schema-drift, staging review, identity-resolution preview, promotion-readiness,
reconciliation handoff, quarantine review/replay, and monitor endpoints resolve the
authenticated workstation tenant before reading or writing stored manifests, connections, or
retained run evidence. Import, dry-run, and run-due commands require provider/configuration permissions
because they create manifests or retain raw payload, staging, quarantine, and sync-run evidence.
The activation command persists active manifest and connection state only after Application
readiness passes with retained approval evidence. Setup save, OpenAPI import, both dry runs,
activation, run-due sync, schema-drift check, reconciliation handoff and quarantine resolve/replay
record the authenticated session actor as `savedBy`/connection owner, `importedBy`, `requestedBy`,
`approvedBy`, `checkedBy` or `reviewedBy`, overwriting any body value, and return 401 when no actor
resolves. Richer setup-editing screens still need to bind
draft editing, endpoint tests, mapping preview, and corrective mapping/data-rule actions through the
shared workstation API.
`BankFeedTransportService` reuses that same import boundary for scheduled local-file and SFTP
CSV pulls through `IEtlSourceReader`, and delegates Plaid API schedules to `IPlaidIngestionService`
so API feeds stay server-owned and ledger posting remains gated by Meridian approvals.
Plaid endpoints are registered as their own shared endpoint group from `UiApiRoutes`, with read
and mutation access resolved from the workstation session. The shared Plaid workstation service
keeps link-token creation, public-token exchange, item sync, webhook retention, and sandbox
transfer gating server-owned so browser and WPF clients do not handle Plaid access tokens or
duplicate bank evidence ingestion rules. Sandbox transfer authorization now verifies the approved
Meridian payment record directly through `IBankingService.GetPaymentAsync`; retained bank
confirmation, return, reversal, or failure evidence is recorded separately through the Banking
endpoint instead of being fabricated by approval itself.
Provider connection and readiness services project provider setup metadata from the Data
Integration credential catalog into shared rows. Browser and WPF provider surfaces should render
credential fields, allowed environments, diagnostics, evidence, and recovery actions from those
rows instead of maintaining provider-specific local forms. Provider connection routes require the
authenticated workstation tenant scope before listing, saving, verifying, or deleting credential
state, and credential mutations still require `ManageCredentials`.
Symbol mapping endpoints under `/api/symbols/mappings` are tenant-scoped shared configuration
routes: reads require `ViewConfig` or `ModifyConfig`, and upsert, delete, and CSV import mutations
also require `ModifyConfig` before writing the shared symbol mapping configuration.
Accounting-system endpoints are also registered as a shared endpoint group from `UiApiRoutes`.
`/api/accounting-system/production-readiness` exposes a read-only accounting rollout control-plane
assessment. `AccountingProductionReadinessService` composes ledger-book rollout, accounting
configuration and Rules Studio, generated posting and dimensional coverage, manual journal
lifecycle registration, close/report service registration, external-GL provider and certified
mapping posture, explicit ledger-book-native workflow certification for posting rules, journal
lifecycle, close/reporting, external GL, reconciliation, direct-lending projections, and strategy
ledger reads with retained ledger-book-scoped workflow
evidence, migration-rollout certification for ledger-book
scoping, historical journal backfill, dimensional backfill, accounting configuration promotion,
close/reporting evidence migration, retained migration run artifacts, and tenant-admin rollout
guidance into one shared fail-closed payload for browser, WPF, and admin setup surfaces.
Ledger-book-native workflow controls are evidence-qualified per lane: posting rules, journal
lifecycle, close/reporting, close-plan configuration, external GL, reconciliation, direct-lending
projections, and strategy ledger reads only count as complete when the selected ledger book has
complete typed retained evidence for that workflow. String links, legacy full-token packets,
boolean flags, service registration, and route availability remain navigation or prerequisite
metadata and cannot establish readiness. A generic ledger-book evidence link no longer certifies
every workflow control by implication. Posting Rule
Execution, Journal Lifecycle, Close/Reporting, External GL, reconciliation, direct-lending, and
strategy-ledger readiness controls consume
the same workflow certification state, so those lanes remain blocked even when their services or
generated rules are present until retained evidence proves the selected ledger book is native
through posting candidates, lifecycle, close/reporting, close-plan setup, import, reconciliation,
mapping, guarded-export, direct-lending projection, and strategy-run ledger-read workflows.
Close/Reporting readiness also consumes dimensional reporting readiness directly, so report
packages remain blocked until posted ledger-line dimensions, trial-balance filters, period reports,
cross-period reports, journal dimension filters, report-package provenance, and external-export
dimension mappings have retained ledger-book-scoped evidence. The retained dimensional evidence
must also name the explicit dimension scope through a `dimension-scope` or `ledger-dimension-set`
marker on the same tenant/company/fund/book evidence artifact; generic ledger-book evidence can
remain audit context, but it does not certify the fund/entity/instrument/counterparty/external-GL
dimension set used by the query, report, or export path.
Certification flags without retained
certified migration run artifacts remain blocked, certified dimensional backfill artifacts must
retain canonical fund, ledger-book, entity, sleeve, strategy, investor, capital-account, instrument,
tax-lot, cost-center, counterparty, organization, portfolio, account, customer, vendor, project,
and external-GL dimension coverage before production readiness treats them as valid dimensional
accounting evidence, and book-scoped readiness only loads retained tenant/company-scoped
migration artifacts for the exact requested ledger book. Fund-level,
other-book, or other-company migration artifacts cannot satisfy certification controls for a
selected ledger-book rollout. Migration rollout readiness also blocks when the assessment has no
tenant or company scope, so historical backfill, dimensional backfill, configuration promotion, and
close/reporting evidence migration cannot be certified as anonymous fund-level work. The same
readiness payload now emits generated migration rollout plan rows for ledger-book scope,
historical journal backfill, dimensional backfill, configuration promotion, and close/reporting
evidence migration, including lane status, scope, latest retained run, migrated-record and issue
counts, blocking issue codes, and required actions for browser and WPF. Accounting System also
exposes a governed migration-run execution endpoint that stamps authenticated tenant/company/actor
context, rejects assistant or automation-origin runs, records failed artifacts for unscoped
requests, and can retain certified artifacts only when scoped evidence is present. External GL
readiness is blocked until the assessment
names the target Meridian ledger book for import/reconciliation/mapping/export certification, has
retained external-GL workflow evidence for that selected book, and has certified mapping profiles;
it also blocks when an available external-GL provider advertises live posting support so the first
production slice remains import/reconciliation/guarded-export only. Failed retained migration runs
are surfaced as critical rollout issues. The route does not create ledger books, run migrations,
import external GL data, post journals, certify exports, or close periods.
Certified migration run artifacts also stay blocked when they lack retained completion evidence or
carry a nonzero issue count, so incomplete or unresolved ledger-book, historical journal,
dimensional, configuration-promotion, or close/reporting evidence migrations cannot serve as
production rollout proof. Governed migration-run execution can also retain source-store and
migrated-row counts from the request or retained evidence; incomplete, negative, mismatched, or
request-versus-evidence-conflicting counts create blocking issues and prevent certification while
matched counts are retained as artifact fields and evidence tokens. The
same execution service can resolve a retained worker plan by id for governed
historical-journal and dimensional backfill runs; worker plans supply the retained
source/migrated counts, scoped evidence references, and canonical dimensions used to build the
artifact, and conflicting request scope or counts remain blocking issues. Accounting System also
exposes shared migration-worker-plan list/upsert endpoints that stamp authenticated tenant/company
scope, reject automation-origin retention, and let browser and WPF setup surfaces retain the worker
plan before executing the governed migration run.
The
shared migration artifact store rejects certified artifacts before
persistence unless they carry tenant, company, fund, ledger-book, completion, clean issue-count, and
retained evidence scope; at least one retained evidence reference must identify the same tenant,
company, fund profile, and ledger book as the certified artifact. Certified dimensional-backfill artifacts must additionally retain
canonical fund, ledger-book, entity, sleeve, strategy, investor, capital-account, instrument,
tax-lot, cost-center, counterparty, organization, portfolio, account, customer, vendor, project,
and external-GL dimensions matching the certified book. Planned, running, completed, and failed
artifacts can still be retained as operator evidence without being treated as certified rollout
proof.
Dimensional accounting readiness also fails closed until period report filters, cross-period
report filters, journal dimension filters, posted ledger-line dimensions, trial-balance filters,
report-package provenance, and external-export dimension mappings are certified
with retained evidence naming the selected ledger book. Those dimensional controls are also
evidence-qualified per lane: ledger-line persistence, trial-balance filters, period reports,
cross-period reports, journal filters, report-package provenance, and external
export mappings each require matching retained evidence, or an explicit full dimensional or
production certification packet, before readiness counts the control as complete.
Tenant administration readiness also treats operational hardening as first-class setup scope:
audit review tooling, bulk import/export safeguards, performance validation, and
disaster-recovery runbooks each require retained tenant-admin evidence, or a full setup packet,
before the tenant/company rollout is considered ready.
The readiness payload also emits `ProductionGaps`, a stable five-row checklist for configurable
multi-ledger workflows, enterprise accounting configuration studio coverage, guarded external-GL
integration, dimensional ledger/reporting, and production controls hardening. Each gap row carries
status, highest severity, component areas, blocking issue codes, issue messages, suggested actions,
routes, summary, and required action so browser, WPF, and admin setup surfaces can show exactly what
remains without parsing component prose.
External GL guarded-export package endpoints stamp export creation, certification, and manifest
lookup with the authenticated workstation tenant/company scope, so browser and WPF callers cannot
retrieve or certify another company's retained export artifact by submitting tenant or company
identifiers in the request body. Certified mapping-profile upserts and controlled export-package
retention are admin-protected material actions, preserve explicit action-origin metadata, and
return validation errors for assistant or automation-origin attempts before Financial Operations
retains governed accounting evidence.
The production-readiness endpoint resolves authenticated tenant/company scope from the workstation
session when the request omits it, evaluates Rules Studio readiness against the scoped
tenant/company/fund/book workspace, and blocks tenant administration readiness until tenant scope,
company scope, admin roles, scoped accounting access, reporting groups, aggregate operator setup,
browser accounting admin-studio coverage, WPF accounting admin-studio coverage, chart
administration, rule-test and promotion, close setup, provider/external-GL mapping setup,
tenant/company/report-group setup, ledger-book administration, posting-rule authoring, approval
queues, dimension mapping, implementation sandbox validation, and retained setup evidence are present. Tenant administration
and enterprise configuration studio controls are evidence-qualified per lane, so retained setup
proof for admin roles does not certify scoped access, reporting groups, browser setup, WPF setup,
chart setup, rule-test/promotion setup, close setup, provider mapping, report-group setup,
ledger-book administration, posting-rule authoring, approval queues, dimension mapping, or sandbox validation unless
the evidence is an explicit setup-certified tenant-admin packet. When a production-readiness request
selects a ledger book, chart administration, Rules Studio test/promotion, close setup, provider
mapping, audit review tooling, bulk import/export safeguards, performance validation,
disaster-recovery runbooks, ledger-book administration, posting-rule authoring, approval queues,
dimension mapping, and implementation sandbox controls additionally require retained tenant-admin
evidence that names the selected `ledgerBookId`, so tenant/company-wide setup packets cannot
certify book-native enterprise setup controls by implication.
`/api/accounting-system/tenant-administration-profile` retains those tenant/company setup controls in
the shared Accounting System store. Reads require accounting access, writes require
`AdminMaintenance`, reads and writes resolve tenant/company scope from the authenticated workstation
session before consulting client-supplied identifiers, and production readiness loads the retained
profile. The retained profile also carries approval queue setup rows - queue id, workflow kind,
required approval role/count, segregation policy, and evidence requirement - so browser and WPF
Configure can persist operational approval queue definitions through the shared profile store while
readiness remains evidence-qualified by the approval queue control lane, so setup certification is
no longer represented only by request-time flags. It also carries structured dimension mapping rows
with mapping id, provider id, canonical Meridian dimensions, provider dimensions, and evidence
requirements so dimension-map setup survives shared store normalization and can be rendered by
operator surfaces without re-parsing evidence strings. The shared store rejects configured
approval-queue or dimension-mapping studios when the matching typed configuration payload is
missing, preventing direct API saves from preserving checkbox-only studio posture.
`/api/accounting-system/production-certification-profile` retains tenant/company/fund/book workflow
and dimensional reporting certification controls in the same shared store. Reads require accounting
access, writes require `AdminMaintenance`, endpoint saves resolve tenant/company scope from the
workstation session, and production readiness merges retained evidence only for the active tenant,
company, fund, and ledger-book scope before evaluating ledger-book-native workflow and dimensional
reporting blockers. Retained certification evidence must also name the selected tenant, company,
fund profile, and ledger book; a generic or mismatched production-certification packet remains
attached for audit review but no longer clears workflow or dimensional reporting rollout blockers.
Accounting migration execution follows the same rule for certification: a migration run can retain a
failed or completed artifact for review, but a run requested as certified must include
operator-retained evidence naming the selected tenant, company, fund profile, ledger book, and
migration kind before the execution service can retain certified status.
`Meridian.FinancialOperations.AccountingSystem.AccountingSystemIntegrationService` lists GL
providers, uses QuickBooks Online when local OAuth client id, client secret, refresh token, and
company realm id config are present, falls back to `quickbooks-fixture` otherwise, registers
read-only `xero-fixture` and `netsuite-fixture` import mappings, exposes planned live Xero and
NetSuite rows with posting disabled, persists the latest import by tenant/company/fund/book in the configured external-GL state directory,
and compares external trial-balance evidence against Meridian-owned ledger truth when the ledger
store is available. The reconciliation response carries provider-side refs, Meridian ledger refs,
and package posture for external import, Meridian ledger support, and the GL tie-out. Import,
latest-import, reconciliation, mapping-profile, guarded-export, certification, and manifest routes
resolve tenant/company scope from the workstation session, so retained external-GL evidence cannot
cross companies that share provider, fund, and ledger-book identifiers. Provider rows also carry
shared QBO/Xero/NetSuite mapping requirements for account mapping, journal lineage,
trial-balance tie-out, and dimension mapping so browser and WPF Accounting Configure can render the
same external-GL setup prerequisites. The same endpoint group now lists and upserts scoped
external-GL mapping profiles and creates guarded export packages that require certified mapping and
reconciliation evidence before reaching ready-for-review state.
Guarded export package creation only reuses mapping profiles and latest reconciliation evidence
retained for that same tenant/company, fund, provider, and ledger book. Export package creation also requires retained export-control evidence that identifies the
export fund, provider/fund scope, or exact export period. Export packages carry generated mapped
lines from Meridian-owned ledger totals so
reviewers inspect the exact artifact that would be exported while external-only evidence remains
reconciliation support. It also exposes a certification route for retained ready-for-review export
artifacts so reviewer notes and evidence are handled by Financial Operations while live posting
stays disabled. Retained export packages include mapping profile and reconciliation lineage, and
the Financial Operations service revalidates the current mapping and latest reconciliation before
the shared certification endpoint can move the artifact to Certified.
Export-package certification is a governed release gate and requires `AdminMaintenance`;
fund-structure operators may stage mapping and guarded export artifacts for review, but they cannot
certify the retained export package.
Ledger period trial-balance, signed trial-balance report, P&L summary, and cross-period report
routes share the same dimensional filter query contract for fund, entity, sleeve, strategy,
investor, capital account, instrument, tax lot, cost center, counterparty, book/account/customer/
vendor/project, and external GL dimensions so browser and WPF accounting views do not implement
separate filtering rules. Signed trial-balance report checksums include the normalized dimensional
filter scope as well as the retained report lines, so two different empty fund/entity/cost-center
or external-GL scoped reports cannot certify to the same payload hash.
`/api/ledger/periods/{periodId}/journal-entries` exposes the retained journal entries for one
ledger-book period through the same dimension filter query contract. The route returns
ledger-book-scoped journal and line DTOs, and filtered requests return only matching dimensional
lines so drill-through clients do not show account-only journal evidence beside dimension-filtered
reports.
`/api/ledger/aggregates/{aggregateId}/journal-entries` exposes the same retained journal DTOs for
one operational aggregate, with optional `ledgerBookId` plus the same dimensional filters, so
operator drill-through can stay book-native even when the entry point is an event or aggregate id
rather than a closed period.
Rules Studio dry-run generated postings merge and retain the full shared dimension set, including
fund/private-capital dimensions plus organization, portfolio, book, account, customer, vendor,
project, and external GL dimensions, so saved rule regression cases can detect dimensional drift
before generated postings become governed journal draft candidates.
Accounting report-package certification follows the same release-gate posture: direct-lending
operators may build retained ready-for-review report packages, while final certification requires
`AdminMaintenance`.
The controlled export-package manifest route returns generated mapped lines, retained evidence,
validation state, mapping/reconciliation lineage, a deterministic content hash, and explicit
posting-disabled posture without creating a live external posting path.
Export certification evidence must reference the retained export package id, certification id, and
exact export period on the same retained artifact, so a generic approval packet cannot certify a
different guarded GL artifact. Assistant or automation-origin export certification requests are
rejected before the service certifies the artifact.
UI Shared maps these routes and registers the Data Integration-owned credential-backed
connection store, but it does not own GL evidence reconciliation, mapping-profile validation,
export-package certification safeguards, or QuickBooks credential-persistence mapping.
The Data Integration-owned QuickBooks Online lane refreshes access through the server-side token
exchange seam and imports chart-of-accounts, journal-entry, and trial-balance evidence as read-only
reconciliation input.
Meridian remains the source of all ledger truth; external GL imports are evidence and
reconciliation inputs, not override authority. Live external GL posting remains disabled in the
shared service until a separately approved adapter and release gate explicitly supports publishing
Meridian-owned ledger entries, so browser and WPF clients inherit the same guarded export and
read-only reconciliation posture.
Shared accounting configuration and manual journal entry services also provide durable file-backed
fallback stores under the resolved workstation data root. `FileAccountingConfigurationStore`
persists chart accounts, templates, posting rules, saved rule test cases, and accounting action audit events at
`workstation/accounting/accounting-configuration.json`, while `FileManualJournalEntryDraftStore`
persists draft and submitted manual journal records at
`workstation/accounting/manual-journal-drafts.json`. When `MERIDIAN_LEDGER_CONNECTION_STRING` is
configured, `PostgresManualJournalEntryDraftStore` (ledger migration 077) holds those drafts instead,
paired with `PostgresManualJournalMutationRecoveryStore` so journal commands are serialized across
hosts. `FileAccountingMigrationRunArtifactStore`
persists retained accounting migration run evidence at
`workstation/accounting/migration-run-artifacts.json`, `FileAccountingMigrationRunWorkerPlanStore`
persists retained migration worker plans at
`workstation/accounting/migration-run-worker-plans.json`, and `FileAccountingProductionCertificationProfileStore`
persists tenant/company/fund/book certification profiles at
`workstation/accounting/production-certification-profiles.json`. Shared Accounting System endpoints let
operators execute governed migration runs or list/upsert authenticated tenant/company-scoped
migration artifacts before the
production-readiness endpoint merges only matching retained evidence into ledger-book, historical
journal backfill, dimensional backfill, configuration promotion, and close/reporting migration
checks. Migration execution requests that name a retained worker plan merge that plan's source and
migrated row counts, evidence references, and dimension scope into the retained run artifact while
failing closed on fund, ledger-book, tenant, company, kind, or count mismatches. Manual journal drafts carry a shared
`ManualJournalEntryTypeDto` so accrual, prepaid expense, expense, amortization, deferral,
reclassification, reversal, capital-call, distribution, subscription, redemption, LP-transfer,
management-fee, and general adjustment workflows persist as typed accounting records instead of
client-local labels. Accounting configuration mutation requests can carry `LedgerBookId`, and the
shared in-memory/file-backed stores key workspaces by fund profile plus ledger book so book-scoped
charts, templates, posting rules, saved tests, promotion approvals, and audit rows do not overwrite
or leak into another book under the same fund. Accounting Rules Studio dry-runs merge rule scope, event dimensions,
counterparty, generated-line dimensions, allocation target dimensions, and external GL keys into
generated posting lines before returning preview results, so browser and WPF clients do not
reconstruct dimensional accounting context locally. Text rule predicates without retained
comparison values fail closed as validation issues during dry-run preview and activation so
incomplete operator predicates cannot accidentally select a posting rule. Rule staging, dry-run
preview, and saved regression execution remain available to ledger operators, while posting-rule
promotion approval is a governed release gate that requires `AdminMaintenance`. Approved generated
posting candidates can be posted through
`/api/ledger/accounting-configuration/posting-rules/candidates/post` only when Financial Operations
can append to the configured ledger journal store; preview and projection endpoints remain read-only
and do not create GL facts. Private-capital entry types require shared treasury ledger context before
approval submission: effective date, idempotency key, fund-event type/id, and capital account
context, with optional investor, payment-intent, and settlement references. Stronger host
registrations can still replace those stores, but browser and WPF clients should consume the shared
services instead of keeping process-local accounting configuration, treasury-context validation, or
draft state. Manual journal save, validation, submission, evidence attachment, and lifecycle
requests can carry the selected `LedgerBookId`; the shared service rejects a requested book that
does not match the retained draft before normalizing, saving, approving, attaching evidence, or
applying correction transitions. Once a book-scoped manual journal draft is retained, later save,
submission, evidence-attachment, and lifecycle mutation requests must explicitly carry that same
ledger book; unscoped requests fail closed instead of mutating retained book-specific accounting
state. Shared ledger endpoints now stamp the authenticated tenant/company scope onto manual journal
workbench reads and mutations; draft storage, chart validation, posting chart resolution, and
`manual-je.*` audit rows use that retained scope so same-company accounting workflows do not blend
across tenants. Approval, rejection, posting, close-lock, reversal, and rebook
lifecycle evidence for book-scoped manual journals must also identify the same ledger book and,
when retained on the draft, the same tenant/company scope on the retained artifact, not just the
journal entry or accounting period. Manual journal evidence attachment is exposed through
`/api/ledger/journal-entry-workbench/evidence`; it requires the current draft version, validates
line-scoped attachments, writes `manual-je.attach-evidence` audit, and refuses posted, reversed,
rebooked, or close-locked entries so evidence changes happen before posting or through correction
drafts. Evidence subject resolution also normalizes `ledgerBookId` query scope carried on
private-capital fund-event and payment-intent subject ids before matching retained records, then
returns the canonical subject id with the resolved book scope so evidence packets do not fall back
to fund-level activity when callers pass encoded book-scoped subject links. The same workbench
service now enforces request-level period-lock posture across save,
submit, evidence attachment, and lifecycle mutations; validation remains read-only and returns a
critical `manual-je.period-locked` issue for locked periods. When a manual journal uses a
GUID-backed ledger period id and the ledger journal store is registered, validation also verifies
that the period exists, remains open, and belongs to the selected ledger book before approval or
lifecycle promotion can proceed. It also normalizes
`LedgerDimensionSetDto` on manual journal headers and lines, carrying fund/entity scope and
external GL dimensions from the header while enriching line dimensions from entity, instrument,
tax-lot, and cost-center fields. When a line supplies both a Security Master ID and an instrument
dimension, the two must agree. A mismatch raises the critical
`manual-je.security-dimension-mismatch` issue and blocks submission and posting. A dimension
alone remains valid. `ManualJournalEntryWorkbenchService` now loads retained manual JE
drafts and, when registered, `ILedgerJournalStore` posted journals plus `ReportPackWorkflowService`
workflow records, then delegates private-capital activity projection semantics to Financial
Operations. Posted ledger-backed fund events win over same-id drafts, and the projection keeps
fund-event rows, ordered capital-account subledger entries, ledger-impact rows, capital-account
aggregates, published report-output state, signed net activity, and incomplete-context warnings
Financial Operations-owned for both browser and WPF consumers. Posted
capital-account subledger rows and ledger-impact account scopes are reconstructed from the
shared ledger journal evidence.
`AutomatedJournalDraftIntakeService` admits automated economic events (dividends declared or
received, cash interest, corporate-action cash, management/performance fee, commission, and
withholding-tax accruals) into the same workbench queue: each event is projected through the
ledger-owned `AutomatedJournalDraftProjector`, ledger accounts are resolved onto the fund's chart
of accounts (name+symbol+account identity first, then account name, else the raw name so chart
validation flags it NeedsFix), and the balanced result is saved through
`IManualJournalEntryWorkbenchService.SaveDraftAsync` so it inherits validation, audit, and the
human submit/approve lifecycle. Intake is idempotent per event id — draft ids derive from the
event idempotency key and existing drafts are skipped, never overwritten — and skips are always
reported back to the caller. Two producers feed it: `CorporateActionDividendEventProducer` turns
effective (non-cancelled, amendment-collapsed) Security Master dividend actions with an in-window
ex-date into dividend-declared events priced by the quantity held when the ex-date begins to trade on
the listing market (selling on the ex-date keeps the dividend; buying on it does not earn it; snapshot
freshness counts back from the last weekday; without a known listing market, snapshots around the
opening that disagree block the dividend). When the first
snapshot after the cutoff shows that the last one before it may have missed a trade made before the
ex-date, the dividend is reported for confirmation (`DividendEntitlementCutoff.DoubtFrom`). The second producer,
`FeeScheduleAccrualEventProducer`, accrues management/performance fees using the same conventions
as `PartnershipInvestorAccountingProjector`. The dividend run also settles on pay date:
`DividendSettlementEventProducer` reads the workbench's posted `corp-act-dividend|…` accruals —
never a recomputed entitlement — and, once the action's pay date is inside the window and not
after the run's as-of, drafts `DividendReceived` (Dr Cash / Cr Dividend Receivable) for the booked
amount. A posted withholding accrual is treated as retained at source: cash is drafted net and
`DividendWithholdingSettled` clears the payable against the receivable. Unposted accruals are left
alone; a cancelled or undated action, a pay date before the window, or a withholding accrual still
awaiting posting is reported as a skip. A dividend whose latest pre-ex-date position is zero is
reported with `isInformational: true`: the schedule shows it in the run summary and does not block
on it. A short position is an open skip with `paymentInLieu`: the month needs investigation and does
not advance until matching short-carry journals exist or the schedule's
`shortDividendAcknowledgements` accept it (`AutomatedJournalIntakeRunner.PaymentInLieu.cs`, see
[short carrying charges](../../docs/domain/short-carry-charges.md#short-positions-over-an-ex-date)).
Dividends of 25% or more and due bills follow other entitlement rules and need the reviewed
corporate-action workflow. `AutomatedJournalIntakeRunner` chains producer →
intake and is exposed at `/api/ledger/journal-automation/dividend-intake` and
`/api/ledger/journal-automation/fee-accrual-intake` (ledger-mutation permission, fund-scoped
write tenant, mutation rate limit); the dividend lane returns a conflict when the Security Master
query service is not configured rather than silently producing nothing.
`/api/ledger/journal-automation/capital-call-issuance-intake` (same permission, tenant, and
rate-limit posture) activates the fund-economics capital-call kernel: the request carries the
operator-attested commitment register (each line must cite retained register evidence), the
runner recomputes each commitment's called-to-date basis from posted private-capital fund events
via `IManualJournalEntryWorkbenchService.GetPrivateCapitalActivityAsync` — never from the caller
— and `CapitalCallPlanBuilder`/`CapitalCallScheduleDraftBuilder` turn the fund-level amount into
balanced per-LP `CapitalCallIssued` drafts that land in the same approval queue. Runs whose
evidence or uncalled capacity cannot be corroborated return `Blocked` with reasons instead of
drafts, and intake stamps the drafts' fund-event identity into their treasury context so posting
feeds the roll-forward that corroborates the next call.
`/api/ledger/journal-automation/capital-call-funding-intake` (same declaration) records LP cash
receipts against an issued call as governed `CapitalCallFunded` drafts (Dr Cash / Cr Capital Call
Receivable, entry type General so the roll-forward never counts funding as a second call). The
fundable ceiling is recomputed server-side from the call's posted ledger activity — issuance
debits minus funding credits on the LP's receivable — so funding an unissued call, exceeding the
open receivable, or omitting retained remittance evidence returns `Blocked` with reasons instead
of drafts; partial funding drafts the funded portion and leaves the receivable balance open.
`/api/ledger/journal-automation/capital-call-default-interest-intake` (same declaration) accrues
default interest on the unfunded part of a posted call as governed drafts (Dr Capital Call Default
Interest Receivable / Cr Capital Call Default Interest Income). The called amount and receipts are
folded from posted ledger lines; the due date, rate, day-count convention and grace days are
operator-attested terms that must cite retained evidence, because the ledger does not hold them.
Interest is accrued to its cumulative amount and only the part not already posted is drafted; an
earlier default-interest draft still awaiting approval returns `Blocked`.
`/api/ledger/journal-automation/distribution-intake` (same declaration) declares a distribution and
runs `EuropeanDistributionWaterfall` per investor into `Distribution` drafts (Dr Investor Capital
and Carried Interest Allocation / Cr Fund Distribution Payable). Earlier tiers come from the
durable distribution register for posted distributions; an earlier distribution that is not yet
posted returns `Blocked`, a rejected one is ignored, and redeclaring an id with different terms is
refused. `/api/ledger/fixed-assets` lists and registers the fixed assets a fund book depreciates;
the `fixed-asset-depreciation` recurring calculation reads that register.
Default-interest accrual for late LPs is not wired yet: the kernel exists
(`DefaultInterestCalculator`, `BuildDefaultInterestDraft`), but its rate/convention/grace terms
and the installment due date have no durable server-side policy source to corroborate against.
Close-management endpoints under `/api/ledger/close-management/*`
adapt Financial Operations close-plan behavior for browser and WPF consumers: the period-plan route
projects checklist dependencies, approval sign-offs, materiality policy, late adjustments, period
  lock posture, and validation issues from Operations Continuity, the period-plan configuration route
  retains governed materiality, task owner/due-date, sign-off count/evidence, dependency setup, and dependency reasons
  through the trusted session actor and ledger-book-scoped close-plan evidence, while the task sign-off,
  evidence-review, period-lock, and late-adjustment routes retain evidence-backed task, blocker-review, lock, review request,
  approval, or rejection decisions without mutating posted journal entries locally. The period-lock
  route stamps the trusted session actor, forces human-operator origin, requires expected workflow
  version, linked report package, and close-package/report-pack/period-lock evidence scoped to the
  workflow or period and selected ledger book, and returns `ClosePeriodLockResultDto` service
  blockers for clients to render. Assistant or automation-origin close sign-off, period-lock,
  late-adjustment, and evidence-review commands are rejected before retaining decisions. Task sign-off evidence must identify
the close task, sign-off role, and workflow or close period on the same retained artifact. Late-adjustment request evidence must identify
the journal entry, workflow, or close period, and late-adjustment review evidence must identify the
retained request, journal entry, workflow, or close period. Close evidence-review evidence must
identify an active validation issue, its target, workflow or close period, and selected ledger book;
retained review rows are returned on the close plan but do not clear the active blocker. Task sign-off requests are rejected when a
projected dependency task has not been signed off or when the requested role is outside the
projected role-scoped sign-off requirements, so browser and WPF clients cannot bypass close
checklist order or approval-count governance.
The `/api/ledger/reports/accounting-package` route adapts the Financial Operations report-package
service, returning the shared financial statement package, investor capital statement, realized
gain/loss report, NAV package, line-level provenance rows, certification, validation issues, and restatement workflow metadata
without requiring browser or WPF clients to reconstruct accounting report state locally. Requests
may carry a canonical `LedgerDimensionSetDto`, and the route preserves that scope through child
statements, provenance, export artifacts, and certification manifests. Endpoint adapters stamp the
authenticated tenant/company scope onto package assembly and certification requests before calling
Financial Operations, so client-supplied tenant ids cannot move retained accounting packages across
companies. The
  companion `/api/ledger/reports/accounting-packages` route lists retained package history by optional
  fund profile, period, `ledgerBookId`, authenticated tenant/company scope, and dimension query
  filters from the same shared service;
  retained package identifiers include ledger-book scope when available and deterministic explicit
  dimension and tenant/company scope when requested so book-native and
  entity/capital-account/external-GL package variants do not overwrite each other for the same fund
  period. The
`/api/ledger/reports/accounting-packages/{packageId}/exports/{artifactId}` route returns the
retained controlled export-artifact manifest with evidence, content hash, certification state, and
live external posting disabled. The
`/api/ledger/reports/accounting-package/certification` route requires ledger mutation permission
and forwards the shared certification request to the same service so endpoint adapters resolve the
authenticated actor, reject assistant or automation-origin certification, return 404 for missing
packages, require one retained approval artifact that references the package id, certification id,
and exact period, and fail closed on draft, duplicate, stale close-plan, missing ledger-book-scoped
close/report evidence, or critically blocked retained packages.
ledger-owned capital-account impacts, so a posted fund event that touches multiple capital accounts
keeps those account/investor identities visible in shared Accounting, browser, and WPF projections
instead of collapsing every row to the event-level fallback account. When a posted fund event
matches a governed report-pack workflow, the projection maps report-pack id, workflow state,
retained publication manifest details, publication evidence hash, signer/timestamp, and matched
report-line provenance count into the private-capital report-output row.
Posted report-output rows resolve capital-account identity from the report-pack target account
first, then retained line provenance that points to one capital-account impact; unresolved
multi-account outputs stay explicit as `capital-account:unassigned` instead of being attached to
the event-level fallback account. Report-output rows also carry server-built report-output,
fund-event record, capital-account subledger, evidence-packet, and approval routes, so reporting, browser, and WPF
clients can move from a statement line back to the same fund-event ledger record without rebuilding
private-capital URLs locally.
Report-output rows also emit server-owned readiness label, reason, next action, and next-action
route from the same validation and publication state that drives `IsReportReady`, so clients can
explain report-output posture without inspecting issue codes.
Published workflow records can also match through retained publication/restatement/rejection
evidence pointers to the fund-event id, journal id, or ledger-entry id, so an event-level evidence
packet can keep the report output attached even before line provenance is populated.
Accounting configuration posting rules now carry effective dates, priority, dimensional scope,
flat and grouped `All`/`Any` event conditions, formula/allocation metadata, generated posting lines, version history, and
promotion-approval metadata in the shared ledger contracts. `/api/ledger/accounting-configuration/posting-rules/dry-run`
evaluates those rules without posting, returning the selected rule, generated lines, explanations,
and validation issues for browser and WPF clients. Dry-run previews also fail closed with the shared
`posting-rule.priority-conflict` critical issue and no selected generated posting preview when
multiple matched rules share the selected top priority, so ambiguous priority resolution is visible
before activation or promotion. If effective candidates exist for the source event but dimensional
scope or rule predicates reject every candidate, the dry-run returns `rule.no-candidate-match` and
no generated posting preview so operators can repair event data, thresholds, or scopes before
promotion or posting. Allocation rules now split generated/template
posting lines by static or formula-backed positive weights, round each allocation to cents, place
any residual on the final allocation line, and merge allocation target dimensions into the generated
line preview. Rule scope matching includes external GL dimension key/value pairs, and rule
conditions can address those same values with bare keys or explicit aliases such as
`externalGl.Department` and `gl.Department`, so department, class, book, or other external GL scoped
rules do not match dry-run events from a different external dimension. Dry-run and workspace
validation fail closed on duplicate active chart account paths,
missing or duplicate generated posting
line ids, missing or archived generated posting account references, missing or duplicate allocation ids, event-specific non-positive allocation weights, missing or duplicate condition ids, malformed amount-threshold predicate values,
inverted amount-between ranges, duplicate formula ids, missing generated-posting formula references, missing allocation
formula references, and formula-backed allocation weights that resolve non-positive while surfacing
rule-match validation issues for operator repair. Condition groups evaluate as required
`All` or `Any` predicate sets and surface service-owned explanations when a required group does not
match.
`/api/ledger/accounting-configuration/posting-rules/candidates` turns the same dry-run result into a
non-posting governed journal draft candidate by delegating to Financial Operations. The endpoint
returns selected rule/version metadata, generated posting lines with dimensions, retained evidence
links, blocking/non-blocking issues, and an approval-gated posting command when validation passes;
browser and WPF clients must still route posting through the JE lifecycle.
Candidate requests and results may carry additive book-context, economic-event, book-position,
projection-lineage, and existing rule-pack references. UI Shared transports those assertions through
the existing candidates route; Financial Operations re-resolves authoritative book/policy state and
rejects typed/legacy mismatches before returning a candidate. Ledger report filters and mapped line
dimensions also preserve optional `PositionId`. UI Shared does not trust the client snapshot, create
a new route or lineage table, or accept `JournalEntry`/`LedgerEntry` rows as posting input.
`/api/ledger/accounting-configuration/posting-rules/tests`
executes ad-hoc or saved non-posting regression test cases through the same dry-run engine and returns
per-case pass/fail assertion evidence for selected rule, selected rule version, balanced posting, expected generated posting lines,
generated line dimensions, and expected issue-code
checks. `/api/ledger/accounting-configuration/posting-rules/test-cases` saves workspace-owned
regression cases with mutation permission, audit evidence, and retained evidence links on the test
case itself; activation and promotion readiness validate that saved-case evidence references the
test case id, expected rule id, or expected rule version. Posting-rule upserts retain
service-owned version rows when a rule is created or its `RuleVersion` changes, capturing actor,
timestamp, mutation evidence, and the current promotion approval snapshot.
`/api/ledger/accounting-configuration/posting-rules/promotion-approvals` approves only the current
retained rule version, rejects stale-version approvals, requires approver notes plus retained
approval/review evidence that references the retained rule, current version, and approval id in
the same retained artifact,
requires retained saved regression coverage for that current version, runs those saved tests through
the dry-run assertion engine, rejects assistant or automation-origin approval requests before
mutation, updates the matching version snapshot, and appends
`posting-rule.promotion-approve` audit evidence. Replaying the same approved promotion id is
idempotent and does not append a second audit event; submitting a different approval id for an
already approved rule version is rejected so the retained approval lineage cannot be overwritten.
  Configuration activation
  now evaluates the same readiness path: the activation endpoint is an `AdminMaintenance` release
  gate, rejects assistant or automation-origin release requests, and requires retained activation,
  approval, certification, sign-off, or review evidence before `configuration.activate` can be
  audited; promotion-gated posting rules require approved promotion
  evidence plus saved current-version test coverage with retained regression evidence that identifies
  the test case, expected rule, and expected version in the same artifact, same-priority overlapping
  effective rules are rejected as deterministic selection conflicts, and any failing or evidence-weak
  saved regression case blocks activation before a
`configuration.activate` audit event is appended.
Manual journal lifecycle actions are exposed
through `/api/ledger/journal-entry-workbench/lifecycle-action`; submit, approve, post, reject,
close-lock, reverse-draft, and rebook-draft transitions stay server-owned, require human action
origin, retain `JournalEntryLifecycleTransitionDto` rows, and append accounting action audit
evidence. Direct submit-approval requests use the same retained submit transition. Lifecycle validation remains a non-release check, while
review/release transitions require `AdminMaintenance` at the endpoint boundary. Approval and
rejection requests require reviewer notes plus retained approval, rejection, sign-off, or review
evidence that identifies the journal entry or accounting period. Posting requests require operator
notes plus retained posting, approval, certification, sign-off, or review evidence with the same
journal or period provenance. Close-lock requests also require retained close, period-lock,
sign-off, certification, approval, or review evidence that identifies the journal entry or
accounting period.
Draft save and approval submission remain mutable only for `Draft`, `NeedsFix`, and `Rejected`
entries; submitted, approved, posted, reversed, rebooked, and close-locked entries reject direct
draft edits or duplicate submission and must use lifecycle actions or correction workflows.
Rejected and needs-fix entries that are reworked through draft save clear stale submission,
approval, posting, and close-lock fields before returning to editable draft state, while retaining
their lifecycle transition rows and audit trail.
Reversal and rebook requests create separate correction drafts instead of mutating the posted entry,
and require retained reversal, rebook, correction, approval, or review evidence before the original
posted entry transitions; that evidence must identify the posted journal entry or accounting
period. Direct reversal/rebook is available only while the entry is `Posted`;
`CloseLocked` entries reject direct correction actions and must use governed late-adjustment or
restatement workflows.
`/api/ledger/private-capital/activity` can also be filtered by `fundEventId`, `capitalAccountId`,
`investorId`, and `paymentIntentId`; the endpoint returns a recomputed slice so report-package and
payment-intent drill-throughs retain matching events, subledger rows, ledger impacts, report
outputs, fund-event ledger records, payment-intent workflows, counts, and net activity without
leaking unrelated capital-account rows. Account, investor, and payment-intent filters retain a
posted fund event when any child capital-account subledger row, GL impact, report-output row, or
payment-intent workflow matches, then derive filtered account totals and net activity from the
retained subledger rows before falling back to event-level rows. Each fund-event ledger record is
rebuilt server-side through the Financial Operations-owned `PrivateCapitalFundEventLedgerRecordBuilder` from the filtered
projection rows so browser and desktop clients receive a
single event-level view containing event state, subledger impact, GL impact, evidence, approval,
and report-output posture. Those rows also carry top-level journal, memo, gross/net activity,
capital-account opening/ending net activity aggregated across all matching child subledger rows,
payment/settlement, canonical activity route,
event evidence-packet route, approval id/route when an approval exists, child-count, primary
report-output route/workflow, publication manifest, provenance fields, server-derived
readiness label/reason, and next-action route from the grouped source rows so filtered
drill-throughs stay useful without client-side stitching. Event and capital-account subledger
records also include classified evidence categories for source support, capital-account subledger
support, ledger impact, approval state, and report output readiness, giving browser and desktop
clients a single server-owned evidence-coverage model instead of a flat link list that every client
must reinterpret.
Payment-intent evidence is also server-owned: fund-event and capital-account projections surface
payment intent readiness, retained cash evidence, settlement references, and a dedicated
`payment-intent` evidence packet with requester, payee, account scope, business purpose,
approval policy, retained source evidence, expected-cash, bank/cash evidence with retaining
operator attribution, reconciliation,
audit-history, and execution-deferred nodes. Bank/cash artifact refs carry capture channel/source
reference plus extracted amount, currency, date, settlement reference, transaction id, and status
fields validated against the expected cash movement, and explicit payment/settlement evidence links
must match the current intent before they satisfy readiness or appear as workflow bank/reconciliation
proof. Retained return, reversal, rejection, void, or failed-payment evidence is classified as
cash-evidence when it references the current intent. This layer documents cash-movement intent and
proof; live treasury payment execution remains outside the shared UI service boundary.
Projections expose the event-level record collection as an empty list when
no fund events qualify, keeping browser and desktop consumers on the same non-null contract.
Posted private-capital fund events inherit the owning ledger book's base currency through
fund-event rows, ledger impacts, capital-account subledgers, and report outputs so multi-currency
fund books do not appear as USD-only activity after posting.
Report-output rows keep `IsPublished` separate from `IsReportReady`: a retained publication can
remain visible for audit, but readiness stays false until the linked fund event is posting-ready
across approval, retained evidence, GL impact, capital-account impact, and report-specific
publication or line-provenance evidence. Fund-event source evidence remains visible on the row for
audit context, but it does not satisfy report-output readiness by itself. Fund-event and
capital-account report-output evidence categories require at least one report output, every linked
report output to be report-ready, and at least one retained report evidence link before the
evidence lane is complete.
`/api/ledger/private-capital/fund-event-record` returns one of those shared event-level records
directly by `fundEventId`, including child rows and readiness posture, and returns 404 when the
fund-event id is absent instead of sending clients an empty aggregate to interpret.
`/api/ledger/private-capital/fund-event-command-center` wraps the same source-backed event record
with command-center lanes for evidence, workflow, ledger impact, capital-account impact, treasury
expectation, reconciliation, report usage, delivery, tax support, and audit history plus retained
support packages. The support package rows cover operational evidence, payment intent, report
output, delivery, tax support, and audit support readiness, with review-required actions when
retained package evidence is missing. It requires `fundEventId`, returns 400 when the selector is
missing, and returns 404 when the event is absent.
The Financial Operations-owned `PrivateCapitalCapitalAccountSubledgerBuilder` also groups those event-level records with the
running capital-account subledger, ledger impacts, report outputs, retained evidence, approval
queue, posted/published counts, and validation issues into a capital-account-level record.
The subledger builder now emits the same readiness enum, label, reason, next action, and
next-action route shape used by fund-event ledger records, rolling up blocked, evidence-missing,
approval-pending, posting-review, report-review, ready, and published states without client-side
recalculation.
`/api/ledger/private-capital/capital-account-subledger` returns that grouped subledger directly by
`capitalAccountId`, returning 404 when the capital account is absent and 400 when multiple investor
or currency subledgers match until the caller also provides `investorId` and `currency`.
`/api/ledger/private-capital/report-output` returns one private-capital report-output row by
`reportOutputId`, `reportPackId`, or `fundEventId` with optional capital-account and investor
filters, returning 404 when no report output matches and 400 when the selector is missing or still
matches multiple outputs.
`CapitalAccountWorkbenchService` composes the shared private-capital activity projection with
retained report-pack workflow records to produce the narrow `/api/ledger/private-capital/capital-account-workbench`
surface. It exposes investor-level capital-account evidence, governed allocation policy trace
fields with effective windows, approval references, replay inputs, statement publication,
restatement changed-line lineage, and audit-support drill-through rows without creating a
browser-only or WPF-only read model.
This private-capital slice is intentionally limited to the unified fund-event ledger,
capital-account subledger, retained evidence, approval, governed report-output, and readiness
reason/action projection. Do not expand UI Shared into cap-table administration, broad LP portal,
native live-payment execution, full forecasting, or Backtesting Studio behavior unless a later
roadmap item reopens those lanes.
The evidence fabric also resolves `private-capital-fund-event` subjects from the shared manual
journal entry workbench projection. Subject discovery enumerates retained workbench draft scopes
and posted ledger-book fund scopes first, then loads each fund-scoped projection so non-default
funds such as `fund-alpha` appear in the evidence subject list instead of only resolving by direct
event id. Its packet uses the `private-capital-fund-event-review` template to require linked
fund-event state, retained evidence, approval state, capital-account subledger impact, GL impact,
and report output before the event-level evidence graph can be treated as complete. Report-output evidence artifacts prefer the direct
`/api/ledger/private-capital/report-output` route when the shared row provides it, keeping
evidence graph drill-through aligned with the endpoint and workstation review surfaces.
Evidence packets and graph responses also calculate the v0.18 Operational Evidence Graph
proof-chain layers server-side, mapping packet nodes to Source, Normalization, Reconciliation,
Ledger, Capital accounts, Close, Reporting, Delivery, and Audit coverage. Browser and WPF clients
should render that shared coverage instead of deriving their own lifecycle labels.
Private-capital fund-event and payment-intent evidence packet, graph, validation, and manifest
routes honor `ledgerBookId` query scope and propagate it through `EvidenceSubjectDto`, so
book-scoped accounting surfaces do not fall back to fund-wide activity when loading evidence.
Generated reporting-run deliveries also retain a `ReportingRunDelivery` evidence packet with
recipient scope, source report-writer artifacts, delivery artifact checksums, dataset/template
version, and request history so scheduled no-code report packs have the same audit-facing delivery
lineage as published governed report packs. When the generated run manifest carries a resolved
`ReportAccessPolicyDto`, the evidence packet uses that policy for its entitlement scope so
restricted group/company and private scheduled report-writer packs do not lose their audience lock
at delivery time. Historical delivery packages can expose structured compatibility metadata for
evidence projection. New recipient access is projected from non-secret governed grant state and the
server transport capability catalog; browser and WPF clients must not parse, retain, or reconstruct
bearer links.
Their generated CSV/HTML/PDF artifacts include
manifest-owned report-writer grid metadata rows plus any manifest-owned rendered grid columns,
rows, warnings, lineage, data-dictionary fields, and validation checks. Generated XLSX packages include a
`ReportWriterGrids` worksheet with grid id, title, kind, artifact URI, dimension count, metric
count, formula count, and validation summary counts plus `ReportWriterGridRows`, `ReportWriterDictionary`, and
`ReportWriterValidation` worksheets for rendered row values, output field lineage, generated field
flags, and row-count/source-lineage checks. Governed schedules retain an optional
`DatasetSourceId`, never caller-provided rows. `ReportWriterDatasetSourceService` resolves the
approved retained portfolio-cut, Top-N/contribution, or cross-fund source on the server, allowing
scheduled no-code packs to deliver source-backed pivot, Top-N, contribution, and formula output
without accepting pasted operator data as accounting evidence. Individual retained grids can also
be exported as JSON, CSV, XLS/XLSX, or PDF from the same policy-aware run artifact.
The shared workflow library owns close-lane command routing as well: `AccountingReviewOperationsContinuity`
targets `OperationsContinuity` and `AccountingReviewCloseReadiness` targets `OperationsClose`, with
route metadata tied to the operations-continuity API. Browser and WPF clients should consume those
target tags instead of inventing client-local close-workflow routes.
The same shared library also exposes the design-document `Primary Operator Workflow` sequence:
`Import`, `Validate`, `Reconcile`, `Investigate`, `Approve`, and `Report`. Keep that sequence in
`BuiltInWorkflowDefinitionProvider` aligned with browser shell continuity and WPF launch targets so
client shells do not maintain separate primary workflow catalogs.
`ExtensibilityCatalogService` aggregates shared extensibility registrations. Built-in providers
adapt workstation workflows and actions, governed reporting templates, Identity role/permission
profiles, accounting configuration, posting-rule mappings, provider connection lifecycle, and draft
tenant-template/domain-extension seams into `ExtensibilityRegistrationDto` records. Browser and WPF
clients should consume that catalog instead of inventing local extension vocabularies; registrations
configure routing, review sequence, evidence expectations, scoped authority, templates, mappings,
and ledger controls without owning domain writes.
`ExtensibilityConfigurationService` persists tenant-template bundles and activation attempts through
`IExtensibilityConfigurationStore`. The default workstation registration uses
`FileExtensibilityConfigurationStore` under tenant-specific
`workstation/extensibility/tenants/{tenantId}/configuration-bundles.json` snapshots resolved from
the session-derived workstation tenant context.
Activation fails closed when a tenant template or domain extension attempts to override core object
identity, audit trail, or financial calculation integrity, and when bundled configuration envelopes
are not already approved with retained approval actor/timestamp evidence. Successful activation marks
bundled configuration envelopes `Active` with the session-derived actor and linked audit event
metadata.
The workstation API exposes that catalog at `/api/workstation/extensibility/catalog` so browser and
WPF clients can consume one shared stable-core and configurable-layer registry. Tenant-template
bundles are listed and saved under `/api/workstation/extensibility/tenant-templates`, activation
runs through `/api/workstation/extensibility/tenant-templates/{tenantTemplateId}/activate`, readiness
is exposed at `/api/workstation/extensibility/tenant-templates/{tenantTemplateId}/readiness`, and
activation history remains readable at
`/api/workstation/extensibility/tenant-templates/{tenantTemplateId}/activations`.
The built-in `accounting-records-evidence-review` workflow owns the v0.15 accounting-records
review path across retained source records, normalized activity, reconciliation cases, ledger
evidence, approvals, document attachments, export manifests, and report-pack/restatement lineage.
Browser and WPF command surfaces should consume that shared workflow instead of creating separate
accounting-record launch lists.

`/api/ledger/periods/{periodId}/accounts/running-balance?account=...` returns one account's
postings in the period with a running balance, optionally narrowed by `symbol`,
`financialAccountId` and `dimensions` (the JSON dimension set of one trial-balance row, matched
exactly after the book's fund is defaulted as the period trial balance does), under the same ledger read permission as the other period routes.

`DirectLendingOperationsReadService` adds a subledger-to-GL tie-out when a ledger journal store is
registered: servicing principal, accrued interest and accrued PIK are compared with the net
balance of the loan's `LoanPrincipal`, `AccruedInterestReceivable` and `PikInterestReceivable`
control accounts, and a difference above 0.01 is a `SubledgerTieOut` warning close blocker.
It and the obligation agenda read loans in groups of 50 when the service implements
`IDirectLendingBookEvidenceReader`; if a group fails, the agenda reads that group loan by loan so one
unreadable loan is reported without hiding the others. The ledger query stays one per loan.

`BrokeragePortfolioSyncService` retains a per-account activity history
(`activity-history/{fundAccountId}.json`): each sync's fills and cash transactions are merged by
provider id, so rows later snapshots no longer return are kept without duplicates. The current
projection is unchanged and remains the latest provider snapshot. The history and the projection it
falls back to are used only for the external account the fund account is currently linked to, and cash amounts keep the broker's
sign so a reversal nets against its receipt. `BrokerageSyncActualCashActivitySource`
reads interest/coupon and principal/paydown cash for held symbols from that history (or from a
fresh projection) and supplies it to expected-income reconciliation.

Evidence Vault packet exports stream retained local artifacts through a bounded 64 KiB read
window into private staging while the canonical SHA-256 primitive hashes the same bytes. The
copy boundary buffers smaller digest reads so a source that fills the window does not incur extra
staging writes and durable quota checkpoints at the hash implementation's read size. Each actual
staging write still reserves capacity, flushes its bytes, and reconciles the reservation before
the next source read; partial reads retain the same accounting and cancellation behavior. The
100 MiB per-artifact limit applies to bytes actually read, including growth after the initial
file-size check. Source hash mismatches, read failures, and cancellation abort the package.
Artifacts, manifest, and index are staged before publication; no-overwrite moves publish the
scoped index last, which is the visibility boundary used by vault readers. Failure cleanup removes
only the attempt's private stage and paths it successfully moved, preserving existing packages.
The shared `AtomicFileWriter` continues to own file flushing and directory durability.
Intake and export now reserve package/count, tenant, and disk capacity through
`Meridian.Documents.EvidenceStorageQuotaCoordinator` before writing. The shared adapter measures
published artifact/manifest/index bytes and owns attempt-specific publication and recovery;
Documents owns policy, durable reservations, and concurrent admission. Source growth extends a
reservation before additional writes; publication reconciles to actual bytes. Exclusive attempt
leases protect live writers, and the next write reclaims abandoned reservations while preserving
published evidence. Failed cleanup retains the charge until recovery succeeds.
`AddEvidenceArtifactStorage` binds these limits and registers the shared store for both the
browser workflow fabric and WPF Accounting feature. Direct consumers without host configuration
retain the same default limits. Explicit `CompositionConfiguration.HostConfiguration` settings
take precedence over a registered `IConfiguration`, including hosts composed from a plain
`ServiceCollection` without an `IConfiguration` registration.

[`Meridian.Documents/README.md`](../Meridian.Documents/README.md#evidence-storage-quota-configuration)
documents `EvidenceVault:StorageQuota`, defaults, tenant budgets across company scopes, and the
shared-local-filesystem deployment boundary. Stores freeze options at construction. This bounded
PRD-105 slice retains streaming copy and index-last publication; retention policy, broad runtime
ownership, and quota admission for document-review metadata rewrites remain open.
Focused coverage is in `FileEvidenceArtifactStoreExportTests`, `FileEvidenceArtifactStoreQuotaTests`,
and `EvidenceStorageQuotaCoordinatorTests`, including simultaneous near-limit writes, underestimated
sizes, disk pressure, cancellation/retry, actual-byte reconciliation, and abandoned-attempt recovery.

`WorkstationOperationsJsonContext` includes the accounting-record summary, evidence-category, and
private-capital shadow NAV tie-out DTOs so shared workstation endpoints can serialize the same
Financial Operations payloads that desktop clients round-trip from `Meridian.Contracts.Workstation`.
The built-in `strategy-to-paper-review` workflow keeps its compatibility identifier while presenting
the design-document `Research to Paper Review` label and research-to-backtest market pattern, so
browser and WPF command surfaces share the same research-to-paper continuity language.
Portfolio is also a first-class shared workflow library lane. The built-in `portfolio-position-review`
workflow owns Portfolio workspace entry, aggregate exposure review, run-portfolio inspection,
brokerage-sync review, and snapshot import targets so Portfolio is not hidden inside Reporting.
Run comparison endpoints consume contract-owned compare and diff payloads from
`Meridian.Contracts.Workstation`; keep request/result schema additions in contracts and let this
layer focus on endpoint validation, dependency resolution, and service orchestration.
The host-composed W6 path is the Covered Call endpoint and `CoveredCallBacktestService`, registered
by `AddWorkstationSharedServices`, into the shared `IStrategyRepository`. `CoveredCallRunProjection`
requires operator acceptance text as a requirement, while the service requires a bounded, strict
`evidence://evidence-vault/{vaultId}` reference whose manifest resolves through the scoped
`IEvidenceArtifactStore` before queueing the native run. The service records the exact
tenant/company-scoped pre-execution entry, and shared store/read/review/Trading services preserve
that scope and lineage.
`ICoveredCallBacktestService` and `IEvidenceArtifactStore` expose only scoped overloads; the
obsolete fail-closed unscoped slots were removed on 2026-11-20 (see the contract compatibility matrix).

The Strategy promotion surface uses `/api/promotion/approve`; it cannot create a generic paper
session as a promotion substitute. A checklist item becomes ready only from a durable approved
promotion record with operator, time, audit reference, the canonical checklist id, keyed evidence
matching the source run, and an exact same-scope Paper child with matching parent and strategy
identity. Missing or mismatched authority stays review-required.
New Covered Call promotion decisions use the retained option-inclusive performance shown in
review. Older runs without those economics need a new backtest for a new decision. The native
ledger, fills, and cash flows still cover the underlying account, and the result discloses that
coverage along with the option input limitations.
Covered Call lifecycle publication also follows durable truth: `Completed`, `Failed`, and
`Cancelled` are exposed only after their matching repository append succeeds. Queue rejection or a
terminal-append outage reports `PersistenceDegraded` instead of inventing a terminal lifecycle, and
result-cache reads/writes remain best-effort so cache configuration cannot overturn a durable
completion or prevent result rehydration.
`BacktestStudioRunOrchestrator` remains outside host composition. Strategy Designer
requires exactly one captured result and its production compiler currently captures none, so that
endpoint fails closed and is not W6 closure evidence.
Single-family-office workstation contracts live in `Contracts/FamilyOfficeContracts.cs` with a
matching `Serialization/FamilyOfficeJsonContext.cs` source-generated JSON context. The shared
`FamilyOfficeReadService` assembles the workstation overview from fund-structure, fund-account,
portfolio, ledger, and reconciliation read seams and exposes `/api/workstation/family-office/*`
endpoint reads for overview, returns, balance sheet, entities, and ownership graph. `PublicAssets` lists an
account's positions when they were reported with its current balance, and the part they do not explain as
an `UnmatchedValue` line; a null market value means unknown, not zero. `StatementTieOutService` (Application) compares an
account with its accepted statement for a declared date and never compares a statement with itself; the last
recorded check decides the account's reconciliation status in `AccountCoverage`. `/family-office/returns` measures the total, each
owner and each account through `HouseholdReturns` and the shared return kernel, and withholds a group's figure when any account in it lacks confirmed history. Family-office financial
summaries must carry source-system, source-document, as-of, valuation, evidence completeness,
reconciliation, review metadata, empty-state guidance, and degraded-state warnings so browser and
WPF operators can trace values back to governed evidence without client-local schema forks.
Diff responses now include strategy id/version metadata, lineage relation, compatibility level,
engine/mode context, artifact completeness, and warnings so operators can compare strategy
versions and execution engines without inferring risk from run names alone.
Promotion readiness projections also preserve retained checklist and evidence references from the
strategy promotion record. Live promotion remains review-required when those evidence references
are absent, which keeps browser and WPF operator states aligned with the server-owned promotion
gate.
Lean result ingestion uses `CanonicalBacktestResultNormalizer.FromLeanResult` from
`Meridian.Backtesting.Sdk` so imported QuantConnect runs enter the same `BacktestResult` storage
and comparison model as native Backtest Studio output. Summary-only Lean imports must retain their
coverage warnings so Strategy/Portfolio compare and diff views do not imply fill, cash-flow,
attribution, or ledger parity that was not imported.
The shared Investment Accounting Transaction Lab service previews Books Before Broker accounting
impact for trades, dividends, fees, accruals, corporate actions, and broker-reconciliation examples.
It emits balanced expected-journal candidates, trial-balance deltas, ledger-impact flags, and
reconciliation expectations through `/api/fund-structure/accounting/transaction-lab/preview`, so
browser and WPF clients can consume the same accounting lab contract instead of rebuilding
accounting rules locally. Requests can opt into explicit Books Before Broker mode to receive
broker-staging readiness, evidence/source blockers, required accounting and broker-routing
approvals, and the expected broker action before any paper/live movement is staged.
Report-pack workflow state is shared here as well: the W4 path moves `Draft` packs to `InReview`
through submission, then to `Approved`, and finally to `Published`; publication requires sign-off,
evidence hash, retained manifest metadata, and retained evidence links for every report-line
provenance pointer so browser and WPF clients do not invent local lifecycle or no-orphan-evidence
rules. The shared W4 acceptance filter keeps governed report-pack acceptance evidence separate from
evidence-vault manifest/export support so pilot readiness cannot mark W4 done from support
artifacts alone, and pilot artifacts should pass through that filter before serialization so the
`GovernedReportPack` stage gate reflects the shared acceptance/support split. The shared
report template registry now seeds built-in Reporting templates as approved immutable records and
exposes shared list, draft, submit, approve, reject, and render routes under
`/api/fund-structure/reporting/templates*`. Draft versions cannot render until approved, invalid
drafts cannot enter review, and approving a new version marks earlier approved records as no longer
latest without mutating built-in history. In local/development composition, custom draft and
approval records are retained under the resolved workstation data root at
`workstation/reporting/report-templates.json`, so template authoring state survives host restart.
Production omits that file authority and returns `503` for custom-template mutations until a
durable governance store is available; the immutable built-in catalog remains readable. Approved
custom templates can carry report-writer grid
definitions; the shared registry validates and renders those grids through `ReportWriterGridEngine`
instead of returning browser-local or WPF-local calculations. Render requests may include temporary
grid definitions for live no-code previews; the registry renders that request-scoped layout without
persisting it back to the approved template. Registry normalization preserves the authored
drag-and-drop order for grids, row fields, column fields, metrics, formulas, and filters while
trimming duplicates, so preview and approved runs use the same layout an operator saved. Rendered
grid responses expand pivot column fields into first-observed cross-tab metric columns instead of
flattening them into extra row groups, while formulas continue to evaluate against each row's
aggregate metric totals. They also carry input/output row counts, filtered-input row counts, source
fields, metric source mappings, formula dependencies, and saved filter lineage so browser and WPF
previews can display the same audit trace as retained exports. Template governance validation now
blocks report-writer formulas that reference unknown metrics/formulas, unsupported `total(...)`
fields, or self/forward/circular formula dependencies before those templates can enter review or
approval, while recognizing supported helpers such as `median(...)`, `stdev(...)`, `safeDivide(...)`, `percent(...)`,
`basisPoints(...)`, `round(...)`, and `if(...)` as functions instead of missing row fields.
Draft formula validation reads hyphenated bare references with the same
`ReportWriterFormulaReferences` rule as the grid engine, so `pnl-fees` between two known metrics
validates as subtraction while a real `net-pnl` metric stays one reference.
`IReportingSchedulePeriodResolver` (`LedgerReportingSchedulePeriodResolver` over
`ILedgerJournalStore`) gives `ReportingScheduleService` the durable accounting-period id for a
period-close schedule's as-of date; the schedule service never derives a period selector from a
calendar date. Its `ResolveNextClosePeriodAsync` names the next period to close (the following
period for monthly, the fiscal quarter-end or year-end period by ledger period number for
quarterly and annual), and the schedule takes its as-of date, due date and period id from it.
When that lookup fails at advance time the schedule moves on by calendar and records
`UnresolvedPeriodCloseAfter`; `RealignPeriodCloseToLedgerAsync` repeats the lookup before the next
run, corrects the date and persists it under the execution lease before the run starts (lease
renewal matches the stored payload), deferring a due run that is not yet due on the corrected date.
Browser and WPF clients should render that shared
template state instead of treating built-in templates as the full authoring workflow.
Template definitions and report-pack workflow records now carry shared access policies for
user-locked, restricted user/group/company, and company-wide report audiences. `ReportAccessPolicyEvaluator`
normalizes and validates those policies, `/api/fund-structure/reporting/templates*` filters and
guards template reads/renders with the session actor, role, role-profile group, company id, and
admin override, report-pack lifecycle and delivery-history/attempt endpoints enforce the same policy
before mutating or exposing package state, and the workstation Reporting payload filters restricted
template and report-pack rows before distribution and recent-run aggregates are projected.
`GovernedReportingTemplateCatalog` adapts the latest approved registry template versions into
`IReportingTemplateCatalog`, allowing ad-hoc runs and due-schedule orchestration to execute approved
custom report-writer templates through the same run-store path as built-in reports. The
`/api/fund-structure/reporting/runs` command also evaluates the template access policy before
orchestration, so a direct run request cannot bypass the list/render filters for private or
restricted report templates. Reporting schedule upserts and manual schedule runs apply the same
governed template access check, so locked custom templates cannot be scheduled or run from an
existing schedule by callers outside the owner, user, group, or company policy. Reporting payload
reads, including the embedded `FundOperationsWorkspaceReadService` reporting summary behind the
fund workspace view, also filter schedule rows, `scheduleDeliveryPlans`, and `DeliveryAttempts`
through the visible template/workflow set for the current `ReportAccessQueryContext`, so
unauthorized users cannot infer locked schedule recipients, delivery modes, due dates, package
links, or delivery status from the read model.
`ReportingStarterKitService` resolves the Reporting module starter-kit catalog and, in
local/development composition, persists selected editable starter state and provisions seed
schedules through `ReportingScheduleService` with `Draft` state instead of bypassing schedule
governance. Production keeps the catalog read-only and returns `503` for provisioning while no
durable starter-kit authority is registered. The
`/api/fund-structure/reporting/starter-kits` and
`/api/fund-structure/reporting/starter-kits/{kitId}/provision` endpoints require the same reporting
read/workflow permissions as the surrounding Reporting API, and `ReportPackRunReadService` carries
both the starter kit catalog and selected kit state in `WorkstationReportingPayload`.
Approved custom report-writer templates carry their saved grid definitions into the reporting
catalog as well. Generic ad-hoc and scheduled runs now retain `report-writer://.../grids/{gridId}`
artifacts and audit the grid count, so pivot, Top-N, contribution, and custom-formula grids remain
visible in run evidence after publication or schedule execution instead of existing only in the
template preview response. Reporting manifests and workstation run projections also retain the
resolved report-writer dataset source id, label, row count, and generated-grid validation summaries
when ad-hoc or scheduled automation uses a governed source-backed dataset. `ReportWriterGridArtifactService` serves those retained grids through
`/api/fund-structure/reporting/runs/{runId}/report-writer-grids/{gridId}` as JSON by default, with
`format=csv`, `format=pdf`, and `format=xlsx` downloads for operators that need direct grid extracts
or allocator-ready grid previews from a governed run artifact; `format=xls` and `format=excel` are
compatibility aliases for the same canonical `.xlsx` workbook. PDF shows up to 28 retained rows
in tables with repeated headers and column bands for wide pivots. XLSX includes the retained rows
with numeric formatting, plus lineage, data dictionary, validation, and branding sheets.
Values beyond Excel's numeric precision are carried as exact text and counted on the validation
sheet. CSV uses canonical field keys for downstream ingestion. All grid downloads evaluate the
retained run's access policy at read time.
`ReportPackRunReadService` uses the same registry list when it is registered, so Reporting payloads
include custom template drafts, in-review records, approvals, latest-approved status, and
report-writer grid metadata alongside built-in templates. For custom templates, that projection
keeps row fields, column fields, metrics, formula expressions, Top-N, sort settings, and saved
filters in the shared payload so browser and WPF surfaces can render no-code report-writer canvases
without client-local template parsing or recalculation. The projection also attaches a
source-backed report-writer field catalog from `ReportWriterDatasetSourceService`, including
dimension, metric, and generated-field entries with dataset and data-type metadata, so no-code
authoring palettes can offer the full retained portfolio, analytics, and consolidation dataset
instead of only fields already placed in a saved grid. Contribution grid renders include the
server-generated `contributionPercent` and `contributionAbsPercent` columns, allowing clients to show
signed and absolute percentage-of-P&L breakdowns for offsetting winners and laggards without
recalculating contribution math.
`ReportWriterDatasetSourceService` also projects those retained report-writer datasets as
`reportWriterDatasetSources` for both `ReportPackRunReadService` and
`FundOperationsWorkspaceReadService` Reporting summaries. The projection includes a combined source,
dedicated portfolio-cut, Top-N/contribution analytics, cross-fund consolidation sources, and a
certified operational data-mart source that enriches retained rows with row-lineage keys, lineage
manifest pointers, evidence-index links, source run ids, validation state, reconciliation state,
certification posture, and permitted consumers. Each source carries its own field catalog plus
source-backed rows that the non-authoritative template preview renderer can inspect. Authenticated
governed run and schedule clients submit an optional `datasetSourceId`; `ReportingRunCommandService`
and `ReportingScheduleService` resolve retained portfolio-cut, Top-N/contribution, or cross-fund
rows on the server for approved report-writer templates. They reject explicit `datasetRows` for a
bound production scope, so pasted or fixture preview data cannot become certified report input.
The template projection also carries registry-owned audit and version-control metadata, including
based-on version, created/updated/submitted/approved/rejected actors and timestamps, decision
rationale, approval reference, validation issues, and retained template audit events, so clients do
not reconstruct governance lineage from display labels.
Generic Reporting orchestration and governance share one operator read model here. With the
reporting database configured, `IReportingRunStore` resolves to `PostgresReportingRunStore` and
`IReportingScheduleStore` resolves to `PostgresReportingScheduleStore`; those stores retain and
verify tenant-scoped certified manifests/run audit and tenant/company-scoped schedule snapshots.
`FileReportingRunStore`, `FileReportingScheduleStore`, custom-template/starter-kit stores, and
legacy report-pack repositories remain local/development compatibility only. They do not satisfy
production deployment readiness, and production composition does not register them or silently
fall back to them. Remaining legacy report-pack reads return `410` when their repository is absent;
custom-template mutations and starter-kit provisioning return `503`. Production composition
without a Reporting or documented ledger PostgreSQL connection fails registration. The
UI host runs checksummed Reporting migrations before starting the listener or hosted workers;
database or migration failure stops startup. Remaining authority gaps leave production reporting
`Required/NotReady` and run/schedule/read routes service-unavailable, while local/development file
compatibility composition is explicitly degraded and those routes remain blocked. The default
shared composition no longer
registers the legacy `IReportPackWorkflowRecordStore` or `IReportPackDeliveryRecordStore`;
explicitly supplied legacy records remain historical compatibility only and are not approval,
release, restatement, recipient-access, or transport authority. `ReportPackRunReadService` projects
the available run and schedule sources into `WorkstationReportingPayload`, while canonical action
state comes from the governed run DTO. Browser and WPF Reporting surfaces should consume those
recent-run rows instead of
reintroducing fixture rows in workstation bootstrap payloads. Recent-run
rows now expose run-series/version metadata, latest generated/latest approved pointers, retry
reason, and changed/added/removed report-writer line counts from the retained Reporting manifest.
`ReportingDeploymentReadinessService` independently checks the probed PostgreSQL governance,
artifact-vault, immutable close/reconciliation evidence, run, schedule, access-grant, delivery, and
receipt schemas and their concrete store graph. It also requires exact-scope recipient
destinations, the canonical PDF/XLSX client-document renderer, deterministic certified-artifact
production, a configured durable ledger-presentation source, the exact PostgreSQL
accounting-period release-consistency gate, and both a complete schema probe and the current
process's successful reporting, ledger, fund-account, and fund-structure migration receipts.
The same readiness graph requires migration 013's statement document/revision tables, all four
document and revision triggers, the exact
`reporting-statement-reconciliation-authority:v1` compatibility marker, and a concrete
`PostgresStatementReconciliationReportAuthorityStore`; registration of the backend-neutral
contract or a file adapter cannot satisfy that component.
Reporting startup also integrity-reloads the one reconciliation queue shared by statement
casework, Operations Continuity, hard close, and Final evidence; readiness requires that receipt and
the running schedule and secure-delivery workers with valid options. PostgreSQL-shaped source
registrations without those completed source migrations remain blocked.
During the delivery worker's explicit one-time initial-start state, the schedule worker excludes
only the two worker-liveness receipts so independently starting workers do not deadlock on startup
order. Once delivery succeeds, fails, stops, or becomes stale, its liveness blocks schedule polling
again; every durable store, migration, configuration, and non-worker blocker always remains
fail-closed.
`GET /api/workstation/reporting` returns `503`
when any component is missing instead of inheriting Accounting health or a fallback Reporting
payload; workstation structured Reporting exports apply the same fail-closed posture. A successful
payload includes the sanitized `deploymentCapability`.
Capital-account `Pdf`, `Xlsx`, and `ClientPackage` outputs keep the verified checkpoint-bound
`LedgerFinancialReportPack` intact and ask the existing `LedgerClientReportExportService` for the
same canonical PDF/XLSX pair. That shared service uses the composition-root
`FinancialReportDocumentRenderer`; `DocumentsReportingPrimaryDocumentRenderer` is only an adapter
and does not rebuild the partners-capital presentation with `ClientGradeReportRenderer`. A
standalone `Pdf` or `Xlsx` output retains the corresponding canonical document, while
`ClientPackage` declares exactly one `<runId>.pdf` and one `<runId>.xlsx` and retains both exact
hashes and sizes from the same certified manifest. Governance release requires the complete
retained pair for `ClientPackage`, and secure distribution rejects commands that select only one
primary document from that package.
Before ledger hard close, `AccountingClosePostingWorkbenchBridge` acquires an exact-scope lease from
`IReconciliationBreakQueueRepository`. The file repository freezes the fund/book/period/as-of queue
head and its hash into the integrity-validated reconciliation snapshot before ledger commit, blocks
casework mutations while that scope is closing or hard-closed, and recovers a post-commit evidence
handoff from the frozen checkpoint rather than a later mutable queue. An ambiguous `Closing` freeze
survives dispose/process death. Recovery takes the cross-process fence, rotates lease ownership
without changing the frozen head, and rereads ledger authority: hard-closed seals/reuses the exact
checkpoint, confirmed non-hard-closed explicitly abandons the pre-commit freeze, and an unreadable
ledger leaves the freeze blocking for a later retry.
The same service also projects `DailyWork` items for due packages, blocked packages, approvals,
delivery failures, restatements, readiness warnings, and evidence gaps; browser and WPF Reporting
cockpits should use those items as the first decision queue instead of locally rescoring readiness.
Generic
run audit trails are exposed through `/api/fund-structure/reporting/runs/{runId}/audit` with the
same governed template access policy used by retained grid artifacts, so private or restricted run
actors, timestamps, notes, and report-writer dataset source evidence do not leak through audit
drilldowns.
The same payload also carries `AccessAudit`, an aggregate user/group/company access summary with
visible and hidden counts for templates, report packs, schedules, delivery attempts, and structured
exports plus generic denial reasons. Clients should render that service-owned proof when explaining
user-locked or restricted report visibility instead of probing hidden report identifiers.
When retained workflow records are present, the same payload exposes `SelectedFundProfileId` so
clients can post governed report-pack commands against an explicit fund context.
Those recent-run rows also include typed drilldown links and next-action references for evidence,
approval submission/review, publication, release review, restatement, and archival work so clients
can render clickable routes while preserving reference-only POST/action metadata.
When that retained fund context is available, `ReportPackRunReadService` also projects
`structuredExports` descriptors for regulatory trial-balance, warehouse ledger-fact, investment
portfolio-cut, Top-N/contribution analytics, and cross-fund consolidation outputs. Those descriptors
reuse the governed `/api/workstation/reporting/structured-exports/{exportId}` export route, carry
retained-path, schema, row, field, source-count, evidence, readiness, and version metadata, and stay
absent when no source-backed fund context can prove the downstream export target. The workstation
route returns the same Reporting-owned payload as JSON and can emit schema-ordered CSV or XLSX files
from retained report-pack runs, distributions, portfolio cuts, analytics rows, and consolidation
rows without requiring a separate Fund Operations workspace projection.
Fund-operations Reporting payloads now include portfolio reporting cuts derived from the same
shared cash/financing, strategy-run portfolio, account, and NAV attribution state used by
Accounting. `FundOperationsWorkspaceReadService` emits consolidated fund, strategy, and user-tag
rows with exposure, cash, P&L, shadow-NAV, variance, source-count, and version-stamp fields so
browser and WPF clients do not recalculate report cuts from separate portfolio APIs.
The read service also projects `livePortfolioViews` from those same cuts. Each row points to the
shared `/api/workstation/portfolio/summary` route, preserves source-backed freshness state, carries
liquidity text, and links single-run strategy cuts to `/api/portfolio/{runId}/cash-flows` for
cash-ladder evidence. Fresh source snapshots inside the server live freshness window are emitted as
`LiveLinked`; older retained snapshots remain `SourceBacked` until they cross the 24-hour stale
threshold. Rows fail closed as `Blocked` when no fund account or portfolio run source backs the
reporting view. Each row also includes `FreshnessPolicy` evidence with the evaluated-at timestamp,
source age, live/stale thresholds, classification booleans, and reason text so browser and desktop
clients can explain freshness decisions while keeping the classification owned by the shared read
service.
It also projects `pnlSlices` for daily, weekly, monthly, and yearly P&L from retained portfolio run
timestamps. Each row carries realized/unrealized/current/prior/change values, source counts,
readiness text, a shared `/api/workstation/reporting?pnlSlice=...` route, and deterministic version
stamps; windows with no current source run fail closed as blocked instead of displaying synthetic
period P&L.
It also projects `analyticsRows` for Top-N winner, Top-N laggard, and contribution reporting from
retained portfolio position P&L. Rows are grouped by security, strategy, and asset class, include
contribution percent plus heat-map intensity, and expose shared
`/api/workstation/reporting?analyticsId=...` routes; workspaces without position-level P&L emit a
blocked analytics row instead of synthetic winners or laggards.
`FundOperationsWorkspaceReadService` also projects `crossFundConsolidations` from all active fund
accounts plus all fund-scoped strategy-run portfolio summaries. It emits company-wide, fund-level,
and legal-entity rows with exposure, cash, P&L, shadow-NAV, source counts, readiness text, and
deterministic version stamps; when no source-backed account or run data exists, the company row
fails closed with blocked readiness instead of synthetic consolidation values.
The same read service also emits structured export descriptors for regulatory trial-balance,
warehouse ledger-fact, investment portfolio-cut, Top-N/contribution analytics, and cross-fund
consolidation outputs, and serves `/api/fund-structure/reporting/structured-exports/{exportId}`
from the same source-backed workspace projection. The JSON payload includes stable column metadata,
culture-invariant string row values, data-dictionary fields, validation checks, readiness warnings,
retained-path metadata, and deterministic version stamps so downstream regulatory, warehousing, and
investment-decision consumers can ingest governed data without browser-local export shaping. Export
descriptors also include a retained manifest path, deterministic SHA-256 integrity hash, integrity
summary, and row-lineage count so downstream consumers can bind JSON/CSV/XLSX downloads back to a
stable manifest without deriving checksums from browser state. The
endpoint also accepts `format=json`, `format=csv`, or `format=xlsx` for every structured export;
`format=xls` and `format=excel` are compatibility aliases that return the same canonical `.xlsx`
workbook and MIME type instead of legacy BIFF content. XLSX workbooks retain Metadata,
DataDictionary, Validation, and RowLineage worksheets beside the schema-ordered data sheet,
including request actor, company, report groups, generated-at audit metadata, stable row keys, and
schema-ordered SHA-256 row hashes. JSON, CSV, and XLSX responses also set
`X-Meridian-Export-*` headers so flat file downloads are user/timestamp stamped without changing
the row schema. This includes the
data-warehouse ledger-facts descriptor whose default retained format is JSON, so users and
downstream jobs can download schema-ordered row files directly.
`FundOperationsWorkspaceReadService` also exposes built-in report branding themes and fund-profile
context through the reporting summary, validates custom branding overrides with normalized theme ids
and hex colors, echoes the selected theme from report-pack previews, persists the selected theme on
generated report-pack snapshots and manifests, and applies the same theme to generated HTML, PDF
text, and the XLSX `Branding` worksheet. That keeps logos, colors, footer copy, disclaimers, and
firm identity attached to the retained package artifact instead of the browser view.
`ReportPackWorkflowService` can also retain that selected `ReportBrandingThemeDto` on the
publication manifest, so downstream delivery packages use publication-approved branding metadata
rather than accepting delivery-time restyling. Published report-pack delivery XLSX artifacts keep
the delivery metadata sheet and add a dedicated `Branding` worksheet with the approved firm identity,
palette, logo URI, footer, disclaimer, and built-in/custom flag so recipients can inspect the
styling metadata in the delivered workbook itself.
`FileReportPackDeliveryRecordStore` writes the delivery snapshot only after each content-addressed
artifact blob's directory sync succeeds, including when it reuses an existing blob. Evidence export
syncs the package and manifest strictly before moving the index, the publication boundary; on
failure no index exists and recovery removes the attempt.
`ReportPackRunReadService` derives `scheduleDeliveryPlans` from retained reporting schedules,
distribution policies, and delivery attempts so browser and desktop clients can show retained
target-mode intent without duplicating delivery-policy logic. The canonical release handoff maps
Email Link to the configured `http-relay` adapter and maps the retained local modes to
`secure-portal`; Evidence Vault and Internal Route labels do not advertise separate transport
adapters. The caller-specific transport capability catalog remains authoritative.
Delivery-package access links also include an `artifact-xls` compatibility link whenever a retained
XLSX workbook artifact exists; the route uses `format=xls` while returning the canonical XLSX bytes
and MIME type, keeping scheduled PDF/XLS/CSV packs source-owned without legacy BIFF generation.
`FundOperationsWorkspaceReadService` emits live portfolio reporting view readiness blockers for
blocked or stale source snapshots, so clients render the same fail-closed explanation when tick-linked
reporting cannot prove current source evidence. The live-view projection also emits market tick
timestamp, tick age, safe tick sequence, provider label, tick freshness summary, and a live-link flag
so browser and desktop reporting surfaces can distinguish true live-linked portfolio telemetry from
retained source-backed snapshots. It also emits the freshness policy evidence used to classify the
view, including source age and the live/stale threshold seconds. Browser auto-refresh should call
the shared portfolio refresh route and then render these emitted fields; freshness classification
remains owned by this service.
`ReportingSecureDistributionApplicationService` is the authoritative delivery boundary. Durable
PostgreSQL grant and delivery stores retain immutable package identity, recipient scope, transport,
idempotency key, retry/lease state, exact payload hashes, and append-only sent, delivered, failed,
and provider receipt evidence. Queueing and dispatch both re-verify the governed `Released` receipt
and every retained artifact's hash and size. Corrupt or mismatched state fails closed. The hosted
outbox worker performs retryable transport dispatch; no public worker-pump endpoint exists.
`ReportPackDeliveryService` and its file records remain only for tenant-filtered historical evidence
compatibility and are not an approval, release, recipient-access, or transport authority.
`ReportPackWorkflowActionRequestDto`, `ReportPackRestateRequestDto`,
`ReportPackPublishRequestDto`, `ReportPackDeliveryRequestDto`, and
`ReportPackDeliveryFailureRequestDto` carry reviewed-automation action origin metadata, and the
shared workflow/delivery services reject assistant or automation-origin approval, restatement,
archival, publication, stakeholder package creation, and delivery-failure recording before retained
outputs, changed report lines, or delivery attempts are written.
Legacy email-link and secure-portal package records may retain
`ReportPackDeliveryNotificationDto` evidence for historical inspection. New operator surfaces use
governed delivery jobs, append-only receipts, and non-secret access-grant projections. Grant expiry,
revocation, audience, artifact scope, maximum uses, tenant, and released-package identity are
enforced by the secure distribution service on exchange and download.
Generated package downloads rebuild CSV, XLSX, HTML, and PDF artifacts from that retained package
metadata, so recipients receive report-line provenance, publication evidence, selected branding, and
restatement lineage in the downloaded files instead of package identifiers only. Rebuilt bytes must
match each retained artifact's byte length and SHA-256 checksum; a compatibility snapshot whose
renderer inputs or checksum metadata drifted fails closed at download rather than serving different
bytes under the retained identity. CSV cells use the Storage-owned
spreadsheet-formula guard and quote semicolon-locale delimiters so metadata cannot become an
executable formula when a recipient opens the package. XLSX packages keep
the Branding worksheet, while HTML and PDF package renderers apply the selected theme colors plus
recipient-visible firm, logo, footer, and disclaimer text so styled client packets are not metadata-only.
The shared delivery
evidence packet carries recipient and entitlement scope, approval chain, request history,
publication manifest, report-line provenance, retained delivery evidence, branding-theme package
contents, and restatement lineage for the Version 0.18 operational proof layer.
Schedule delivery plan rows retain historical package evidence for compatibility, but they do not
authorize delivery. Active schedules must persist the complete canonical run parameters and exact
tenant/company authority. `ReportingScheduleService` and its hosted clock certify one deterministic
run, persist a `Succeeded` orchestration result and a `Draft` governed run, and leave human
validation, review, approval, and release untouched. After an independent release, a durable
idempotent handoff queues the configured distribution exactly once. Failed or blocked schedules
remain due for restart-safe retry, and one tenant's failure cannot prevent other due schedules from
running. Browser and WPF clients read server readiness, action availability, transport capability,
job receipts, and grant state instead of treating a generated artifact or schedule as released.
Those schedule records can also persist a selected `BrandingThemeId` or custom
`BrandingThemeOverride`; scheduled generated-run manifests and delivery packages carry that
normalized theme forward so recurring no-code report-writer deliveries preserve the same firm
identity, colors, footer, and disclaimer metadata as one-off branded report-pack generation.
Retained report-writer grid artifact downloads also read the manifest branding theme: PDF grid
artifacts use the selected firm name, primary color, logo reference, footer, and disclaimer, while
XLSX grid artifacts include a Branding worksheet with the normalized theme fields.
Generated scheduled-run manifests carry the approved template access policy resolved through the
governed catalog. The governance coordinator freezes that authority into the run access snapshot,
and secure distribution requires an exact match before queueing a delivery or issuing a grant.
`ReportPackRunReadService` carries the latest retained package entitlement back onto
`scheduleDeliveryPlans`, letting browser and desktop clients show the delivery audience lock beside
artifact integrity, retained download summary, access expiry, access/channel summary, notification proof, report-writer
dataset/grid evidence, branding, and access-link rows without opening the package manifest first.
Schedule run results return delivery attempts and warnings so operators can distinguish generated
reports from actually packaged email-link or portal deliveries.
`ReportingRunCommandService` also runs approved built-in templates on demand through the same orchestration and run-store seam,
returning `WorkstationReportingRunPayload` rows with ad-hoc trigger metadata, source-backed
report-writer dataset fallback, and review next actions. The fund-structure
endpoint group exposes those delivery and schedule commands, while `FundOperationsWorkspaceReadService`
also writes rendered HTML and PDF statement artifacts alongside JSON, CSV, XLSX, and provenance
outputs so frozen report packs include inspectable document-format evidence.
The same read model emits `reportPackDistributions` recipient records instead of static
report-pack target strings. Browser and WPF clients should show recipient, role, channel, owner,
state, due date, and pending summary from those records so operators can see who receives each
package and what distribution work is pending.
The shared
fund-operations workspace read service carries the active Operations Continuity accounting-record
summary on the governance lifecycle projection so Fund Ledger report-pack handoff can render the
same evidence categories, readiness count, and route hints as the browser continuity detail without
recomputing close evidence locally. The category rows include required evidence labels, so browser
and WPF clients render document, export, restatement, approval, ledger, reconciliation, normalized
activity, and source-record requirements from shared contracts. The same projection now carries
active Operations Continuity evidence packages and the cash, position, trade, income, MBS factor,
bank, and GL reconciliation lane summaries for Fund Ledger handoff, keeping WPF package and lane
rows source-backed by `IOperationsContinuityWorkflowService`. It also forwards active
Operations Continuity break cases, close-checklist tasks, and approval rows so browser and WPF
Financial Operations queues can show exception, close-support, and sign-off work from the same
shared lifecycle projection. The shared
fund-structure endpoints expose report-pack workflow creation,
validation, submission, approval, review rejection, publication, restatement, history, and archival
routes backed by shared contracts; review rejection is valid from `InReview`, records the reason,
actor/role metadata, and optional evidence links, and rejected packs must return through draft,
submission, and approval before publication. Restatement changed lines must carry evidence links before
the workflow can advance. Publication also rejects line provenance that omits the reported value or lacks a run,
source-session, ledger-entry, reconciliation-case, or reconciliation-run pointer, and each retained
line must carry ledger, provider-event, Security Master definition, reconciliation-outcome, and
approval references before publication. That keeps value-level report lineage enforceable in the
shared service instead of client code.
The same normalization assigns each retained line a Financial Record Explorer id and
`/api/workstation/financial-record-explorers/{explorerId}` href so browser and WPF clients can open
the source-backed ledger, portfolio, or Security & Instrument Explorer without deriving routes.
That retained report-line provenance also backs the Security Master Passport Workbench's
closed-period restatement path: `ReportPackRestatementCandidateResolver` implements the
application-layer `IRestatementCandidateResolver`, so when a governed reference-data edit publishes
into a locked accounting period it locates the published packs that consumed the edited security
(by retained `SecurityMasterId`/`SecurityDefinitionId` or a security-kind provenance source, scoped
to the impacted fund profile) and surfaces them as governed restatement candidates the operator
approves through `Restate(...)`. It is the registered default; `NullRestatementCandidateResolver`
remains the no-op fallback for hosts without a report-pack backend. Matching is precise — an
untieable published pack is left to the period-aware resolver's hard-closed default-deny
manual-locate path rather than surfaced as a false candidate — and candidates are deduplicated by
report across affected ledger books.
Generated governed report packs enrich line-level provenance with display labels,
source-system tags, related ledger and journal evidence IDs, line amounts, latest evidence
timestamps, and API routes back to run continuity, ledger trial-balance, reconciliation, and
Security Master search evidence so report consumers can drill into accounting support without
client-local route inference. The shared ledger amount provenance service exposes those retained
lineage pointers as a click-through drilldown for a report-pack ledger amount, combining the ledger
line, strategy/run evidence, Security Master pointer, reconciliation summary, durable case ids,
related case status/owner/sign-off posture, approval state, report usage, retained report-pack
artifacts, audit-pack readiness category evidence, export evidence, and restatement lineage. The
drilldown requires an authenticated tenant/company scope and only joins reconciliation casework from
that exact scope; unscoped callers or deployments without the authoritative casework store return no
drilldown instead of claiming that scoped casework is clear. When a retained report
line carries a retained Security Master id, the drilldown uses that id to pull in open Security
Master exception cases for the same instrument. When a retained report line does not carry a direct
provider-event pointer, related provider-ledger cases can contribute provider-event evidence from
their upstream provider sync cursor and route metadata. Corporate-action and factor casework also
contributes structured provider event id/type, required feed, provider evidence source, and Security
Master id metadata to the drilldown. Provider-ledger
corporate-action/factor casework now also retains ledger-effect metadata, so the drilldown surfaces
the valuation or journal-support kind, principal/income amount, and journal
preview line count so report-line users can see how provider factor, amortization schedule, or cash
activity supports the ledger amount. Comma-separated required provider feeds, such as amortization
and factor schedules on the same provider event, are preserved as one structured evidence value
instead of being truncated at the first feed. Warnings remain only when neither retained lineage nor durable
casework can identify provider evidence for the amount. Ledger amount provenance also projects retained strategy/run
lineage into structured run links, including run id, display label, route, source system, capture
time, and whether the run pointer was captured at the selected line scope. Browser and WPF
drilldowns can therefore show the strategy/run origin directly instead of parsing generic evidence
rows.
Evidence packet validation also owns the shared SLA/freshness policy and Meridian Assurance Score
calculation for provider validation, replay, reconciliation, approval, and reporting evidence so
client surfaces consume the same readiness posture instead of recalculating it locally.
The workflow-summary endpoint also projects a cross-workflow Meridian Assurance Score from the
shared workspace postures, giving browser and WPF shells the same readiness indicator for Trading,
Portfolio, Accounting, Reporting, Strategy, Data, and Settings instead of client-local scoring.
When the active summary request carries an explicit `fundAccountId` query value, the Accounting
workspace also projects Operations Continuity financial-operations state from
`IOperationsContinuityWorkflowService`; legacy callers can still supply the account identifier in
`fundProfileId` until their shell context is upgraded. Receive-activity start, reconciliation
exceptions, approval history, close readiness, and retained evidence package posture remain
server-derived.
Shared workstation fallback payloads keep retained `Research*` and `Governance*` contract names for
route and DTO compatibility, but visible session roles, strategy summaries, reconciliation
sign-off roles, and calibration summaries use canonical Strategy and Accounting wording.
Trading fallback guardrails and strategy promotion fallbacks also use Accounting wording so shared
bootstrap payloads do not expose legacy governance-lane copy while route aliases remain intact.
Workstation root endpoints are mapped from `UiApiRoutes` canonical constants for Strategy, Data,
Accounting, Reporting, Trading, and Portfolio, with Research, Data Operations, and Governance
routes retained as compatibility aliases that return the same shared payloads.
DK1 trust-gate readiness also normalizes retained owner labels from older automation packets, so
`Research`, `Data Operations`, and `Governance` become Strategy, Data, and Accounting before the
shared readiness payload reaches browser or WPF shells.
Run review packets also keep compatibility target tags such as `FundReconciliation` and
`SecurityMaster`, while their visible work-item workspace labels route reconciliation and coverage
attention through Accounting. Report-pack readiness and evidence warnings use neutral report-pack
wording instead of exposing the retained Governance repository type name to operators; repository
validation errors and Evidence Workbench node source labels follow the same wording while retaining
the contract-owned type names.
Trading readiness now projects broker execution reconciliation when the active execution gateway is
broker backed: `TradingOperatorReadinessService` compares broker open orders with the OMS ledger,
emits the shared broker execution reconciliation gate, and raises a Trading work item before live
operators rely on divergent broker/order-manager evidence.
The file-backed Evidence Vault now stores more than manifest retention: retained local artifact
refs with file paths are copied into a vault bundle with content hash, size, source route, and
canonical subject metadata, while route-only artifacts stay as manifest references. Copied vault
artifacts also preserve optional capture channel/source details, typed channel kind for upload,
email, SFTP, API, portal-download, local-file, and imported-file adapter seams, first-class document metadata, immutable source-record receipts, and
extracted fields with confidence, reviewer state, expected value, validation status, and linked
record identity so retained document evidence can prove how upload/email/API/portal/SFTP intake was
reviewed against expected records. `/api/workstation/evidence/vault/intake` is the shared API
intake route for that same vault model: it accepts bounded base64 document payloads, validates
optional SHA-256 expectations, stores the artifact under `_vault`, writes a searchable manifest and
vault identity, and returns the retained artifact hash, capture metadata, document classification,
source channel, typed channel kind, actor, tenant/scope, immutable source record, object links, extraction status, reviewer state, audit trail,
extraction fields, support-only authority flags, and manifest route.
The workstation intake boundary derives actor, tenant, and company from the authenticated session,
derives extraction posture from the registered extractor, and always starts with server-owned
unreviewed or review-required state. It rejects `LocalFile` and `ImportedFileReference` source kinds
so a browser request cannot make the host read an arbitrary server-local path; trusted internal
statement projections continue to call the store directly. Accepted
`/api/workstation/evidence/vault/{vaultId}/documents/{documentId}/review` requests fail closed unless
they carry at least one human-confirmed field row, and the store replaces caller-supplied reviewer,
confirmation actor, and confirmation time with the authenticated actor and server time. An operator
review can therefore support accounting-grade evidence without granting approval, posting,
certification, or release authority.
`/api/workstation/evidence/vault/documents` is the read-only document queue over the same vault
identity index. It filters by document classification, extraction status, reviewer state, subject,
tenant/scope, typed channel kind, and linked period/portfolio/account/instrument/journal/reconciliation/report/close
objects, returning the retained document plus vault id, manifest route, storage kind, and open
support-request count for browser and WPF surfaces. Retained document snapshots include extracted
field rows so review surfaces can display and confirm the same field-level evidence that the vault
manifest freezes.
Document listing verifies the scoped retained manifest and the copied artifact's path, size, and
SHA-256 before returning a row. A stale `_vault` index therefore cannot advertise a missing or
corrupted document or certify a broken Evidence Workbench deep link.
Vault identities now persist explicit tenant and company scope. Manifest download, linkage search,
request-list, document, review, and `evidence-vault` packet/graph reads require an exact authenticated
identity-scope match. Identities retained before these fields existed intentionally fail closed and
are not visible after upgrade. Recovery is to re-export the source packet or re-ingest the original
artifact through an authenticated tenant/company session; operators must not edit `_vault` index or
manifest JSON in place because doing so breaks retained hashes and evidence integrity.
The vault write boundary rejects every retained artifact reference, copied or
route-only, that omits canonical subject linkage, lacks an addressable path/route, or uses
unsupported subject kinds, so retained statement/report/approval/screenshot artifacts cannot become
orphan evidence. This keeps packet/report/statement/screenshot/approval evidence retention
server-owned instead of client-local.
Manifest export also freezes grouped request lists and the underlying support request rows from
packet completeness: missing and stale evidence, blocking work items, and unresolved validation
issues are written into both the retained manifest and `_vault` identity index with target kind,
target id, typed close/audit/tax/report-package/operational-event family, highest severity,
evidence kinds, and blocked outputs. This gives close, audit, tax, report-package, and operator
review workflows a durable request-list surface without rebuilding it
in browser or WPF clients. The same write path now also materializes
`EvidenceVaultIdentityDto.ManifestSnapshot`, a public package-level snapshot with package kind/id,
typed package family for close binders, audit packets, report support packages, tax support packages,
and event support packages, content hash, retained document snapshots, support request snapshots,
and linked operational objects. `/api/workstation/evidence/vault/request-lists` lists those frozen request-list groups
from retained vault identities with request-list, target, status, subject, and limit filters,
returning vault/manifest metadata beside the matching support request rows.
Retained vault bundles are also first-class Evidence Workbench subjects through the
`evidence-vault` subject kind: the shared contributor projects the retained manifest and each
copied artifact into the same packet graph, preserving hashes, source routes, and canonical subject
linkage for browser/WPF parity while returning no vault content outside the exact authenticated
tenant/company scope.
Strategy-run subject enumeration and resolution apply the same boundary centrally before any
evidence contributor runs. The subjects, packet, and graph routes require an authenticated tenant
and company, pass that exact scope into `StrategyRunReadService`, omit foreign or partially scoped
runs from discovery, and return not found for their packet or graph. The strategy-run contributor
also preserves this boundary as defense in depth. Legacy strategy runs that declare neither
`workstationTenantId` nor `workstationCompanyId` remain readable for compatibility.
Production statement-reconciliation composition does not route statement authority through the
file-backed Evidence Workbench store. `ReportingStatementImportEvidenceRetainer` copies the
Statement Import service's retained source into the durable, exact-scope Reporting statement
authority, verifies any identity before reuse, and migrates a legacy identity only from the retained
source bytes. It also projects that authority-verified source into the shared Evidence Workbench as
a tenant/company-scoped `Statement` document with its source record and hash, reviewer state, intake
audit event, extracted record/break fields, and statement-run, fund-account, period, import-source,
and reconciliation-case links. Breaks keep the projection in `NeedsReview`, and the returned
workbench projection is recoverable from hash-verified durable authority bytes when its former local
retained-source path is no longer present. Recovery also treats an orphaned index with a missing or
hash-mismatched manifest/artifact as projection loss and rebuilds from the Reporting authority
bytes. The returned
workbench deep link is the canonical
`/reporting/evidence?subjectKind=statement-run&subjectId=<run>&documentClassification=Statement`
route rather than the statement-workflow status API. The existing
`StatementReconciliationReportWorkflowService` then hydrates a
service-owned exact cache under the authority lease and checkpoints document mappings with
`workflow.json` last. Missing or non-durable production statement authority omits this workflow
registration so its optional endpoints return `503`; local/development constructors retain their
file compatibility behavior.

The Data workstation exposes shared operational surfaces at
`/api/workstation/data/ingestion-operations` and
`/api/workstation/data/storage-assurance`. `IngestionOperationsService` projects the durable
`IngestionJobService` state/checkpoint/retry model and retains every operator transition as a
canonical Evidence Vault `run`. `StorageAssuranceService` aggregates storage health, quality,
canonicalization, capacity, tiers, and alerts. Its mutation boundary is preview-first: cleanup is
limited to temporary/partial files, every candidate is root-confined and fingerprinted, execute
revalidates the preview and typed confirmation, and tier migration is copy-only with checksum
verification. Endpoint permission checks happen before service execution.
The shared Audit Trail Explorer service projects retained execution, promotion, order, control, and
Operations Continuity close/reconciliation/approval timeline records into contract-owned timeline rows and exposes `/api/execution/audit/search` with
server-side text, run, actor, symbol, action, outcome, correlation, normalized object, related
object, time-window, and limit filters. Timeline ordering is deterministic by occurrence time and
audit id, and text search includes related-object ids, evidence routes, source ledger, hash, and
ledger-status fields so close, reconciliation, approval, promotion, and control evidence can be
found through the same endpoint. Manual override audit rows resolve to operator-action objects keyed
by `overrideId`, while circuit breaker rows resolve to execution-control objects with direct control
routes, so operations review can distinguish who staged a live override from who opened or closed a
trading halt. Execution audit rows publish WAL-backed event hashes, and Operations Continuity rows
publish their retained previous/current hash chain, giving the shared audit explorer a v0.18
operator action ledger posture without moving write ownership into UI clients.
Use that shared service for browser and WPF audit search rather than client-local timeline
normalization.
The Security Master workstation workbench also exposes a shared Instrument Passport at
`/api/workstation/security-master/securities/{securityId}/passport`. The passport reuses the
server-owned trust snapshot to combine identity, provider mappings, lifecycle events, corporate
actions, pricing/trading-parameter readiness, downstream usage, and trust posture for browser and
WPF clients. Each provider mapping also carries a confidence row with source, freshness, confidence
score, related identifier-conflict IDs, conflict summaries, and override history so clients can show
provider-to-Security-Master trust without rebuilding mapping logic locally. The passport also
composes the Security Master operations workbench with identity confidence, provider evidence,
terms, readiness, and handoff panels, keeping valuation-ready, ledger-ready, reconciliation-ready,
close-ready, and report-ready posture server-owned for browser and WPF clients.
Scoped run-snapshot open lots use retained component cost basis for unrealized P&L in both
directions, including legacy short lots whose direction is recovered from the account position.
Their displayed entry price does not replace the retained basis when the two differ.
Security Master trust and conflict summaries use downstream Data, Accounting, and Reporting
workflow labels so browser and WPF clients do not surface retained Governance-era wording for
operator-facing review.
The trust snapshot additionally carries `corporateActionDescriptors`: a canonical-taxonomy
projection of each effective corporate action (catalog display name, ISO 15022 CAEV alignment,
lifecycle state resolved at the snapshot's as-of time via the contract-owned effective-state
projector, cancellation flag, and the supersede-chain timeline with amendment markers), keyed by
`corpActId` back to the raw `corporateActions` rows. Clients should render event-type chips and
lifecycle timelines from those descriptors instead of re-deriving taxonomy or amendment chains
from raw event rows.
The shared Security Master endpoints also expose the ReferenceData-owned approved starter custom
asset profile catalog at `/api/security-master/asset-profiles` and allow `/api/security-master/search`
requests to filter profile-backed securities by custom profile id, pinned profile version, profile
field key, or profile field value without requiring a text query. Browser and WPF clients should
use those contract-owned filters instead of parsing profile-backed asset-specific JSON locally.
Certificate-of-deposit reference endpoints also consume the ReferenceData-owned
`ICertificateOfDepositReferenceService` rather than an Application-owned reference lookup.
Commodity reference endpoints follow the same pattern through ReferenceData-owned
`ICommodityReferenceService`.
The same endpoint group now exposes governed profile lineage plus admin-only draft, approve, and
rollback actions under `/api/security-master/asset-profiles/*`. These routes require
`AdminMaintenance` and server-resolved actor metadata, returning audit events with rationale,
correlation id, profile version, status, and approval reference so clients do not maintain local
profile governance state.
Portfolio multi-asset coverage is exposed through the shared workstation route
`/api/workstation/portfolio/multi-asset-coverage` and the `IMultiAssetCoverageReadService`
projection. It joins Security Master validation/profile posture, required provider evidence,
ledger classification, reconciliation evidence categories, and close-readiness blockers into a
single read model for browser and WPF clients. Coverage rows include contract-owned drill-through
targets for Security Master passport/profile, provider evidence, reconciliation break/case, ledger
mapping/evidence, Asset Operations detail, and close readiness so clients can navigate without
maintaining local routing rules. `/api/workstation/assets/{securityId}/operations` returns the
shared Security Master-keyed operations detail for loans, bonds, and later asset classes instead of
surface-specific read models. Evidence that names no resolved security is classified by
`MultiAssetEvidenceClassRouter` (remediation slice 8): exact-token routes over the produced
candidate-type and ledger-effect vocabulary, unresolved outside it, replacing the substring
inference that read any "factor"-containing shape as `Bond`. The workstation sub-type
(`SecurityMasterSecurityReferenceLookup.DeriveSubType`, shared with `WorkstationEndpoints`) reads
the F# asset-class registry for every catalog class, keeping three pinned legacy spellings
("Bond", "Deposit", "MoneyMarket") and declaring Equity sub-type-ambiguous;
`WorkstationSecuritySubTypeCoverageTests` pins the full table. Missing retained provider inputs remain review-required or blocked rows; clients must not
mark asset classes ready with UI-local checks. The shared read model treats private-credit
commitments, unfunded commitments, paydowns, covenant notices, and obligation schedules as
`DirectLoan` provider evidence. Structured credit, private fund interests, private company equity,
real estate holdings, and commitment/guarantee exposures render as first-class coverage rows with
class-specific target types for trustee/servicer reports, factor schedules, collateral tapes,
administrator or GP statements, capital calls, distributions, NAV statements, capital-account
schedules, cap tables, share-class documents, valuation memos or 409A support, transaction/exit
evidence, property-manager statements, rent rolls, lease schedules, appraisals, debt-service and
SPV evidence, commitment or guarantee agreements, draw/usage notices, fee/accrual schedules,
collateral/covenant evidence, and release/expiry evidence. Governed `CustomAsset` rows remain the
profile-backed compatibility fallback and still require retained servicer/trustee, warehouse tape,
NAV, capital-call, distribution, obligation-schedule, and valuation evidence before the provider
and close-readiness targets can move to ready.
Provider-ledger reconciliation is shared service/API behavior: it reads the latest brokerage sync
projection, compares it with the internal fund-account balance snapshot, validates Security Master
coverage, and retains the latest detail under workstation data for browser and WPF clients to
consume later without adding client-specific reconciliation logic. Break records preserve stable
keys, owner assignment, tolerance, first/last-observed aging, and sign-off state from the previous
latest detail so repeated provider-ledger variances can be controlled as accounting casework. When
the shared reconciliation break queue is registered, those provider-ledger breaks are also seeded as
durable queue cases with route metadata, provider sync cursors, tolerance bands, required sign-off
role, structured "Explain the Break" summaries, and audit entries so controller workflows can
govern them with the same case lifecycle used by strategy and shadow-book breaks. The explanation
contract carries source systems, probable cause, ledger impact, suggested next action, and evidence
links for browser and WPF clients instead of leaving each client to reconstruct break narratives.
Provider-ledger Security Master identity gaps and stale resolved provider mappings are routed as
Security Master steward casework, with identity- or stale-mapping-specific routes, tolerance
profiles, team ownership, and sign-off roles instead of generic fund-accounting ownership.
Reconciliation details also emit provider-to-Security-Master confidence passports for every
provider position, preserving the resolution path, confidence score, validation issue codes, and
identifier-conflict evidence alongside the persisted accounting detail. Stale provider evidence now
caps passport confidence and adds a `PROVIDER_EVIDENCE_STALE` validation issue so controller review
can distinguish a resolved but stale provider mapping from a fresh resolved mapping. Amortization
schedule events are retained as distinct Security Master schedule feeds with principal/factor
metadata so fixed-income and structured-product close readiness can prove amortization support
without flattening it into generic factor evidence. When the shared
break queue is registered, those stale resolved mappings seed governed Security Master cases with
provider sync cursors and steward sign-off metadata. When the
Security Master operator override store is registered, the passport also carries the latest override
audit-history entries for the resolved instrument so controller review can see provider mapping
confidence and governed override context in the same retained reconciliation record.
The Security Master instrument passport reference-data workbench also consumes registered
pricing, cash-flow, vendor-entitlement, and data-quality reference-data services. Shared clients receive
sections for pricing hierarchy and stale fallback, cash-flow source governance, direct-client vendor
contract evidence, retained quality-rule results, and independent review of manual creation,
remapping, override, or critical-attribute changes instead of reconstructing those controls locally.
When the Security Master conflict service is registered, resolved provider passports also include
open identifier conflicts for the resolved instrument, add `SM_IDENTIFIER_CONFLICT`, and cap mapping
confidence so controller review can distinguish clean resolution from unresolved provider identity
contention.
The same retained detail now includes a shadow-book comparison section for controller review. It
compares internal ledger cash, position market value, total equity, income/accrual amounts, and
unrealized P&L against provider balances, positions, and activity when both sides are available.
Realized P&L is also compared when the provider activity feed retains explicit realized P&L on
fills; the service does not infer realized P&L from fill notional. When retained custodian
position lines exist for the internal snapshot date, the same comparison adds per-symbol quantity
and market-value rows against provider positions so statement-level position breaks are visible
inside the retained provider-ledger detail. When retained bank statement lines exist for the
snapshot date, the detail also compares bank closing cash against internal ledger cash and compares
bank income cash flow against provider dividend/interest activity. Pending settlement remains an
explicit unavailable dimension until both the internal shadow book and provider projection retain
that amount. Non-primary shadow-book variances are promoted into reconciliation break records with
the same owner, tolerance, aging, sign-off, explanation, and optional durable casework metadata as
primary provider-ledger checks, while account cash, aggregate securities value, and total equity
continue to use their existing top-level break records to avoid duplicate controller tasks.
Provider-ledger details also include corporate-action and factor-schedule readiness. That section
uses provider capability routing, provider positions, provider income/principal cash activity, and
Security Master passport resolution to show whether split, dividend, coupon, amortization, paydown,
or factor evidence is ready for accounting support. Required balance, position, reconciliation,
corporate-action, and factor-schedule provider capabilities are checked at run time; fixed-income
and structured positions now degrade on the dedicated factor-schedule route instead of relying on
the generic corporate-action route. The brokerage sync projection can now retain explicit provider
corporate-action and factor events, so the persisted reconciliation detail distinguishes direct
provider event evidence from candidates inferred from positions or cash activity. The persisted
detail also retains provider evidence candidates for equity corporate-action exposure,
fixed-income factor/coupon schedules, provider corporate-action/factor/loan-schedule events,
dividend/interest cash activity, and principal/paydown cash activity, including provider event ids,
required feeds, Security Master attribution, amount/quantity context, and candidate status for controller handoff.
The retained readiness payload also projects ledger-effect rows: provider factor events become
factor-history valuation inputs, provider loan-schedule events become loan-schedule valuation
inputs, attributed dividend and interest cash activity carries cash/income journal-preview lines,
and principal/paydown cash activity carries cash/principal journal-preview lines for downstream
ledger review. The same payload now includes Security Master schedule feed rows that identify the
target feed kind, required provider feed, provider event, factor/cash amounts, Security Master
attribution, and whether the row can update Security Master schedule history and support ledger
valuation. When the shared break queue is registered, degraded or blocked
corporate-action and factor candidates are seeded as durable Security Master steward casework with
route, upstream cursor, required-feed, ledger-effect, amount, journal-preview count, and sign-off
metadata.
Security Master exception casework also routes open identifier conflicts and pending operator
overrides into the same durable break queue when that repository is available. The queued cases
carry Security Master routes, provider/conflict or override cursors, steward sign-off roles,
explainability summaries, and audit history so unresolved symbols, conflicting identifiers, stale
mapping reviews, and override requests can follow the governed reconciliation-case lifecycle.
Fund-account close readiness now links the latest provider-ledger Security Master passports back to
open Security Master queue items for the same held securities, so pending identifier-conflict or
operator-override cases can block the account close even when the case itself is not fund-account
scoped. Its endpoint, provider-latest lookup, and queue reads use the authenticated tenant/company
scope end to end. Unscoped callers and deployments without the authoritative casework store receive
a blocked posture with no latest-run claim rather than an authoritative ready-to-close response.
Evidence Workflow Fabric now exposes those open identifier conflicts as a first-class
`security-master-conflict` evidence subject. The packet contributor reads the shared conflict
service, links open conflicts to their durable case ids, and keeps route-only Security Master
artifacts in the manifest so browser and WPF clients can review conflict evidence without owning a
separate case model.
Evidence Workflow Fabric also exposes operations close approvals as the canonical `approval`
subject. The packet contributor reads `IOperationsContinuityWorkflowService`, resolves `current` to
the latest close workflow, and projects approval state, retained approval audit events, close
checklist control posture, report-pack readiness, accounting-record evidence categories, and
route-only approval/rejection links so browser and WPF clients do not duplicate close sign-off or
v0.15 audit-record evidence logic.
Accounting records are also first-class Evidence Workflow Fabric subjects under
`accounting-record`, mapped to the shared `accounting-records-evidence-review` workflow, so
operators and evidence-vault exports can address retained audit records directly instead of only
through an approval packet. The standard evidence endpoints serve packet, graph, validation, and
manifest export requests for `accounting-record/{workflowId}`, preserving the same vault identity
and retention path semantics as report-pack evidence. Vault search can rediscover retained
accounting-record manifests by their canonical `accounting-record/{workflowId}` subject even when
callers did not provide extra linkage metadata during export because manifest export defaults the
linkage `evidenceSubject` to the packet subject and stamps `accountingRecordId` for accounting
record packets.
The evidence packet validator applies assurance freshness policies to both the accounting-record
root and category nodes, so stale source-record, reconciliation, ledger, approval, document, export,
or restatement evidence lowers shared assurance before close approval or publication.
Report-pack delivery attempts are first-class Evidence Workflow Fabric subjects under
`report-pack-delivery`. The resolver lists and resolves attempts from `ReportPackDeliveryService`
or the persisted delivery record store, and the contributor projects recipient, package, artifact,
delivery-packet, publication manifest, line provenance, approval chain, branding theme, restatement
lineage, reporting-run source, and audit-history nodes into the same packet, graph, validation,
vault lookup, and manifest-export endpoints used by the browser and WPF surfaces.
Direct Evidence Vault intake now also promotes non-ready extraction fields into the same frozen
support-request and request-list index used by manifest export. Uploaded documents and
local/imported file references retain copied file bytes, capture metadata, source path or route
reference, document classification, typed channel kind, immutable source-record receipt, object links, reviewer state, field review posture, support
requests, and close/audit/tax/report-package/event request-list grouping in the vault identity, so
operators can follow up without interpreting raw intake manifests. Extraction is routed through
`IEvidenceDocumentExtractor`; the default `ManualEvidenceDocumentExtractor` normalizes
operator-supplied deterministic metadata and fixture/demo/sample intake metadata, leaving OCR or LLM
output behind the same contract for a later implementation.
Document-list reads treat the integrity-checked identity embedded in the retained manifest as the
semantic authority and use the separate vault index only as its stable locator. This preserves a
completed review when a process stops between the manifest and index writes, while unhashed
manifest changes and mismatched document, artifact, or manifest-snapshot semantics fail closed.
Document discovery reads only a hard-capped locator window: at least 64 index files, scaled by the
requested result count, and never more than 512 per request. Indexes provide only authenticated
scope and manifest location; every document filter and priority rank is applied after the retained
manifest is integrity-checked. Artifact verification then applies an absolute 256 MiB hash budget
per request. A page can therefore contain fewer than `MaxResults` when the locator window is
exhausted, corrupt candidates are skipped, or the byte budget is exhausted; callers should not
interpret an underfilled page as proof that no later vault documents exist.
Email, SFTP, API, and portal-download source kinds are adapter seams in v1: callers must supply
the bytes to retain while the vault records the typed source, URI/path, channel kind, source record,
and hash for the later adapter implementation to replace.
Statement reconciliation mutation endpoints trust the authenticated workstation session actor for
statement-run intake and reconcile commands. Client-supplied `ImportedBy` or reconcile actor values
are treated as untrusted payload hints and are replaced at the shared endpoint boundary before the
reconciliation API service persists durable cases, comments, attachments, SLA metadata, and audit
events.
Statement connector commit endpoints pass the Financial Operations commit result through the
configured `IStatementImportEvidenceRetainer`. Local composition uses
`StatementImportEvidenceBridge`; production uses `ReportingStatementImportEvidenceRetainer` so the
durable statement authority and the queryable Evidence Workbench projection move together. Both
retain the raw imported-file reference in Evidence Vault, link the vault document to the statement
run and returned reconciliation cases, and preserve the structured case links in the response so
workstation clients can open proof and casework from the same operator handoff without depending on
legacy parallel case-route arrays.
The shared workstation service graph registers that reconciliation API adapter over the Financial
Operations statement-run workflow, so browser, host-served workstation, and desktop composition can
resolve the same source-backed statement-run list, detail, break, case, and queue-status
projections without a host-specific adapter override.

Fund-structure endpoints expose `/api/fund-structure/ledger-mapping-view` as the shared accounting
control surface for account ledger mappings. The endpoint returns server-derived assignment source,
unmapped-account issue codes, and recommended action so browser and WPF surfaces do not invent
client-local mapping or posting readiness rules. Ledger group assignment validation and reference
normalization use the Entities-owned `LedgerGroupingRules` policy rather than endpoint-local rules.
Ledger mapping assignment mutations require an authenticated operator with `ManageDirectLending` or
`AdminMaintenance`, and audit attribution must come from the resolved session actor rather than
client-supplied request fields.
Fund-structure graph, advisory, fund-operating, accounting, ledger-mapping, and cash-flow read
routes also resolve the authenticated session before returning scoped structure data. Non-admin
callers must provide an explicit organization, business, client, fund, sleeve, vehicle,
investment-portfolio, legal-entity, or account scope that grants `ManageFundStructure`; unscoped
structure reads are reserved for `AdminMaintenance` so shared browser and WPF clients cannot
enumerate fund-structure records across tenant or scoped-access boundaries.
Auth endpoints expose `/api/auth/role-profiles` as the governed write path for custom authority
profiles. The Identity-owned file-backed role-profile store persists profile grants under the
storage root, merges custom profiles into `/api/auth/roles`, and feeds `UserProfileRegistry` so
configured `roleProfileName` accounts use the stored permissions after login. Auth account payloads
also pass through the Identity-owned company id attached to user profiles so Reporting access
policies can evaluate company principals from session state. Keep this module as the
endpoint/read-model adapter; do not reintroduce session, profile, role-profile, or company
persistence state here. Scoped access grant and revoke endpoints preserve explicit action-origin
metadata and return bad-request responses for assistant or automation-origin authority changes
before the Identity service writes a new assignment, revokes an assignment, or advances an
assignment version. Role-profile, account and scoped-access writes record the session actor; a
permission snapshot without a resolvable actor is refused with 401 rather than recorded under the
body's `RequestedBy`.

Secure Reporting distribution is server-owned under
`/api/fund-structure/reporting/distribution`. The capability catalog separates configured transport
readiness from caller authorization, and queue, delivery-history, grant discovery/revocation, and
artifact reads re-check the governed run's exact tenant, company, and immutable access-policy
snapshot. `secure-portal` publishes an authenticated route into the browser run detail; the
optional HTTP relay is registered only when its endpoint, bearer credential, external recipient
base URI, receipt-verification HMAC key, delivery-grant derivation HMAC key, and exact
tenant/company/principal/transport recipient-directory bindings are configured. A submitted
destination is only an assertion and must equal the server-resolved binding. Delivery work is drained by a hosted
durable-outbox worker—there is no public process-due endpoint. Recipient grants put their opaque
secret only in a URL fragment, clear it before network activity, exchange it in a POST body, and
return exact integrity-verified bytes through an audited vault read.
Operations Continuity endpoints expose
`/api/workstation/operations/continuity/approval-policy-matrix` as the shared configuration read
model for approval governance. The endpoint is read-permission protected and returns the
server-owned approval actions, required permissions, reviewer independence, report-pack, checklist,
and audit-event metadata used by Settings, browser, and WPF surfaces. The policy service itself is
owned by `src/Meridian.FinancialOperations`; this module only adapts it to workstation HTTP routes.
`/api/workstation/operations/continuity/approval-policy-rules` is the admin-protected governed
write path for approval-policy rule edits. It trusts the authenticated session actor over the
browser payload, validates required approval counts and route shape, persists overrides through
the application service, and returns the updated matrix plus audit event, rationale, and
correlation evidence.
`/api/workstation/operations/continuity/close-calendar` exposes the account-close calendar read
model with optional fund-account and period filters. It returns server-derived next due task,
owner, readiness score, component breakdown, provider-freshness blocker, next-action,
approval-count, and workflow route metadata so close calendars stay aligned with Operations
Continuity rather than client-local date calculations. The calendar service itself is owned by
`src/Meridian.FinancialOperations`; this module only adapts it to workstation HTTP routes.
`/api/workstation/operations/private-capital-close-cockpit` exposes the v0.18 private-capital close
cockpit read model by adapting the Financial Operations-owned `IPrivateCapitalCloseCockpitService`.
That service composes Operations Continuity workflow detail with the shared private-capital activity
projection so fund/book/period/entity close lanes for data receipt, reconciliation, journals,
capital accounts, partner capital account tie-outs, expense/fee/allocation review,
management-company operating records, NAV support, valuation evidence, reporting, delivery,
close-package, and period-lock evidence remain server-owned for browser and WPF consumers. The
endpoint maps query scope and serialization only; readiness rules, approval-history projection,
partner tie-out blocking, expense/fee/allocation and management-company evidence failure posture,
NAV support package rows, administrator-versus-Meridian shadow NAV tie-out status, and retained
evidence posture live in
`src/Meridian.FinancialOperations`.
`/api/workstation/operations/continuity/close-calendar-items` is the admin-protected governed
write path for calendar owner and due-date configuration. It validates the target workflow and
checklist task, trusts the authenticated session actor, persists the override through the
Financial Operations calendar service, and returns the updated calendar item plus audit event and
correlation evidence.
`/api/workstation/operations/continuity/{workflowId}/close-readiness` exposes the same
controller-facing readiness score used by workflow detail and close calendar payloads. It keeps
provider freshness, Security Master completeness, ledger posting, reconciliation-break,
report-pack, and approval blockers server-owned so browser and WPF clients do not recalculate close
status.
`/api/workstation/operations/continuity/{workflowId}/reconciliation/breaks/{breakId}/assign`
is the shared assignment/escalation adapter for Operations Continuity break cases. It trusts the
authenticated workstation actor, forwards owner, due date, escalation metadata, rationale, and
evidence to Financial Operations, and leaves source-owned validation and audit writes in the
workflow service.
`/api/ledger/periods/{periodId}/trial-balance`,
`/api/ledger/periods/{periodId}/trial-balance-report`, and
`/api/ledger/periods/{periodId}/pnl-summary` expose closed-period ledger reports from the shared
ledger book service. They keep trial balance, signed period-locked report totals, revenue,
expense, realized net income, accrual-basis adjustment impact, prior-period variance,
open-break count, and signoff posture server-derived for browser and WPF accounting surfaces.
The close command preserves the authenticated workstation actor and explicit action-origin
metadata; assistant or automation-origin requests are rejected by the shared ledger service before a
period-lock state, close event, or operator inbox sign-off item is written.
`/api/ledger/reports/trial-balance` and `/api/ledger/reports/pnl-summary` aggregate those
closed-period summaries across a selected book, fund, node, accounting basis, and date range for
regulatory, investor, and internal reporting surfaces. The cross-period report routes also accept
line-dimension filters such as `entityId`, `costCenterId`, `instrumentId`, and `externalGl.<name>`
so browser and WPF reporting surfaces can request fund/entity/cost-center/external-GL scoped
ledger slices without recomputing dimensional accounting totals locally. Fund and book dimensions
also accept the canonical aliases used by workstation drilldowns, including `fundId`,
`fundProfileId`, `dimensionFundId`, `bookId`, `dimensionBookId`, and `ledgerBookDimensionId`, while
the remaining ledger dimensions accept matching `dimension*` aliases such as `dimensionEntityId`,
`dimensionSleeveId`, `dimensionStrategyId`, `dimensionInvestorId`,
`dimensionCapitalAccountId`, `dimensionInstrumentId`, `dimensionTaxLotId`,
`dimensionCostCenterId`, `dimensionCounterpartyId`, `dimensionOrganizationId`,
`dimensionPortfolioId`, `dimensionAccountId`, `dimensionCustomerId`, `dimensionVendorId`, and
`dimensionProjectId`. The selected report
`ledgerBookId` remains the Meridian ledger-book scope. They also fail closed
when a retained closed-period summary is scoped to a different ledger book than the period metadata,
preventing stale summary drift from leaking another book's totals into a selected-book report.
Period and aggregate journal-entry routes use the shared ledger journal query seam for ledger-book
and line-dimension predicates before projecting DTOs, so browser and WPF drilldowns do not need to
load broad journals and reinterpret dimension scope locally.
Manual journal entry workbench routes under `/api/ledger/journal-entry-workbench*` persist draft
and submitted approval records under the resolved workstation data root. The shared service
validates GL account, balance, currency, Security Master, typed evidence attachments, private-capital
treasury context, and version state before save or approval submission. Draft save remains
permissive for in-progress work, but approval submission requires retained source evidence and, for
private-capital entry types, retry-safe fund-event/capital-account context so browser and WPF
clients do not present process-local accounting work as durable ledger evidence. Approval
submission also rejects assistant or automation-origin requests, and duplicate submission of an
already submitted or later-status entry, before the submitted record and audit event are written,
preserving reviewed automation as a draft/suggestion lane. The workbench
response includes the shared private-capital activity projection, which skips incomplete fund-event
drafts and surfaces ledger-impact, projection, and report-output readiness warnings instead of
inventing capital-account, GL-impact, or stakeholder-package rows. The read-only
`/api/ledger/private-capital/activity` endpoint returns that same projection directly, giving
Reporting, browser diagnostics, WPF, and later LP/audit review surfaces a first-class activity
read model without loading the manual journal authoring payload.
Lifecycle correction actions return the same typed reversal/rebook link objects on the transitioned
source entry and generated correction draft, and generated drafts carry a lifecycle transition row
back to the posted source. Endpoint callers should render those shared correction links instead of
reconstructing reversal or rebook lineage from audit action strings. Correction and close-lock
evidence must identify the correction or close-lock intent plus the journal entry or accounting
period on the same retained evidence artifact; split support and approval links are rejected before
the posted source is mutated. The lifecycle service validates the generated correction draft before
mutating the posted source entry, so invalid custom rebook lines cannot leave the source entry in a
corrected terminal state without a valid correction draft. Once the source entry is close-locked,
direct lifecycle correction actions are blocked and post-close changes must flow through
late-adjustment or restatement governance. Lifecycle commands with a retained correlation id are
also replay-safe: repeated submit, approval, posting, close-lock, reversal, or rebook requests from
the same actor return the existing transition, and correction replays return any existing generated
draft, instead of appending duplicate transitions or audit events after a stale client retry.
Approval, rejection, posting, close-lock, reversal, and rebook actions also require an actor
independent from the draft preparer before the shared service writes a transition, so browser and
WPF callers cannot promote a prepared manual journal with the same operator identity that authored
it.
Closed Operations Continuity workflow detail payloads include the governed close-package
publication manifest metadata produced by the close command: signer, sign-off rationale, retained
manifest id/route, evidence hash, report pack id, linked evidence, and checklist approvals.
`/api/fund-accounts/{accountId}/close-readiness` exposes the account-scoped close-readiness score
for provider-ledger workflows. It aggregates account readiness, provider freshness, Security Master
coverage from the latest provider-ledger reconciliation, internal ledger balance evidence,
corporate-action/factor-schedule readiness, internal ledger balance evidence, account-scoped break
queue casework, and pending sign-off state into weighted components, blockers, and next actions for
controller-facing close review. Components and blockers carry evidence links back to the retained
provider-ledger reconciliation or casework route so the score is directly auditable. Fixed-income
and structured provider positions now require direct retained provider factor-schedule,
loan-schedule, or matched principal/paydown ledger-effect evidence before the
corporate-action/factor component can be marked ready for close. Retained shadow-book comparison
breaks also keep the reconciliation
component in review-required state so provider/custodian statement variances cannot close merely
because the aggregate provider-ledger checks matched.
Fund-account read and mutation routes require scoped authorization for explicit fund, account, and
legal-entity identifiers before returning or changing account records. Unscoped account lists are
reserved for admin maintenance so workstation callers cannot enumerate fund accounts across tenant
or scoped-access boundaries by omitting filters. Account-scoped operational evidence routes,
including close readiness, balances, sync history, statements, positions, bank lines, and
reconciliation runs/results, resolve the owning account before returning or mutating data; write
payloads must match the route account id so callers cannot authorize one account in the URL while
submitting another account in the request body.
Statement intake rejects null line collections, null rows, and line/account mismatches before
calling the configured account service. The Portfolio Records service also validates retained batch
lineage and custodian as-of dates before writing evidence. These validation failures and malformed
JSON fields return HTTP 400; account scope authorization still runs first.
Operations Continuity reconciliation bridge payloads now also populate the shared cash, position,
trade, income, MBS factor, bank, and GL support lane summaries from provider-ledger reconciliation
detail, retained evidence, and open break materialization. Browser, WPF, and host callers should
consume these shared lane rows instead of deriving lane readiness from provider-specific detail
tables.
Operations Continuity workflow detail payloads also include the shared Financial Operations
operational dashboard summary derived by `src/Meridian.FinancialOperations`. The endpoint adapter
serializes the core Receive Activity, Match Records, Resolve Exceptions, Approve Results, Produce
Evidence, and Close Support metrics with retained evidence, route hints, and required actions so
browser and WPF clients do not build dashboard posture from local fragments.
`WorkstationWorkflowSummaryService` also emits a Financial Operations `Reviewed automation`
evidence badge from the contract-owned `OperationsReviewedAutomationSummaryDto` when workflow
detail provides it, falling back to source-backed intake, reconciliation, ledger, approval, and
close-package states for older payloads. Shared callers may surface automation review,
classification, extraction, matching, summary, draft, and flag posture as reviewed-output artifacts,
but approval, posting, publication, payment release, and evidence-retention decisions remain server-owned governed
commands. Operations Continuity endpoints trust the authenticated session for actor, reviewer, and
governed-admin fields while preserving explicit `ActionOrigin` values on material commands, so
Financial Operations can reject assistant or automation origins before ledger posting, approval,
close-package publication, governed reopen, or reconciliation case resolve/sign-off/reopen commands
mutate the operating record.
`WorkstationWorkflowSummaryService` also consumes Operations Continuity evidence-package summaries
when building the Accounting workspace home state. A closed workflow with a non-ready package,
including period-lock and reopen evidence, remains in review-required posture instead of being
reported as fully evidence-produced, and the shared evidence badges roll up package readiness plus
period-lock status for browser and WPF callers. Close-readiness blockers and non-ready retained
packages move the shared `Core flow` badge to `Close Support` so clients do not infer that final
evidence production is complete while close support work remains.
The same detail payload serializes Financial Operations evidence-package summaries for
accounting-record evidence, report-pack evidence, close-package manifests, and audit-support
packages. Shared endpoint callers receive status, category completeness, retained evidence counts,
route hints, and required actions without recomputing package posture from lower-level workflow
fragments.
The bridge also enriches Operations Continuity break cases with queue-backed owner, SLA due/state,
materiality, root-cause, approval posture, and blocked-output context when a governed
reconciliation case exists, and otherwise derives a conservative review/approval-required posture
from the retained reconciliation run so v0.18 exception controls stay server-owned.
When provider-routing capability metadata is registered, the reconciliation service blocks runs
that cannot route account balances, account positions, or reconciliation-feed capability for the
fund account, so unsupported providers fail as accounting break evidence before ledger comparison.
The account close-readiness provider-data component now consumes those retained capability checks:
required capability misses block close readiness, while degraded quote-history,
corporate-action, factor-schedule, or asset-class capability checks require controller review.
Held-security Security Master exception cases also feed the close-readiness Security Master
component, so unresolved conflicts, stale mappings, or pending override approvals cannot hide
behind a green provider-ledger comparison.
Approved Security Master operator overrides now move their durable exception case through review and
resolution, then remain ready for an independent steward sign-off so close readiness and report-line
provenance can distinguish pending sign-off casework from approved definition evidence.
Ledger amount provenance drilldowns now preserve related reconciliation case materiality and aging
metadata, including severity, variance, tolerance band, sign-off actors, latest sign-off
actor/time/note, SLA state, age band, and business-age hours, so report-line click-throughs can show
whether a retained amount is still inside controller-owned break review.
The Security Master link in the same drilldown now carries the retained display label, source
system, and evidence id from the report-pack lineage pointer alongside the durable Security Master
id, so report-line consumers can show the exact definition evidence used for the amount.
Provider-ledger Security Master casework now retains provider-to-Security Master passport context
directly on the durable case: passport status, resolution source, confidence, freshness, provider
staleness, validation issue codes, identifier conflicts, and override-history count.
Resolved provider positions must also point to an active Security Master record; inactive
definitions are retained on the passport but block the Security Master reconciliation check and
close-readiness component instead of being treated as approved ledger-posting evidence.
Positioned accounts also require corporate-action capability as a valuation-readiness signal; if
that capability is unavailable, reconciliation can still run but records a degradation break for
controller review. Provider-ledger runs also check account-position and historical-quote routing
for each held asset class, so a provider that supports positions generally but lacks the held
asset-class or valuation-mark history records review-grade capability breaks before close
readiness treats the evidence as clean.

`RiskEndpoints` exposes the governed-approval queue for orders parked by an `Escalate`-severity
rule. `/api/risk/escalations` filters fund-scoped entries to the caller's scoped `ManageOrders`
authority; approve and deny both require a written rationale, which is retained with the decision,
and a release re-checks the approver's scoped authority because it bypasses `/orders/submit`.
Segregation of duties is enforced against the retained submitter. `/api/risk/rules` and
`/api/risk/rules/{name}/status` require `ViewTrades`: rule status carries aggregate gross exposure
across every registered portfolio and violation reasons that can name traded symbols, so they are
trade reads rather than configuration reads. Order submission and the position close/upsize actions
answer 202 with a `PendingApproval` outcome for a parked order rather than 400, so operators do not
read a park as a failure and resubmit — each resubmission mints a new client order id.
`AggregatePortfolioExposureProvider` (owned by `Meridian.Execution/PreTradeRisk`, composed here
through `AddPreTradeRiskRules`) feeds the portfolio-aware rules from the same aggregated
cross-run positions the Portfolio workspace reports, valuing them at live marks only while those
marks are fresh, reserving accepted-but-unfilled orders, and reporting option reference prices per
contract while keeping the contract multiplier in exposure totals. `BrokeragePortfolioState` puts the
same observed option multiplier on the `PositionState` it projects, so that view's P&L and market
value are in dollars rather than quote × contracts.

The Trading and Portfolio workspace reads value the filled book with one set of helpers in
`WorkstationEndpoints.PositionValuation.cs`: the live-marked position row, filled gross/net exposure,
and the P&L-to-book-value band (strictly below -2% reads Observe, strictly below -5% Constrained).
Each page still chooses its mark source (Trading also falls back to the broker's reported price) and
its own wording. These are display figures; the enforced exposure snapshot and the high-water-mark
drawdown guardrail above are separate and remain authoritative when the runtime risk service is present.

`/api/security-master/asset-classes` and `/api/security-master/asset-classes/{assetClass}`
return the Security Master asset-class registry (fields, validation, projection, lot and
cash-flow behaviour, editor hints) for schema-driven forms. The registry lists only the terms a
class writes; a term readable ahead of the write version (ADR-024) is not offered for editing. Override decisions return 403 when the
reviewer staged the values being approved.

Security Master also serves `GET /api/security-master/{securityId}/income-cash-flows`
(declared dividends and distributions, with `from`/`to` pay-date bounds),
`GET /api/security-master/{securityId}/factor-history`,
`GET /api/security-master/contract-notices` (read-only; first-notice, last-trade, expiry, call, put and NDF fixing
dates in the next `days`, default 30 and at most 180, with the dates covered and not covered stated in the response;
`accountId` limits it to that account's latest position statement and needs `ViewTrades` and access to the account;
`ViewSecurityMaster` or `ModifySecurityMaster` otherwise),
`GET /api/security-master/factor-drift` (read-only; every StructuredCredit record whose declared factor
schedule disagrees with a paydown, the dated current factor or a recorded observation, with a `take`
scan cap and a `truncated` flag; both factor routes assemble history through `SecurityFactorHistoryReader`), and
`PUT /api/security-master/{securityId}/terms/{blockKey}` (governed like the generic amend route;
400 for an undeclared block or JSON kind, and 400 with the not-yet-writable reason for a block the
class only reads, such as swap-leg `scheduleConventions` while Swap writes version 1). Bond/CD
call and put schedules and Bond conventions are writable subject to the shared rules; CD and
StructuredCredit conventions still lack the required root anchors.

A refused write on the direct create and term-amendment routes (`POST /api/security-master`,
`POST /api/security-master/amend`, the term-block `PUT`, and the preferred- and convertible-equity
term `PATCH` routes including the legacy `/equities/{securityId}/preferred-terms` alias) answers 400
with the refusal reason as the Problem Details `detail`. Refusals include terms this node reads but does
not write (ADR-024), a missing or malformed term, an undeclared vocabulary value, an F# domain
validation error (`[code] message`), a profile failing catalog validation, and a round-trip guard
naming the repair. A refusal the stored record triggers answers 400 too, such as a patch-less amend
of a row stamped above the write version whose re-serialization would change it, or stored terms the
Write-mode mapping refuses on the term-block, preferred and convertible routes, which build the
patch from the stored row. Only `SecurityMasterWriteRefusedException` is translated, by a filter
applied per route (`SecurityMasterEndpoints.WriteRefusals.cs`). Undecodable stored rows, unknown
securities, stale versions the F# validator rejects, duplicate creates and store failures keep their
responses; `/amend` compares the version only there, so a stale amend whose patch is refused earlier
answers 400 with that refusal. A stored asset class that matches no catalog class name in any casing
answers 400 on `/amend` even when this node cannot decode the row, because the change belongs on a node that
supports the class; that holds for a security rebuilt from its events, while a projection-only one
the rebuild cannot decode answers 500. The preferred, convertible and legacy routes answer a class
the catalog does not resolve 404 at their read-model probe, and the term-block route answers it with
its pre-check's 400. A write
that declares a non-flat `termsFormat` is told what to submit. Deactivate refusals still answer 500;
no read route changes.

A node whose Security Master terms capability floor refuses it answers 503 rather than 500:
`MeridianApiExceptionHandler` maps `SecurityMasterTermsCapabilityRefusedException` to
`ApiProblemDetails.ServiceUnavailable` (service `security master terms capability`) with the fixed
`SecurityMasterTermsCapabilityRefusedException.RefusalMessage` as `detail`, and logs the specific
cause at Warning instead of returning it. The ledger posting-candidate, conflict-resolution,
workbench-command and bond-cutover routes exclude it from their `InvalidOperationException` 409
catches. `SecurityMasterTermsCapabilityRefusalEndpointsTests` pins it on the create, amend, term-block
and deactivate routes, and `WorkstationEndpointsTests` on the ledger posting route
([terms contract rollout](../../docs/operators/security-master-terms-contract-rollout.md)).

`POST /api/security-master/structured-credit-reclassification/report` (AdminMaintenance) builds the
ADR-022 report of active securitised `Bond` and `CustomAsset` rows with their proposed
`StructuredCredit` terms and blockers. It is mapped only when the Postgres-backed service is
registered and it never writes; applying a proposal is a governed amendment.

`POST /api/security-master/profile-promotion/{profileId}/report` (AdminMaintenance) builds the
ADR-022 promotion report for one reclassifying profile: the active `CustomAsset` records pinned to it,
each Ready or Blocked after a dry run under the target class. A profile that does not reclassify
returns 400. It is mapped only when the Postgres-backed service is registered and it never writes;
promotion is any write that carries the pinned envelope
([runbook](../../docs/operators/security-master-custom-asset-promotion.md)).

## Analytical read-model evidence

The browser analytical views consume additive shared contracts; WPF is not modified by this slice.

- Audit search accepts exact `orderId`/reported client or broker aliases and exposes per-source
  availability and a coverage note. Individual fill reports come from retained session FillHistory,
  with canonical report identities and an explicit timestamp/quantity basis. Search limits and
  recording-time audit entries cannot establish a complete order lifecycle.
- Covered-call preview preserves delta/open-interest/volume availability through provider conversion,
  filtering and DTO mapping. Unknown delta is rejected instead of accepted as zero. Captured filters,
  requested/loaded expiries and snapshot times describe the bounded current snapshot; preview status
  does not establish full strategy eligibility or historical-chain evidence.
- Family overview accepts `asOf=YYYY-MM-DD` for legal structure only. Current financial populations
  and their source dates remain independent; historical graph selection stays bound to the same family.

### Retained private-capital lifecycle source

`IPrivateCapitalLifecycleSource` is replaceable by a host integration. Its default file reader uses
`<workstation-data>/family-office/private-capital-lifecycle.json`, with this versioned shape:

```json
{
  "schemaVersion": 1,
  "snapshots": [{
    "familyOfficeId": "configured-family-id",
    "snapshotId": "immutable-source-snapshot-id",
    "revision": 1,
    "recordedAtUtc": "2026-05-29T12:00:00Z",
    "commitment": {
      "commitmentId": "source-vehicle-commitment-id",
      "entityId": "configured-owning-entity-id",
      "vehicleName": "Synthetic private vehicle",
      "strategy": "PrivateEquity",
      "currency": "USD",
      "commitmentAmount": 1000000,
      "calledAmount": 600000,
      "unfundedAmount": 450000,
      "distributedAmount": 100000,
      "currentNav": 570000,
      "vintageYear": 2024,
      "sourceSystem": "retained-source",
      "sourceDocumentId": "retained-source-document-id",
      "asOfDate": "2026-05-29",
      "valuationDate": "2026-03-31",
      "evidenceCompleteness": "Complete",
      "reconciliationStatus": "Reconciled",
      "balancesAvailable": true,
      "balanceStatus": "Settled"
    }
  }],
  "activities": []
}
```

An activity row is `{ "familyOfficeId": "...", "recordedAtUtc": "...Z", "activity": <CapitalActivityDto> }`.
Activity IDs and source evidence must be retained, with matching entity/commitment/currency identity.
Missing, null or blank activity commitment identities are refused as unavailable source evidence
before any lookup; they never become an unhandled dictionary failure.
The example above is synthetic and is not installed as financial data.

Provisioners must atomically replace the document while retaining immutable prior revisions. There
is no new ingestion, approval or financial mutation endpoint. A commitment ID cannot silently change
entity or currency. The reader selects the latest eligible as-of/revision under the known-at read cut,
rejects invalid/duplicate evidence, and excludes future records. Missing or invalid sources publish
unavailable balances rather than manufacturing zero. `PrivateCapitalLifecycleRead.IsAvailable`
explicitly carries missing, malformed and unreadable source state into household evidence and
reconciliation assessment; empty result lists cannot imply complete evidence, and warning wording
is not an authority signal. Genuine zero and signed NAV remain valid source
facts. All five balances are required; exact decimal strings accompany chart positioning values for
inspection. `sourceContentSha256` is computed through `Sha256Digest` over canonical source-context
snapshot serialization, preserving this read contract's original 64-character uppercase hex
encoding alongside snapshot ID, revision and recorded-at metadata. Authoritative unfunded is
preserved independently of commitment minus called capital.
Other currencies are not silently incorporated into base-currency household scalars.

Current financial projection membership is separate from retained historical membership. For
records belonging to an entity outside the current perimeter, the default reader obtains a
date-specific historical entity set from the structure service through a cached read callback.
That lookup remains bound to the same selected family identity and current caller/tenant
authorization. Valid balances and activities for an entity that has since left the perimeter remain
immutable in the source but are omitted from the current view. A source's family label cannot
authorize an unknown or cross-family entity; unverifiable historical membership remains unavailable.

### Actual corporate-action election cutoffs

Retained provider-action JSON can carry the following companion, projected into both staged and
durable case reads:

```json
{
  "electionCalendar": {
    "schemaVersion": 1,
    "cutoffs": [{
      "id": "custodian-instruction",
      "label": "Custodian instruction cutoff",
      "deadlineAt": "2026-11-10T23:30:00-05:00",
      "source": "Custodian notice revision 2",
      "evidenceReference": "document://notice/revision-2"
    }]
  }
}
```

Cutoff identities must be unique and carry an explicit timestamp offset, source and trusted retained
evidence reference. A malformed declared calendar is unavailable as a whole. An absent companion
means MissingEvidence, while an explicitly empty valid calendar means no supplied cutoffs. Neither
ex-date, offer expiry nor an operational case due date supplies election authority. No storage
migration or inferred deadline is introduced.
## Security Master governance controls (2026-11)

- **Stale field proposals.** The workbench publish route answers a `StaleFieldProposalException` with 409 `stale-field-proposal`, carrying the base and current versions. A successful publish carries `canonicalMerge`, which says whether the approved edit changed the golden record.
- **Historical identifier window route.** `POST /api/security-master/{securityId}/workbench/historical-identifier-window` (`SecurityMasterWorkstationEndpoints.Commands.cs`) stages a governed historical identifier window through `ISecurityMasterWorkbenchCommandService.ProposeHistoricalIdentifierWindowAsync`. It requires `ModifySecurityMaster` and the workstation tenant scope; the path security id and the session actor replace the body's values, so the recorded proposer is always the caller; and it applies the field-edit route's fund-profile guard and ownership reservation. Failures use the shared workbench mapping (422 refused, 409 stale version or lifecycle). `AddWorkstationSharedServices` registers `ApprovedHistoricalIdentifierWindowHandler` (order 6) in the published-revision fan-out.
- **Identifier change route.** `POST /api/security-master/{securityId}/workbench/identifier-change` stages a governed identifier rename through `ProposeIdentifierChangeAsync`, with the same permission, tenant scope, session-actor and fund-profile guards as the historical-window route. `AddWorkstationSharedServices` registers `ApprovedIdentifierChangeHandler` (order 7) and `CorporateActionIdentifierChangeRouter`; corporate-action source-proposal acceptance calls the router after it commits (also on a replayed acceptance) and logs, rather than fails, a routing fault. `LedgerMarkToMarketCarryingValueSource` takes the optional `ISecurityResolver` so legacy ticker-keyed balances are merged by the era their ticker named the security, and `DailyValuationPositionService` prices a SecurityId-keyed snapshot position by the ticker in force on the valuation date (a security that never carries a ticker keeps its captured canonical symbol). A legacy account whose ticker was ambiguous over its posting window and may hold the security's balance makes the carrying-value read fail closed.
- **Governed creation routes (review Priority 3).** `POST /api/security-master/workbench/create` stages a creation draft through `ProposeSecurityCreationAsync`, with the same permission, tenant, session-actor and fund-profile guards as the other workbench proposals. A refusal answers 422 with the existing `error` and `message` plus `issues`: each reason's code, message, affected fields and suggested action (`SecurityCreationRefusedException`). Under the Institutional governance profile the direct `POST /api/security-master` and `POST /api/security-master/import` refuse with 403 `GovernedCreationRequired` and point to the draft path; the Standard profile keeps them. `POST /api/security-master/import/plan?stageDrafts=true` (ModifySecurityMaster) also stages a creation draft for each valid create row and returns its `PendingRevisionId`. `AddWorkstationSharedServices` registers `ApprovedSecurityCreationHandler` (order 4).
- **Governed term-amendment refusal.** The Security Master endpoints build their HTTP 403 problem from `GovernedTermAmendmentPolicy.RefusalTitle` and `RefusalDetail`, so the API and the WPF editor show the same guidance when governed term amendments are required. The routes read the effective requirement from `ISecurityMasterGovernanceRequirements`, so they refuse when `RequireGovernedTermAmendments` is on or the Institutional governance profile is in force (declared by `SecurityMasterWorkbench:GovernanceProfile`, or implied by a production composition). Once the profile is in force on a running host it stays in force until restart. The direct write routes also answer the service's own `GovernedTermAmendmentRequiredException` with that same 403. `AddWorkstationSharedServices` binds the `SecurityMasterWorkbench` section and calls `AddSecurityMasterGovernanceRequirements`; a host that maps these routes must register that seam.

See the [Security Master extensibility review](../../docs/architecture/security-master-extensibility-review.md) (D5–D8) for status and open decisions.

**Brokerage sync carry-forward.** A failed or partial brokerage sync keeps the last good positions,
balance and activity for whichever half returned nothing, with an explicit warning, and a
carried-forward balance is not recorded as a new balance snapshot. A projection that carries
state forward is marked stale, so reconciliation does not treat it as a fresh provider observation. A portfolio refused because
the broker states a minor unit such as `GBp` is the exception. Its earlier balance and positions are
dropped, since an earlier version may have read the same pence as pounds, and the status says what to
correct. Balance snapshots already saved from that feed are kept and other views still read them.
**Package files.** Package
download and delete require the resolved file to be a direct child of the selected packages
directory (the packages root, or a requested directory under it).

## Diagrams

See `DIA-BROWSER-WORKSTATION` in `docs/source/data/diagram-index.yml`.

## CertificateOfDeposit recurring accrual (2026-11-25)

CD recurring calculations select the registered fixed-bullet profile, retain version-6 context and
pin stable daily-lot claims before journal intake; the runner, manual-journal recovery and posting
checks compare the draft's obligation digest with the occurrence claim. Bond/StructuredCredit
version-5 evidence and the existing journal approval/posting path remain unchanged. See
[recurring journal](../../docs/domain/recurring-journal.md#declared-certificateofdeposit-accrual-profile).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-UI-SHARED -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W10-LOT-002` | Security-identified open-lot convergence |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W4-RPT-001` | Governed report pack readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W5X-CONNECT-001` | Custodian and broker statement connector library |
| `W5X-EVIDENCE-001` | Evidence Vault productization |
| `W5X-STMT-ONBOARD-001` | Statement reconciliation onboarding wedge |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
| `W9-ASSET-010` | Asset Accounting Event Spine and atomic lot posting |
| `W10-MARK-001` | Fail-closed stale-mark policy and mark-age surfacing |
| `W10-RECON-001` | Durable break lineage identity and run-over-run break diff |
| `W10-PROV-001` | Ledger-amount evidence subject and shared proof drawer |
| `W10-RECON-002` | Break clustering and bulk-resolution activation |
| `W10-JRNL-001` | Durable recurring journal schedules and draft runner |
| `W10-TAX-001` | Tax character, wash-sale, and lot-relief operator surface |
| `W10-SEAM-001` | Unified close-readiness projection behind one shared contract |
| `W10-RECON-003` | Unified tolerance model and what-if replay workbench |
| `W10-RECON-004` | Operator-taught match rules with promotion gate |
| `W10-PERF-001` | Portfolio and investor return measurement |
| `W10-CONSOL-001` | Intercompany elimination on consolidated ledger views |
| `W9-SAFETY-007` | Kill-switch cancel-all and fat-finger, notional, and collar rules |
| `W12-ICAGREE-001` | Intercompany accounting profiles and legacy attribution |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
| `W12-ICPAIR-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
| `W12-ICINCOME-001` | Policy-governed intercompany revenue and expense elimination |
<!-- source-roadmap-traceability:end -->

## Security Master review-backlog routes (2026-11-25)

Added by PR #3736. Mutating routes declare `ModifySecurityMaster`. Read routes declare View or Modify
access.

- **Workbench:**
  - `GET /api/security-master/workbench/revisions` is the pending-revision inbox. `state` takes a
    comma-separated list (default `Submitted,Approved`; an unknown state is 400). An optional
    `securityId` narrows the list to one security, which the passport editors use to reload open
    drafts with their conflicts. Each row carries `conflictId` and `conflictCandidateSource` when
    it was staged from a conflict resolution.
  - `POST /api/security-master/{securityId}/workbench/discard` discards an open revision.
  - A second open revision staging the same field returns 409 `field-already-staged`.
- **Held amendments** (`SecurityMasterEndpoints.HeldAmendments.cs`): lists held amendments and
  discards a held one. An amendment that gets held is answered with 409.
- **Merge:** `POST /api/security-master/{securityId}/merge`.
- **Import dry run:** `POST /api/security-master/import/plan`.
- **Valid time:** `GET /api/security-master/{securityId}/terms-as-of?validAt=&knownAt=`.
- **Exception queue** (`SecurityMasterEndpoints.ExceptionCases.cs`): list, sync and assign.
- **Wire shape:** the held-amendment and exception-case routes return the
  `Meridian.Contracts.Workstation` review-queue DTOs through
  `SecurityMasterReviewQueueProjection`, so the browser and WPF read one shape. Queue items add
  `slaBreached` and `ageHours` computed at read time.
- **Cash-flow engine comparison:** `POST /api/security-master/cash-flows/shadow-compare`.
- **Factor observations:** `GET` and `POST /api/security-master/{securityId}/factor-observations`.
  The recording response can be HTTP 202 if the append committed but case delivery is unconfirmed.
  Read `GET .../factor-observations/recovery?take=50` and replay a missing case with
  `POST .../factor-observations/recovery/{observationId}`. The existing factor-history response
  includes same-date candidates and observed lineage. See the [recovery procedure](../../docs/domain/security.md#pool-factor-review-and-recovery).
- **Entity master** (`SecurityMasterEndpoints.EntityMaster.cs`): `/api/entity-master/...`, with
  endpoint names prefixed `EntityMaster`.
- **Status codes:** DirectLending maps `NegativeInterestUnsupported` to 422.

The pricing-hierarchy and entitlement route mappings moved to
`SecurityMasterEndpoints.PricingEntitlements.cs` (a partial-class split under the 2,000-line ratchet;
routes and filters are unchanged).

## Provider-integration actors (2026-11-25)

- **Server-derived actors:** the provider-integration commands that record an actor (OpenAPI import,
  setup save, manual-CSV and REST dry runs, activation, run-due sync, schema-drift check, identity
  resolution, reconciliation handoff, quarantine resolve and replay) take it from
  `EndpointAuthorization.TryResolveActor` and return 401 without one. A body-supplied actor or the
  session desk label is never recorded as the person.
- **Actor flags:** `GET /api/workstation/provider-integrations/actor-flags` (read permission) lists
  append-only flags. `POST .../actor-flags/scan` (configure permission) runs
  `ProviderIntegrationActorFlagService`, which flags stored actor values that name a desk label, a
  Settings placeholder or nothing. Flags record the scanning operator, are never duplicated, and
  never rewrite the flagged record, so digest-bound manifest versions stay intact.

## TODO checklist

<!-- source-todos:begin module=SRC-UI-SHARED -->
| TODO | Title | Status | Priority |
| --- | --- | --- | --- |
| `TODO-SRC-UI-SHARED-001` | Complete W5 shared read-model visibility for close-package and provenance timelines | done | high |
<!-- source-todos:end -->

### Intercompany journal drafts, counterpart picking and confirmation close policy

`IntercompanyOperationsEndpoints` adds `GET /api/ledger/intercompany/proposals/{id}/counterpart-candidates`,
backed by `IntercompanyProposalDeliveryService.ListCounterpartCandidatesAsync`, which shares the link check so the
list and the link cannot drift; the link still re-checks under the journal mutation lease.
`IntercompanyConfirmationClosePolicyEndpoints` maps `/api/ledger/intercompany/confirmation-close-policies` (list,
propose, decide) for owned books. `PostgresManualJournalMutationRecoveryStore` holds one PostgreSQL session lock per
ledger schema for each journal command when drafts are in PostgreSQL.

## Validation

Execution endpoint and session regressions live in `Meridian.Tests`; retained workflow and
journal cases use `Meridian.Execution.Tests`. The UI-service suite remains a separate check.

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ExecutionGovernanceEndpointsTests|FullyQualifiedName~EquityOrderSessionPolicyTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj --filter "FullyQualifiedName~ExecutionWorkflowTests|FullyQualifiedName~ExecutionJournalAttemptTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj /p:EnableWindowsTargeting=true --logger "console;verbosity=normal"
```

## Change rules

Do not put browser-only or WPF-only product logic here. Keep shared read models compatible and route
domain-specific endpoint edits to the matching partial file.

Minimal-API request delegates are generated at compile time (`EnableRequestDelegateGenerator` in
`Meridian.Ui.Shared.csproj`), which cuts each host's first-request endpoint build from about 5.7 s
to about 0.2 s, in production and in every `EndpointTestFixture` host. Routes, binding, metadata
and the OpenAPI document are unchanged. An endpoint whose request type is private to its endpoint
class cannot be generated and falls back to runtime generation (diagnostic `RDG012`, suppressed);
make a request type `internal` or wider if you want its endpoint generated.

## Related docs

- `src/Meridian.Ui.Services/README.md`
- [Contract compatibility matrix](../../docs/reference/contract-compatibility-matrix.md)
- `docs/source/generated/source-module-index.md`
- `docs/reference/accounting-report-packs.md`
- `docs/operators/governed-reporting-operations.md`
- `docs/operators/statement-reconciliation-report-operations.md`


### W10 posted amount proof

Legacy `_vault` manifest routes normalize surrounding whitespace and alias casing before resolving
the retained subject and its read permission. Reporting-only access cannot read ledger-amount
manifests through a filesystem alias; the same canonical vault path applies on Windows and Linux.
`PostedLedgerAmountProvenanceTests` covers allowed ledger reads and denied reporting reads for
canonical, whitespace, uppercase, and mixed-case aliases.

`PostedLedgerAmountProvenanceService` serves `ledger-amount` subjects through the existing evidence
packet, graph, validation, and export routes. A subject is `{journalEntryId}:{entryId}:debit|credit`;
requests must carry `fundProfileId`, `ledgerBookId`, and `periodId`. The host obtains tenant/company
from the authenticated request and checks retained fund ownership, book, period, and posted entry.
Only exact amount-scoped retained vault references with matching content digest, retention metadata,
and accepted review become supporting evidence. Missing or stale support is review-required;
ambiguous, changed, or foreign support is blocked. Broad evidence contributors do not run for this
subject, so unrelated report, strategy, or reconciliation evidence cannot enter the packet.

The legacy report amount service accepts only explicit retained amount IDs and fully scoped pointers;
label-only manifests fail closed. See [validation and slice boundaries](../../docs/testing/w10-amount-provenance.md).

The Amount passport read uses `GET /api/workstation/evidence/subjects/{subjectKind}/{subjectId}/amount-passport`.
The browser passes the server-issued address with its tenant, company, applicable fund, book,
period, entity and account, basis, as-of timestamp and immutable revision. The endpoint checks the
authenticated actor and the complete address before returning exact decimal text, source records,
calculation and FX details, freshness, history and permission posture. A report amount uses the
checkpoint certified on its governed run. Report contributors retain their original posting
periods. Existing source-document links still revalidate the selected amount and artifact digest.

The brokerage position address identifies the authorized account, retained snapshot, source row
and field. A scoped sync writes a digest-bound raw snapshot. Later syncs preserve the original
bytes and link a newer observation when the provider retains the same position identity. Broker
snapshot age follows the sync freshness policy. Missing mark timestamps, pricing rules, incomplete
provider inputs and absent position currency remain explicit gaps. Existing projections without a
scoped snapshot surface the gap until the next successful scoped sync.

Broker synchronization resolves option multipliers from the Security Master OCC identity retained
as of each broker observation. Missing/ambiguous identities or missing/nonpositive multipliers block
readiness; mini and adjusted options retain their contractual multiplier. Each captured status owns
its multiplier map so concurrent synchronization cannot mix observations. Raw snapshots and cash
remain readable when a legacy position cannot safely be valued. Current implementation performs
individual retained-history lookups; large-portfolio batching remains a performance follow-up.

Brokerage activity sync accepts provider records through `ImportWithHistoryAsync` into the shared
durable activity inbox before publication. Its `Current` snapshot supplies only the latest provider
observation to the workstation projection, raw snapshot and status. The checksum-verified
`Retained` union of immutable accepted records rebuilds downstream activity history after an
interrupted projection write, including when the next current fetch is empty. Historical accepted
rows are not relabeled as observations in that current provider window. The existing `ImportAsync`
retained-history contract remains unchanged.
Retained complete cursor watermarks resume with an inclusive timestamp reread; immutable activity-ID
evidence prevents duplicates across retries and restart.
Conflicting evidence under one ID or corrupted accepted records fails closed. Incomplete provider
retrievals retain evidence without advancing the resume watermark. A caller can supply `Since` to
rescan for arrivals earlier than the retained watermark; no API page-token durability is assumed.

Cash and performance reads in `BrokeragePortfolioSyncService.Performance.cs` compare the
accepted cash checksum to the active link's retained history. They clip activity intervals
to inclusive UTC dates and report gaps without filling them from balance changes. Performance
requires matching, unambiguous valuation dates and full read coverage. The household checks
visible projections for duplicate provider identities and incompatible environments before
summing cash or equity. It retains the account rows when a total is unavailable.

Fund cash-and-financing summaries and the accounting cash-flow endpoints report financing as
`null` ("unavailable") when any contributing run's financing coverage is unavailable, instead of
summing placeholder zeros into a total that reads as complete.

## Whole-journal downloads

`POST /api/ledger/periods/{periodId}/journal-export` preserves ledger-read, `ExportData`, authenticated tenant/company and retained book-ownership checks. Its existing CSV/Parquet request optionally accepts `from`, `to` and `journalEntryIds`; defaults select every journal retained in the period, including earlier-effective late postings. Supplying either date bound explicitly filters by effective date within the period and fills the missing bound from the period boundary. A single reporting capture supplies period state and every selected journal. Changed period versions require refresh, missing selected IDs reject the entire download, and response headers retain the source snapshot and exact artifact SHA-256. These neutral downloads grant no external-posting authority.

## Valid-time and entity-master consumers (PR #3757)

- **Change history:** `BuildChangeHistory` stamps `ValidFromUtc`, `ValidToUtc` and
  `SupersededByStreamVersion` on each economic event using the shared ADR-034 rule.
- **Restatement candidates:** `ReportPackRestatementCandidateResolver` implements the windowed overload
  and drops packs whose period lies entirely on or after the window's end (fail-open).
- **Portfolio exposure:** `GET /api/portfolio/exposure` adds `issuerConcentration` when the host composes
  the entity master and a canonical security resolver. The service lives in
  `Meridian.Application.EntityMaster`, not here, under the Ui.Shared decomposition ratchet.
- **Composition:** the accounting source adapter receives the valid-time reader when one is registered.

The asset `market-valuation` workflow also supports an explicit bond settlement and retained price receipt. Shared retention endpoints revalidate the preview identity and call the existing `IEvidenceArtifactStore` typed retain/list/reopen operations. Its file implementation owns the original explanation's idempotent intake and reuses the vault's verified document reader; calculation identity remains Application-owned. A durable pending intent precedes publication; reads require its completed internal receipt plus original content integrity. Generic intake refuses the reserved calculation origin. Browser and WPF consume the same scope-checked result. See [bond position valuation](../../docs/operators/bond-position-valuation.md).
