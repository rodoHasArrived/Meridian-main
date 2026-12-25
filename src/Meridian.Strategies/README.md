---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-STRATEGIES
path: src/Meridian.Strategies
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-24
---

# src/Meridian.Strategies

The workstation checks `StrategyRunStore.UsesHistory` before attesting complete backtest
coverage. A different journal instance or data root cannot authorize automatic disposition.
Retain the operational history and its independent strategy checkpoint together.

`CrossStrategyExposureReport` keeps the historical gross and net fields for existing
consumers. Workstation displays should use `GrossCostExposure` and `NetCostExposure`,
which carry the basis, exact amount, currency and coverage. These are costs at the
calculation time. Market marks and their freshness are separate. Only a scoped host
read at `GET /api/portfolio/exposure?includePositions=true` can attach the positions
used in that calculation. The obsolete unscoped method cannot supply this evidence.

[DecisionStudyCalculator](DecisionAnalysis/DecisionStudy.cs) evaluates standalone or combined
data, portfolio, carry, loan and institutional scenarios. The [example](../../docs/examples/decision-studies/README.md)
describes caller-supplied inputs and the limits of the advisory results.

The portfolio projection carries the snapshot’s exact position quantity and declared ledger
currency when retained. The position observation time comes from the snapshot. A fill time,
mark date or instrument quote currency requires its own evidence.

Book receipt observations reuse `IReconciliationBreakQueueRepository` for assignment and disposition.
Its dedicated reversal command reopens only a closed `BookReceipt` exception in the exact scope and
book, with retained source identities, version/idempotency checks and audit evidence. Backdated
observations and retained close freezes cannot bypass governed casework; ordinary operator-only
approval, resolution and sign-off rules remain unchanged. See
[book receipt operations](../../docs/operators/book-receipt-queue.md).

Scoped paper/live run ledger reads use an optional `IStrategyRunLedgerSource` to rebuild from
posted journals with the exact retained run identity. The source authorizes the financial account
and book independently; terminal metrics are not required. Backtests retain their recorded books.
Scoped reconciliation creation and retained-result reads use that same request-scope reader,
including the portfolio's economic cutoff. Unsupported legacy scoped implementations fail closed.
An empty private paper/live context ledger does not establish an empty accounting book. Retained
canonical trade-role and chart-reference evidence can register a custom carrying account for native
comparisons without renaming posted lines or inferring roles from account codes.
The attributed journal source establishes run-owned position activity, not complete account opening
balances and every sibling cash flow. Cash and NAV comparisons therefore retain an explicit
population-unavailable reason while exact run quantity and basis can match. Full account stock
reconciliation stays with the existing three-way lane. A retained empty run-position receipt is
distinct from legacy absence, so sibling account holdings never replace a proven empty population.
Security validation, classification and expected corporate-action inputs use the same retained
population and known identity. Unknown native identities cannot borrow the current ticker's identity;
native event quantities never come from monetary ledger balances.
Run ownership requires the server-retained execution attribution marker as well as the matching
legacy run label. Old labels and private metrics journals remain inspectable audit history, but
cannot certify scoped paper balances or native position measurements. Missing native event inputs
produce explicit accounting coverage issues without querying or calculating from money as units.
Duplicate account/security/direction rows produce unavailable quantity and basis checks; an empty
expected population suppresses a closed actual row only when that actual row is unique.

Run ledger read models support inclusive economic-time cuts without mutating retained journals.
Scoped result reads reuse the tenant/company run-visibility guard for downstream accounting
exports. Historical journal rows, account balances and posting counts are rebuilt from the same
validated posting population.

Retained sweep reads expose each point's parameters and separate comparison groups by experiment fingerprint, strategy, mode, engine, dataset, feed and objective. Rankings honor supported named objectives and leave unsupported objectives unranked. Legacy comparability and bounded-history/expected-grid gaps remain explicit; sensitivity thresholds do not grant promotion authority.

Reconciliation casework rejects reserved preparer-attestation references as ordinary approval.
The optional scoped receipt classifier also recognizes retained legacy receipt IDs; client command
and assertion IDs never become approval denials. Single and bulk commands validate this boundary
before mutation, retain existing maker-checker rules, and fail closed if configured receipt history
cannot be read. No attestation grants waiver, supersession, material-break suppression or sign-off.

`LiveRunMetricsTracker` uses the `BacktestMetricsEngine` formulas (geometric annualisation over the session's start-to-end interval, sample-deviation Sharpe, losing-day Sortino); a run with no losing day reports Sortino 0 so persisted metrics stay finite, and annualised return is capped at 1e12.
Its daily snapshots take long and short market value (and margin balance) from the run's account snapshots, as the backtest engine does, so a long $100k / short $60k book reports $100k and -$60k rather than the $40k net that equity minus cash gave; the net figure is only a fallback when no account snapshot is supplied. The live account snapshot sorts positions by exact quantity, so a fractional short counts as short.

A paper run with a fund account observes that scoped account: a Designer paper run reads its own
durable paper session, and other scoped paper runs read their account partition. Its strategy and
metrics see that account's cash, accounting equity and positions, with native position evidence.
Any other live or paper run values itself from its own `LiveRunBook`, not from the portfolio it
trades against, which the host shares with other runs, manual orders and holdings that predate the
run. The book starts with the shared portfolio's value at launch, then moves only with the run's
fills (contract multiplier and percent-of-par sizing included), commissions and financing charges,
and marks the run's positions at the feed price (the last fill price when the feed has none). Daily
snapshots, positions, final equity and P&L come from the book. On its first activation, the run's
strategy trades against the same book: `Cash`, `PortfolioValue`, `Positions`, `Accounts` and
`IExecutionContext.Portfolio` report the run's own capital and holdings, so percent-of-capital
sizing uses the run's capital and a holding that is not the run's is not visible to it. The run
book's buying power is its cash; it has no margin model. A run that has been active before (an
open run recovered after a host restart, or a paused run restored) keeps the shared-portfolio view:
its journal (below) may lack fills made while the host was down, so it does not rebuild the book,
and a new book would show the run holding nothing it bought and it could buy again. Its metrics book
starts at that activation. Order routing, pre-trade risk and the OMS still use the shared portfolio.

Whether a run has been active before comes from `IStrategyRepository.GetActivationHistoryAsync`, not
from its latest lifecycle event: a deferred or interrupted restart replaces that event.
`StrategyRunStore` reads every event it retained for the run, so this also covers live runs and runs
deferred before deferrals kept any evidence. `LastActivationId` is not used for this: a host that stops
during warmup sets it before the run was ever active.

| Retained history | Next activation |
|---|---|
| Never active, deferred any number of times | Starts normally with its own book |
| Active at least once | Recovers with the shared-portfolio view and records `Recovered` |
| Cannot tell (for example, the history starts at a deferral or start request) | Treated as if it may hold positions: shared-portfolio view, recorded as `Recovered`; a journal that opens empty is marked as starting at a recovery |

The in-process paper portfolio starts empty with each host unless canonical trade-fill accounting
restores it. So before a paper run that may have been active continues there, deferred or not, the
engine compares the journal's open holdings with what the strategy would see. If a holding is
missing or smaller, or the journal is absent, unreadable or starts after the run was already active,
it defers the run with the reason instead of letting it buy the holding again. The run stays open
and is tried again at the next host start. Runs that share the portfolio are netted in it, so an
opposite holding of another run can also cause a deferral. A host without a journal store compares
nothing, and a Designer paper run restores its own session.

A broker's portfolio is not compared. It reads as empty until the broker is first observed, which
can be after the run starts, so comparing would defer every live run with a holding at every host
start. Readiness checks block orders until then, but an order the strategy decided on the empty view
can still be routed if the first observation arrives before its first market event. Focused proof:
`LiveTradingEngineTests.DeferredRecovery`.

Every live or paper run also keeps a double-entry `LiveRunJournal`: its opening capital, then one
entry per fill, posted by the same `SecurityTradePostingProjector` rules and FIFO lot relief as
backtests and the paper book. When `ILedgerJournalLogFactory` is registered, each entry is stored in
the run's hash-chained log (scope: the run id) before the next report is handled.

- **Retry safety.** An entry's id comes from the run, the fill and the posting purpose. A fill
  delivered again posts nothing, before or after a restart; the same fill id with different
  economics fails the run. So does a journal write that fails.
- **Restart.** Reopening verifies the chain and rebuilds the ledger and open lots. Capital is posted
  once per run, not once per activation.
- **Scope.** A fill for one of the run's own orders that the current activation is not tracking is
  journaled, but the strategy and metrics do not see it. A Designer paper run uses its paper
  session's journal instead. Like the run book, the journal charges the reported commission only,
  not separate fees or slippage. `BacktestEngineMetadata.CoverageWarnings` names each such gap.
- **Completion.** A completed run's journal is archived with its metrics (see
  `JsonlStrategyRunLedgerArchive` below). A failed run keeps only the hash-chained log, so journal
  size cannot stop its outcome being saved.

While it runs, a live or paper session also retains an observation in `IStrategyRunObservationStore` when
an activation begins, at each day close and when it ends: cumulative fills, traded amounts, equity,
largest fall and refused orders. `StrategyRunMonitoringService` reads them beside the parent backtest and
the loss tolerance of the cited deployment draft, and `StrategyRunReviewQueueService` lists the open runs
whose findings no later review has answered. An observation is monitoring evidence: a failed write is
logged and never fails the run, and no order check, promotion or ledger reads one. Details and limits:
[strategy lifecycle assessment](../../docs/engineering/strategy-lifecycle-assessment.md#monitoring-a-run-while-it-runs).

The journal is evidence about the run. It grants no authority over a governed accounting book.
Focused proof: `LiveRunJournalTests`, `LiveStrategyRunSessionJournalTests` and
`LiveTradingEngineTests.RunJournal`.

Live/paper finalization records financing as `Unavailable` until an explicit complete allocation
ties account charges to the run. The context's private ledger and an account's expense balance do
not establish that allocation. `BacktestEngineMetadata.FinancingCoverageStatus` and nullable
`RunAttributedMarginInterest` survive durable history and the execution, portfolio and comparison
read models; `Available` with `0` differs from `Unavailable` with `null`. The stored
`BacktestMetrics.TotalMarginInterest` decimal remains a compatibility placeholder when coverage is
unavailable, and gross P&L financing decomposition is provisional, but the read models no longer
pass that placeholder on: the run summaries' `TotalMarginInterest`, `PortfolioSummary.Financing`,
and the fund and accounting financing totals built from them are `null` when coverage is
unavailable (a total is `null` if any contributing run is), and the WPF and browser workstations
show "Unavailable" rather than $0. A Designer paper run is measured: every charge retained on its
own paper session is the run's: the session's cash pays it (so the observed equity includes it),
and it is recorded as a `MarginInterestCashFlow`, and the total is reported as `Available` (zero when the session has none).
The session is read at each day end and again when the run finishes; if it cannot be read then,
coverage stays `Unavailable`. Runs without their own session (live broker runs, paper runs on the
shared account) stay `Unavailable`. Continuity and comparison reads expose a financing review
warning/incomplete cash-flow coverage for them. No shared account charge is assigned to every run.
Legacy and backtest results with no coverage declaration retain an unassessed null status.

A live session books a strategy fill only at the price the execution report states. A fill report
with no price books nothing, matching the paper ledger; a non-positive price fails the run closed.
The session never substitutes the last market price, the limit price, or zero.

Live strategy-run cash flows scale the quoted fill price by the report's `LotMultiplier` (stamped by the
OMS), so a run's retained cash-flow history reconciles with the paper portfolio for multiplied contracts;
face-value fills keep their par scaling.

Three-way accounting observations reuse the existing durable reconciliation case queue. Stable
source-subject identities retain case age across comparison runs in the same exact owner/account/
book/period scope. Observation updates preserve prior evidence and governed case disposition;
source agreement never substitutes for an operator's resolution or approval.

SLA calculation anchors to OccurrenceFirstObservedAt, resolves named business and holiday calendars, retains fractional hours and resolves timezone boundaries separately for each date. Unknown names, missing coverage and ambiguous/nonexistent shift boundaries are refused. Source clearing leaves casework SLA and approval obligations intact.


The source-lineage contract separates optional `IdentityScopeId` (business identity) from
`ComparisonScopeId` (executed comparison policy). Presence preserves an occurrence across policy
changes; absence clears only its current comparison policy. Verified legacy receipts preserve
original lineage IDs, reject changed replays, and refuse ambiguous historical forks. Optional fields
are omitted from legacy JSON. Source clearing never resolves governed casework.
Source-subject upgrades use complete retained observation receipts in the exact business scope to
adopt classification-wrapped historical identities. Transaction identity excludes mapped activity,
symbol and currency; ambiguous historical classification forks still require independent review.
An exact run replay may upgrade only that subject representation against its original retained
receipt; changed run membership, time, comparison policy or authority scope remains refused.

Security Master consumers import the shared Contracts interfaces. Strategies does not inherit
an Application dependency through Execution.

Portfolio position read models carry shared mark-freshness assessments. A position snapshot timestamp is not a mark observation date: when historical mark provenance is absent, the projection reports review required rather than treating the snapshot as current valuation evidence.

## Security Master cash reconciliation

Accounting periods include the first UTC calendar date and exclude the end date.
The adapter passes the last included day to inclusive cash sources. A supplied
security ID must match the expected security for the account and payment date.
For cash without an ID, the account, date and trimmed ticker must identify one
distinct security with expected interest or principal. Both scan and index paths
use this resolution. Unmatched receipts retain their source evidence for review.

## Security Master accounting rate units and disposition

`SecurityMasterAccountingEventService` reads a fixed coupon through the shared
`RateUnitNormalizer` (review D10, slice 4, 2026-11-04): the record's declared
`scheduleConventions.couponRateUnit`, carried on `SecurityFixedIncomeTerms.CouponRateUnit` by
`SecurityMasterAccountingEventSourceAdapter`, then the coupon field's default for
`SecurityFixedIncomeTerms.TermsAssetClass`. An undeclared rate raises a High
`SM_COUPON_RATE_UNIT_UNDECLARED` issue (`SM_COUPON_RATE_OUT_OF_RANGE` outside the declared range or
sign policy) and no accrual or coupon receipt is generated; the retired `> 1 means percent` guess is
gone. Accounting-slice membership comes from the catalog's explicit disposition, so StructuredNote,
which is outside the slice, cannot reach bond posting through its `FixedIncome` taxonomy.

The declared coupon type dispatches through `SecurityEconomicDispositions` (Contracts) under its
accounting-accrual consumer (review A3, 2026-11-25). A structure the table blocks, such as floating
without reset terms, step, inflation-linked, or a type the table does not list, raises that row's
typed High issue (`SM_COUPON_STRUCTURE_UNSUPPORTED` for step, inflation-linked and unlisted
types), and no accrual or receipt is generated. Previously only floating coupons were refused, and other unsupported types could pass
coverage and then accrue zero.

## Reconciliation source lineage

The durable break queue retains successful complete statement comparisons separately from governed
casework. Source lineage is bound to tenant, company, fund profile, fund account, ledger book,
accounting period, institution, source account, mapping and retained matcher/tolerance policy fingerprint. Amounts, dates,
import IDs and row ordinals do not establish lineage. New and aging observations share an occurrence;
a break reappearing after an observed clearing creates another occurrence under the same lineage.
Comparisons require immutable evidence of available internal populations and identical represented population kinds. Old or equally dated successful runs retain a non-comparable receipt without blocking intake or replacing the newer comparison head.
Run receipts and observation metadata commit in the queue's integrity-checked atomic snapshot and
survive restart. Failed, partial, older, ambiguous or differently scoped comparisons cannot clear
prior observations. Source clearing leaves casework disposition, approval and close blockers intact.
Split and merge classifications require a confirmed transaction group from the newer completed run
and unique business subjects from the immediately preceding comparable run. A split links one
statement subject to multiple ledger records. A merge links all proven prior subjects to the same
ledger record. The audit retains the group, compared run, exact amounts, and affected case IDs.

Reviewed bulk execution checks the durable dry-run receipt, authenticated scope and action,
all eligible rows, and their exact versions under the queue mutation lease. Supersession also binds
the successor's version. The lease admits one execution per preview and returns an exact prior
execution receipt on replay. A stale row blocks the entire reviewed batch.

Create, save, and legacy rekey intake enforce the same simulation-provenance gate. Saves cannot
remove a retained non-real mark by changing source labels, and rekeys preserve the strongest
explicit provenance from both records. Create retries compare normalized provenance with the
retained creation payload, so a changed origin conflicts instead of replaying an unmarked case.
New rekeys bind the original admitted request hash in their audit event, preserving exact retries
after restart even when the retained record contributes a stronger provenance mark.

## Purpose

Browser casework uses reviewed versions for single decisions and per-case bulk previews/execution.
The repository checks supplied versions while holding its mutation lease and returns the current
case on conflict. Existing unversioned legacy review/resolve/bulk adapters retain their historical
behavior; they do not provide stale-review protection. Queue/detail API projections expose command
form availability from shared lifecycle validation, while every submitted command is revalidated.

Strategies owns strategy lifecycle, run storage, promotion records, strategy read services, and
strategy-facing reconciliation governance.

## Layer responsibility

This layer should preserve strategy lineage from research through paper validation and promotion review.
Promotion evaluation and designer warnings use operator promotion-review wording while retained
policy outcome names and legacy cell kinds remain compatibility inputs.

## Key folders and files

- `Interfaces/` - strategy lifecycle contracts.
- `Models/` and `Serialization/` - strategy run payloads and serialization support.
- `Promotions/` - promotion evidence and review records.
- `Services/` and `Storage/` - strategy read, persistence, reconciliation governance, and
  promotion support services.
- `Live/` - `LiveTradingEngine`, `LiveStrategyCatalog`, `LiveStrategyRunSession`, the backtest and
  Designer live adapters, and the built-in live strategies.
- `Artifacts/` - `StrategyArtifactRegistry` and `StrategyArtifactDiff`, which back the strategy
  artifacts and version diffs described below.

## Important workflows

The live strategy execution context requires a two-sided uncrossed BBO before exposing a
midpoint. Empty and one-sided replacements do not keep an earlier midpoint available.

### Strategy-run order authority

`LiveStrategyRunSession` submits each order under typed strategy-run authority: the run id and the
run's retained fund account. A run without a fund account (paper only) keeps the untyped path.
`StrategyRunAuthoritySource` gives the OMS read-only access to the run record and its approved live
promotion, so a live order routes only for an active run that an approved live promotion targets.
The OMS asks at preflight and again at dispatch, inside its pre-trade gate. The run record is read
every time; an approved live promotion found for a run is remembered, because promotion history is
append-only, so the promotion file is not re-read for every order. The active live grant also
binds the exact executable artifact, account, expiry, and exposure limits. Dispatch checks the
grant and its withdrawal state. Scoped Designer paper review retains the saved version and
backtest input hashes with a dedicated paper session. A live grant sets no per-run capital budget
or loss limit: per-run limits, including the run loss limit, are follow-up work for the run budget
(`StrategyRunBudget`, PR #4808).

A decision made on a trade or quote also keeps whether other providers agreed with that price: disputed
(with the largest difference), within tolerance, or not compared. The price itself is judged against each
other provider's latest one, because the live comparison may not have reached it yet. It never blocks an order.

Reviewed Designer paper runs observe that prepared session's defensive native portfolio, not
the host's aggregate paper book. Each metrics observation retains one atomic account receipt;
accepted trade or quote marks apply only to its local replay copy. Missing or closed sessions
fail observation rather than falling back to another book. Final metrics are captured after
fill draining and before session closure, and successful completion still requires durable
replay verification. Retained simulated fill handoffs remain distinct from canonical postings.

New scoped Designer backtests retain a `sa1-` strategy artifact before their first run record.
The artifact binds the tenant/company-scoped strategy identity, executable design and execution
realism; the v6 run hash additionally retains the saved draft revision, data snapshot, historical
window, evidence and account. Activation checks the artifact against the current exact scoped
draft and the retained Designer version without dropping the dedicated paper-session controls.
Paper review, the child run and each claimed order carry the same artifact. Missing, altered,
foreign or conflicting identities defer execution. Earlier runs and null-artifact intent hashes
retain their original representation. Simulated Designer evidence remains refused by ordinary
promotion, and paper fills do not gain canonical posting authority. Focused proof:
`ScopedDesignerArtifactTests` and `DesignerPaperRehearsalTests`.

A Designer document may author its own `CostAssumptions` (a cost and fill settings record) and
`RiskLimits` (max position notional, max gross exposure, max daily loss, in USD). Absent, nothing
changes: the backtest uses the chosen or host default preset, and the revision hash, strategy
version and artifact id are byte-for-byte the earlier ones. Present, the backtest prices fills with
the authored costs instead of a preset (naming a preset as well is refused), the limits refuse
entries in the backtest and in paper (exits are always allowed), and both are bound into the
revision hash, the artifact's realism and risk-limit inputs, and the version diff. Paper fills are
priced by the host paper cost model, so authored costs are reported as not applicable in paper.
A host without the scoped Designer store backtests through QuantScript, which can apply neither, so
it refuses a backtest of a design that authors costs or limits instead of running it on defaults.
Limits are checked when an entry is placed, at the decision price; they do not cap a position that
grows in value after entry. The daily-loss anchor is held in memory by the running strategy: a
strategy rebuilt mid-session (host restart, resume sweep) re-anchors at its first observed equity,
so a loss taken earlier in that session is not counted against the limit.
`DesignerAuthoredInputs` owns validation and canonical forms. Focused proof:
`DesignerAuthoredInputsTests` and `StrategyVersionDiffTests`.

### Shared SMA reference and retained comparison

The existing `moving-average-crossover` catalog factory wraps the SDK's shared SMA decision implementation. Explicit `inputMode=bars` and `strategyVersion=sma-crossover-v1` support controlled replay/paper comparisons; omitted mode retains legacy trade input and existing 10/30/10 defaults. Partial and terminal order outcomes maintain one pending intent per symbol. The strategy registry advertises the reference parameters. See [execution workflows](../../docs/engineering/execution-workflows.md).

Use this module for strategy run evidence, promotion lineage, and research-to-paper continuity.
Live-engine shutdown calls `IOrderManagementLifecycle.StopAsync` while its fill subscriptions
remain active, so admitted orders and accounting handoffs drain before strategy consumers stop.
Live and paper metrics retain the worst currency decline and worst percentage decline independently;
Calmar and promotion gates use the percentage maximum even when a later, larger currency loss has a
smaller percentage impact. Backtest metrics use the same convention and include initial capital as
the first equity peak.
Unavailable live-summary XIRR is retained as JSON null and restored to its SDK NaN marker, so terminal
metrics survive durable replay. The exact legacy XIRR string `"NaN"` remains readable, while new writes
use null. Defined positive-infinity outcomes for profit factor and Sortino retain their scoped SDK
named-value contract; unrelated metric and input fields retain strict finite-number handling.
`StrategyRunEntry.FundAccountId` retains the authorized execution account independently of fund
profile and financial-account labels. Promotion copies it to the target, durable scoped runs bind it
in the v5 input hash, and replay and lifecycle updates reject account mutation or removal. Production
callers create scoped runs with `StrategyRunEntry.StartForFundAccount`, passing the authorized account
explicitly; the factory computes the v5 hash together with optional evidence and execution realism.
The established `Start` and `StartWithEvidence` overloads retain their unscoped behavior and CLR
signatures. Advanced direct-constructor callers must supply the account-bound hash or leave the hash
unset for the durable store to compute.
Live launch defers when the retained account is absent or empty. Strategy orders carry the retained
account into the production OMS and its account-scoped W7 readiness gate, including after host restart;
run parameters cannot replace it. Legacy unscoped histories continue to replay without acquiring an
execution account.
Scoped recovery attempts keep the account-bound v5 hash, and live recovery compares the retained
account with the originally approved run before external restart. Restored paused sessions retain
that same account and input hash through explicit resume.
Production `StrategyRunStore` composition replays a versioned, source-generated run snapshot from
the shared Contracts-owned operational case-history port. Start, pause, and stop commands retain
intent before invoking the external strategy, then return a validated Succeeded,
CompletedWithWarnings, Failed, or Blocked receipt with recovery guidance. Transient final-evidence
failures retain a warning and can be reconciled against the already-completed external state without
repeating the action. Lifecycle snapshots retain deterministic input hashes, actors, correlation and
attempt lineage, exception details, approvals, evidence, artifacts, legal transition order, and
monotonic timestamps. Version-two input hashes bind parent-run lineage, portfolio, ledger, audit,
and fund-profile scope as well as datasets, feeds, engines, and ordered parameters; replay accepts
verified legacy hashes only for an explicit one-time upgrade and rejects later scope mutation. The
parameterless store remains an explicit in-memory compatibility seam for
isolated tests; browser and WPF production composition and the desktop fallback use the same
data-root-backed durable history store.

Completed native backtests expose replayed bar counts, verified backfill revisions, and a source-bound
completion fingerprint in Strategy run detail. Research completion records bind the mix in their input
hash. Runs admitted before replay keep their lifecycle input hash and derive the completion fingerprint
from retained results. Run comparison discloses different mixes and unavailable evidence.

Completed run journals now use the content-addressed `JsonlStrategyRunLedgerArchive` under
`DataRoot/strategies/run-ledgers`. The lifecycle snapshot retains the exact SHA-256 and journal
count; an exact run-detail read verifies the archive and replays the ledger invariants before
hydrating it. The final portfolio/account snapshot, including open and disposed lot evidence,
travels with the journal. Research summaries retain counts rather than unbounded journal/lot
collections; full retained histories keep their existing snapshot coverage. Invalid lifecycle
candidates can leave unreferenced immutable files but cannot reserve a run identity or replace
its selected content. Missing or altered selected evidence fails the detail read. The archive
grants no governed-book posting authority and does not replace PostgreSQL journals, period locks,
or reversal/rebook. Focused proof: `StrategyRunLedgerArchiveTests` (restart, retry, tamper,
concurrent writers, rejected candidates and research lot retention).

`LiveStrategyBase` applies the shared F# lifecycle policy and serializes complete asynchronous
operations. Queued commands are evaluated after the prior operation finishes. Warmup must complete
before running, paused starts resume without replacing the retained execution context, and cleanup
must complete before stopped state is exposed. Hook failure or cancellation preserves a fault
reason and requires successful cleanup before restart. `Stopping` is appended to `StrategyStatus`
so existing persisted enum values stay stable. The manager verifies `Running`, `Paused`, or
`Stopped` after the corresponding adapter method returns; a mismatch retains a failed lifecycle
receipt instead of success. Paused resume keeps the same run and attempt through
`StartRequested` → `Resumed`; changing execution mode requires the promotion workflow.
Stopped recovery keeps datasets, feeds, engine, parameters, portfolio/ledger/audit/fund scope,
execution realism, evidence declarations, and the promotion parent, while resetting outcome and
output fields. It retains the original correlation and immediate recovery parent. Live recovery
and resume revalidate retained promotion approval and current routing, override, and breaker
controls. Cleanup after failure or cancellation preserves its original identity and end timestamp.
See `src/Meridian.FSharp.Trading/README.md` for transition semantics.

The live engine and lifecycle manager enforce one active instance per strategy, including launches
with different parameters or execution modes. Controls bind to that instance's exact run ID;
a newer deferred run cannot replace its history. Engine-owned operator stop uses the session's
shutdown path: close outbound order admission, wait (bounded by
`LiveTradingEngineOptions.StopFillDrainTimeout`) until every fill the OMS already accepted for the
run's orders has been admitted to the run's delivery path, drain admitted execution reports, wake
an idle feed, finish callbacks and cleanup, build metrics, and retain a verified completion receipt. The session
records `StopRequested` as `live-trading-engine` after fills drain; the manager delegates to it.
A session that finishes on its own (its live feed ends or the run fails) uses the same bounded
drain before it closes report admission. The session counts fills the engine has admitted for it,
rather than fills it has processed, so the drain works after its event loop exits: an admitted report
is always delivered before the session's inbox completes. Host shutdown suspends runs and does not
drain. A report the engine's report pump cannot admit fails the run with one of three reasons: the run
`closed report admission before the report reached its session` (it arrived after the stop or
self-finish drain), `reached its bounded delivery capacity`, or `retired before the report reached
its session`.
When the engine has already retained `Failed` for an undeliverable fill, the session adopts that
single terminal instead of appending another `Failed` or a recovery warning over it.
Concurrent stop callers share that work; cancellation ends a caller's wait while shutdown continues.
Paused engine sessions resume the same run. New runs launch through the engine after the prior session ends.
The engine records `Activated` after promotion, `Suspended` on host shutdown, and `Recovered`
when an interrupted session restarts. It never appends a second `Started` to the same run.
Host shutdown leaves clean runs open for resume, but cannot downgrade an explicit operator stop.
Startup restores the owned paused run without warmup or market callbacks. Explicit resume
(`POST /api/strategies/{strategyId}/resume?runId=<retained-run-id>`) uses its retained context and
returns a verified receipt; restored strategies warm up only when resumed. A second paused run
waits until the current owner stops before it can acquire the strategy's controls.
Cancellation before activation does not invoke finish or stop hooks on an unstarted strategy.
An operator stop at that stage closes the run's retained stop intent and saves zero-fill metrics;
it does not emit F# facts claiming that the strategy entered or completed its stopping state.
Cleanup failures retain a failed outcome and available metrics. Terminal append failures are checked
for an already committed event before retaining `EvidencePersistenceFailed`; failed cleanup remains
failed even when that warning is also needed. If neither record can be retained, shutdown propagates
the persistence failures rather than claiming completion.
Metrics retained after failed cleanup remain diagnostic evidence and cannot qualify a run for
promotion. Promotion evaluation and approval require successful retained completion; a warning
about missing terminal evidence must be reconciled first. External stopped state alone cannot
reconcile away a retained session failure or cancellation.
Retrying failed external cleanup permits a new session once the strategy is stopped, while the
original session receipt and metrics remain failed diagnostic evidence.

F# `EmittedFacts` are consumed by `StrategyLifecycleFactMapping` as ordered evidence in each retained
snapshot's `LifecycleFacts`. Start/restart/resume request and warmup-entry facts map to `StartRequested`,
warmup-completion/running-entry to `Activated`, `Recovered`, `Resumed`, or legacy `Started`,
pause to `Paused`, stop-request/stopping-entry to
`StopRequested`, successful cleanup to `Completed`, and fault facts to the corresponding failed or
cancelled event. Facts describe the policy verdict associated with that intent or verified outcome;
consumers replay the retained lifecycle events and never execute a fact as a command. The fallback
persistence warning preserves its original facts. Retry the unchanged snapshot so its event identity,
fact order, and append idempotency remain stable. Legacy snapshots have an empty fact list; replay
recognizes unchanged typed retries without rewriting their retained bytes or rolling back the latest
projection, and terminal retries return the original retained receipt. Retry identity includes the
exact retained input hash, account, execution realism, and ordered facts. Unknown or mismatched
facts are rejected. Compatibility tests cover C# enum/F# state names, every bridge
transition, fact mapping, retained ordering, and append retries.

Durable metric snapshots write unavailable XIRR as JSON null and restore the SDK's `NaN` sentinel
on read. The exact legacy XIRR string `"NaN"` remains readable; infinite XIRR values remain invalid.
Profit factor and Sortino preserve their defined positive-infinity outcomes through their scoped
SDK attributes, while unrelated nonfinite metrics remain invalid. General SDK and comparison API
JSON serialization retain the named XIRR marker contract; the null override applies only to durable
strategy snapshots. Durable append APIs report a caller snapshot rejected by a JSON converter as
an invalid `entry` argument before retaining history; the original converter exception is preserved.
Live summary fills remain in `BacktestResult.Fills`; they do not establish completed outcomes for
`TotalTrades`, win rate, or profit factor.

`StrategyRunEntry` retains the W6 Backtest Studio evidence loop: operator acceptance criteria,
retained evidence links, accounting-record references, approval references, paper-validation
lineage, and governed-report references are stored with the run so downstream review surfaces do
not need to infer backtest acceptance from dashboard-only state.
Scoped Covered Call runs are visible only through exact tenant/company repository reads. Their
Backtest-to-Paper checklist is projected from the durable promotion record and exact retained Paper
child lineage, not from eligibility or declaration presence: all four canonical Paper checklist
ids require an operator, audit reference, decision time, keyed source-run evidence, and a same-scope
Paper target whose parent and strategy identities match. Unscoped APIs remain limited to genuinely
legacy, non-Covered-Call records.
Promotion decisions are first-decision-wins per source run and target mode. Sequential retries and
concurrent requests across independent hosts targeting the same JSONL authority reuse the original
approved or rejected record under a cross-process authority lease; a conflicting later transition
cannot create another target, append another decision, or repeat launcher and audit side effects.
An approval is retained and audited before its target becomes runnable. If target persistence fails,
a retry repairs the exact retained target id under the same authority lease, while an unconfirmed
decision write leaves no target for the startup resume sweep to activate.
Completed runs may receive a subsequent append-only walk-forward evidence snapshot when the
snapshot changes only that evidence; durable replay preserves the completed lifecycle state while
allowing paper-to-live promotion to evaluate the newly retained out-of-sample evidence.
`WalkForwardReportService` derives that evidence. The caller names retained backtests of the run's
exact artifact as training and test windows; the service computes the stitched out-of-sample Sharpe,
drawdown and degradation ratio, then retains an append-only `RetainedWalkForwardReport` in
`strategies/walk-forward-reports/reports.jsonl` with a content-derived id. A live promotion resolves
the report again and reads the figures from it. A missing, altered or mismatched report, and evidence
typed before reports existed, are refused. The report measures one fixed revision, not a parameter
search repeated per window, and discloses that along with gaps and unused sibling backtests.
Every promotion also needs the run's retained strategy artifact. Runs recorded without one must be run again.
`LedgerReadService` projects strategy-run trial balance and journal rows with canonical
`LedgerDimensionSetDto` scope for fund, strategy, portfolio, book, account, entity, sleeve,
organization, customer, vendor, project, and `externalGl.*` run-parameter filters so workstation
ledger drill-throughs stay aligned with accounting dimensions instead of a strategy-only scope
vocabulary.
`StrategyRunReadService.GetLedgerSnapshotAsync` applies that run's tenant/company visibility before
replaying an isolated journal snapshot, optionally bounded by an as-of timestamp. The full journal,
account and running-balance endpoints consume that same retained accounting source; a missing
ledger remains unavailable instead of becoming an empty success.
`StrategyRunReadService.GetAttributionPeriodComparisonAsync` compares a run's per-symbol P&L for
one calendar month with the month before (`PeriodComparisonDto`), as the change in cumulative
realized plus unrealized P&L between month ends from the run's daily snapshots. A run without
snapshots, or one that starts after the prior month, is reported as unavailable. Snapshot P&L is
before commissions. A symbol closed mid-month counts its closed lots' realized result, not its last
mark. Commissions (from fills, dated UTC), margin interest, short rebates and cash interest (from the
daily cash flows) are their own lines. The total, Net P&L, is the change in run equity over the
month; what the lines do not explain (dividends, corporate-action cash, rounding) is shown as Other.
Promotion requires an explicitly successful completed lifecycle; an end timestamp and qualifying
metrics on a failed or cancelled attempt never establish eligibility. `PromotionReadiness.isTerminal`
continues to classify terminal lifecycle states independently of eligibility.
Evaluation also reports what a reviewer should weigh, without changing eligibility
(`PromotionService.Disclosures.cs`): fills that used questionable market data, day-end differences
between a backtest's ledger and its portfolio, how many recorded variants the run was chosen from with
its probabilistic and deflated Sharpe, whether the backtest used same-bar fills or charged no costs,
and, for a paper run, fill timing and price differences from its backtest. A paper run also says how its
fills were priced. It records this as `PaperFillPricing` when it activates. An in-process match with no
`PaperTrading:Gateway:MaxObservationAgeSeconds` window needs acknowledging, because its fills can use
quotes of any age, and so does one with `PaperTrading:Gateway:AllowScaffoldMarketFills` on, because a
market order could fill at a placeholder price. Later activations keep the weakest pricing. A run that
was active before without a record stays unrecorded, which also needs acknowledging; a deferral keeps
whether the run was ever active. A paper run also carries its
source backtest's ledger differences, assumptions and variant count into the live decision. Runs with
equal settings count once unless different saved strategy artifacts gave different results. The count
is a minimum, though a rebuild over revised data can add one. Each disclosure's id changes with its
text. `ApprovalBlockers` names
what would refuse the approval whatever the reviewer enters, such as a backtest that recorded no
Evidence Vault reference. References are part of a run's input hash, so the document must be cited when
the run starts; retaining it afterwards does not unblock that run.
An approval that sends `ChecklistReviews` must cover every required item, and one that sends
`AcknowledgedDisclosures` must cover every disclosure that requires it. Both are kept on the promotion
record. A caller that omits either is still accepted, and the record then shows none was given.
Paper-to-live promotion requires the live approval checklist, explicit evidence references for
each live checklist item, and an active `AllowLivePromotion` manual override. The live checklist
includes paper-validation, reconciliation, accounting-record, governed-reporting, governance
sign-off, exception-handling, rollback or kill-switch, audit-retention, and broker execution
reconciliation evidence before a live readiness claim can create a live run. Live evidence
references must use `TOKEN:retained-evidence` rather than bare checklist tokens, and the
`LIVE_OVERRIDE_REVIEWED` reference must name the active manual override id. Required trust freshness
and completeness gates independently block promotion. The trust provider reads the DK1 packet
referenced by the source run's retained evidence and binds the assessment to its run ID and input
hash. The packet's own `promotionSubject` must name that run and hash. The packet must be complete, observed in the past, and unexpired; its default maximum age is
24 hours (`Dk1TrustGateReadinessOptions.PromotionEvidenceMaximumAge`). Missing or mismatched trust
evidence fails closed; an operator-controls snapshot cannot substitute for it. Approved,
checklist-blocked, missing-evidence, invalid-evidence, and execution-control-blocked live promotion
attempts are written to the durable execution audit trail with source run, target mode, required
override kind, checklist count, evidence reference count, and control rejection evidence so
operations review can trace human approval gates even when no live run is created.
A live approval also waits out a solo-operator cooling-off (`PromotionCoolingOffOptions`, section
`Strategies:Promotion:CoolingOff`, `LivePeriod` default one day in hosts, `0` disables, negative or
over 90 days refused at startup). Artifacts are content-addressed and carry no timestamp, so the
revision is first seen at the start of the earliest retained run of the same strategy artifact; until
`LivePeriod` has passed since then, the evaluation carries a `PROMOTION_COOLING_OFF` approval blocker
with the time remaining, the readiness preview blocks the `PROMOTION_COOLING_OFF` gate, and the
approval is refused with `BlockerCode = PROMOTION_COOLING_OFF` and a blocked audit entry. Paper
promotions and retained approved decisions are not affected; a direct construction without options
applies no wait. The evaluation also lists the investment theses the run was researched under
(`Theses`, with each thesis's trial counts and optional expected sign); no gate reads them.
Every approval records an `ExpectedBehaviourEnvelope` on the promotion record
(`PromotionService.ReviewEvidence.cs`): per-trade net return percentiles (FIFO lots, basis points),
hit rate, mean holding period, daily return percentiles, mean daily turnover, commission cost and the
research slippage assumption, with sample sizes. "Daily P&L" is recorded as day-on-day equity
returns in basis points, not currency amounts, so a paper or live run of another size is comparable.
It is read on the test windows of the research run's retained walk-forward report when every window's
test run still resolves with its input hash and retained detail, and otherwise on the research
backtest itself, flagged in-sample (for a paper run, the nearest backtest it descends from with the
same artifact). When the research retained only summary figures (`retainedDetail=summary` with
trimmed fills or snapshots, or a summary-only import) the envelope's basis is `detail-not-retained`
and it holds no figures. A failure to build it records none and never refuses the approval. `StrategyRunReadService.GetExpectedBehaviourAsync` (route
`/api/workstation/runs/{runId}/expected-behaviour`) reads a promoted run against the envelope of the
promotion that created it; a measure with fewer than 20 observations on either side is
`insufficient-sample`, and placement is descriptive, not a significance test. Nothing is placed
against a `detail-not-retained` envelope (`envelope-detail-not-retained`), from the whole-account
figures of an account-bound paper session (`figures-withheld`, the same decision every other read
model applies), or from a realized run that kept only summary figures (`realized-detail-not-retained`).
A `compared` read also returns `RealizedPath`: the run's day-end equity from its first positive-equity
snapshot (cumulative P&L and basis points of that equity), thinned evenly to at most 500 points that
keep the first and last day. It is attached only to the live read and never written into a post-mortem.
The browser Strategy run detail draws it against the envelope's daily percentiles compounded in log
returns and spread by the square root of elapsed days (an illustrative cone, labelled as not a test;
both lines are equity changes, so cash moved in or out shows in them), lists every measure against the
envelope percentiles with sample sizes, and offers retirement with its post-mortem.
`PromotionEvaluationResult` writes `SourceMode`/`TargetMode` by name, as the approval readiness does;
readers still accept the ordinal older hosts wrote.
`StrategyRetirementService` retires a paper or live run (`POST /api/workstation/runs/{runId}/retirement`):
it requires a reason from `Decay`, `Data`, `ExecutionCost`, `Capacity`, `Operator` or `Other` plus
free text, stops an open run through `StrategyLifecycleManager.StopRunAsync` first (which stops
nothing and is refused when the strategy currently holds a different run, so retiring an orphaned
run never halts another; also refused when the stop fails or no lifecycle manager is wired), and
appends one post-mortem per run to `strategies/retirements/retirements.jsonl` with the artifact,
linked theses, the envelope comparison at retirement and the realized figures. A retained
post-mortem marks the run retired: when the store is wired, `PromotionService` adds a `RUN_RETIRED`
approval blocker and readiness gate and refuses the approval (`BlockerCode = RUN_RETIRED`), including
a retry of an earlier approved decision. Retiring a live run revokes the live authorization granted
to it (`StrategyLiveAuthorizationService.RevokeForRunAsync`, reason `Run retired (<code>): <text>`)
before the post-mortem is written, and records it as `RevokedLiveAuthorizationId`; when the
revocation fails nothing is retained (`RevocationFailed`), and retiring an already-retired run
revokes a grant still standing. The live authorization also reads the post-mortems, so a retired run
is refused even if its revocation was never written, and `StrategyLifecycleManager` refuses to resume
or recover a retired run (or a recovery of one). Both fail closed while the retirement store holds a
line that cannot be read. From before its stop until its post-mortem is kept, a retirement holds the
run (`StrategyLifecycleManager.HoldRetirement`), so no lifecycle recovery starts it again in between.
There is no lifecycle "retired" state. Promotion
approval is not yet a segregation-of-duties `SensitiveAction` in
`src/Meridian.Audit/Compliance/ComplianceServices.cs`: adding it would require a second approver and
block solo operation, so the cooling-off stands in for it.

`PromotionEvaluationResult.CrossEngineReproduction` is a reproduction badge read from the latest
`StrategyRunCrossEngineReproduction` retained for the run in `strategies/cross-engine/reproductions.jsonl`
(`JsonlCrossEngineReproductionStore`): `Reproduces` (the reconciliation agreed within its tolerances
under the same declared assumptions), `Differs` (named differences, unexplained ones first, or an engine
run that did not complete) or `NotChecked` (nothing retained, or the store could not be read). It is
evidence only: no eligibility, blocker, readiness gate or decision reads it. A record links a
`CrossEngineReconciliation` to a run id through `CrossEngineReproductionRecords.Create`/`RetainAsync`
in `Meridian.Backtesting.Interop`, which copy the price and cash tolerances `CrossEngineReconciler.Reconcile`
recorded on the reconciliation rather than taking them from the caller; nothing in the host writes one yet, because the interop check runs
synthetic scenarios rather than a strategy run, so every run reads `NotChecked` until a producer exists.
Reconciliation also projects Security Master accounting inputs for Operations Continuity: fixed
coupon accruals, expected journal previews, and factor-schedule principal paydowns are generated
from resolved Security Master economic definitions before ledger/reconciliation gate posture is
reported. Factor-based instruments distinguish missing schedules from stale prior-period factor
evidence so accounting operations can route principal-paydown blockers precisely. The real
Security Master adapter preserves mortgage-backed, asset-backed, and amortizing-loan asset classes
when normalizing economic definitions so factor paydowns stay principal events instead of being
collapsed into generic unsupported instruments.
External-statement input is an optional reconciliation source. When no provider is configured, the
production-safe null source contributes no statement rows; retained reconciliation run storage and
the configured portfolio, ledger, and banking inputs remain authoritative.
Retained reconciliation writes serialize first-observation continuity across workstation processes,
use repository commit order when concurrent runs share one timestamp, and expose a leased latest
snapshot callback for governance decisions. Lease callbacks are non-reentrant and fail fast if they
try to call the same backing repository. Governance holds that lease through its audit append,
rejects impossible break chronology and invalid policy thresholds, repairs a torn final JSONL record
before a durable append, and keeps the established PascalCase JSON evidence-export contract.
Factor rows retain their evidence link and source-content hash, and the Security Master accounting
event service delegates factor math and deterministic event identity to Instruments
`FactorPaydownProjectionService`. Reconciliation run ids no longer participate in factor event
identity; missing factor evidence blocks the expected event instead of producing an unverifiable
posting preview.
For factor-bearing definitions, the production source adapter resolves a single effective Asset
Operations book position by Security Master identity and account, carries its durable id/version,
and fails the factor event closed when that position cannot be resolved. Multiple factor rows advance
their expected position versions sequentially instead of reusing one optimistic-concurrency token.
`GovernanceExceptionService` classifies ledger reconciliation breaks into strategy-governance
exception severities and dashboard projections from this module instead of the Application layer.
The shared reconciliation break queue also enforces v0.18 reviewed-automation boundaries: assistant
or automation-origin commands may assist triage, comments, and evidence gathering, but resolve,
sign-off, dismiss, and privileged reopen paths fail closed with a retained `MaterialActionDenied`
audit event before case state changes.
Break records carry explicit Value, Quantity, and CostBasis comparisons. A source that cannot
provide a measure retains an unavailable reason instead of substituting zero. Governed casework
supports assign, resolve, waive, and supersede dispositions with evidence hashes, independent
approval for material dispositions, successor lineage, idempotency, and append-only audit history.
The file-backed queue exposes a separate startup authority probe for production Reporting
readiness. The probe discards process cache, reloads the retained snapshot, and reruns envelope,
snapshot, audit-chain, and close-scope integrity checks. A failed probe clears the attempted cache
again, so repeated checks remain fail-closed until the durable snapshot is actually repaired; it
does not silently accept the last in-memory state.

`SecurityMasterAccountingEventSourceAdapter` accepts an optional
`ISecurityActualCashActivitySource`. When one is supplied, its rows become the request's
`ActualActivity`, so expected coupons and paydowns are compared with reported cash; without one
the request carries no actual activity and every expected cash event reads as missing, as before.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-STRATEGIES -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W2-PROMO-001` | Paper promotion evidence and operator acceptance |
| `W3-CONT-001` | Research to paper continuity |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
| `W7-LIVE-001` | Live-readiness governance |
| `W10-RECON-001` | Durable break lineage identity and run-over-run break diff |
| `W10-RECON-002` | Break clustering and bulk-resolution activation |
| `W10-RECON-004` | Operator-taught match rules with promotion gate |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-STRATEGIES -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
```

## Change rules

Preserve evidence lineage and avoid breaking promotion compatibility across browser and desktop workstation consumers.

Promotion evidence references (`CHECKLIST_ITEM:retained-evidence`) are read only through
`Promotions/PromotionEvidenceReference`, by the promotion gate here and by the operator readiness
view in `Meridian.Ui.Shared`. Do not add another parser. The format is shared; the rules are not:
the gate also requires the paper matching and cost model versions and evidence retained on the
source run, which the readiness view does not report.

## Related docs

- [`archive/docs/plans/waves-2-4-operator-readiness-addendum.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/waves-2-4-operator-readiness-addendum.md)
- `docs/source/generated/source-roadmap-traceability.md`

The Security Master accounting-event adapter reads classification and factor history from the
economic definition. Dated observations live under `structuredProduct.factorScheduleEntries` and
retain their trustee-report lineage in `structuredProduct.factorScheduleReference`; a contradictory
legacy passthrough cannot supply classification, factors, or missing evidence. Securitized records
without usable typed history remain subject to factor-coverage gates. Historical profile documents
that never produced a structural economic module require governed recovery before factor-dependent
accounting can proceed.

## Run input-quality warnings

The existing replay-provenance projection groups source evidence by exact fill identity, deduplicating trade/cost journals and retaining unknown coverage for an expected fill with missing journal attribution. It reports repaired, gap-filled, low-quality and unassessed dependencies, including paper or legacy runs without source-mix receipts. An assessed empty warning list differs from absent assessment. These warnings identify dependencies and do not invent a monetary P&L allocation.

## Native accounting comparisons

Strategy reconciliation compares the posted ledger at the portfolio snapshot's economic timestamp,
using the existing retained-ledger reader. Account-level position evidence carries decimal native
quantities, retained unit/multiplier, canonical security identity, functional currency and exact
monetary lot basis. Symbols netted across different accounts do not erase long/short coverage.
Current-ticker lookups enrich display references without relabeling retained accounting identity.

`AmountTolerance` preserves its existing relative-fraction meaning (`0.01` means one percent).
`QuantityTolerance` is an absolute native-unit tolerance (default zero); `BasisAmountTolerance` is
absolute functional money (default `0.01`). Existing match/break `Measures` carry typed units,
variance, tolerance and unavailable reasons. Portfolio unrealized P&L is removed from comparisons
with historical-cost net assets. Valued journals without canonical historical cost support are
reported as unavailable rather than compared directly with portfolio acquisition cost; the existing
three-way reconciliation lane supplies atomic canonical lot evidence for its supported books.
An absent account scope, differing identities, currency, native convention or economic cutoff
suppresses both operands and the variance in the single-unit measure. Per-source evidence retains
its original dimensions. Missing coverage cannot appear as a successful native comparison.

Paper metrics capture the optional native accounting source once per observation, retain its
economic cutoff and exact quantities/basis, and limit the receipt to the run's authorized financial
account. The same capture supplies account cash, accounting equity, signed carrying market values
and display positions. Scoped strategy callbacks also receive this account instead of the aggregate
portfolio; a missing requested partition never falls back to another account. Existing broker-live
contexts continue through their established account-validation path.
Only retained same-run acquisition/relief history supplies strategy quantities and basis;
mixed or missing run history stays unavailable. Clearly attributed sibling-run holdings are not
relabeled as this run. Legacy snapshots keep their missing receipt, and no ticker lookup repairs
missing accounting identity. A variation-margin future without a journal position footprint keeps
its ledger-side native measurement unavailable; these reads never invent memo or money journals.

## Period-correct accrual (PR #3757)

`SecurityMasterAccountingEventSourceAdapter` takes an optional `ISecurityTermsValidTimeReader` and
reads the terms valid on the period's last day (`PeriodEnd` is exclusive). When those economics equal
the latest recorded economics, it reads the projection row as before. The adapter also clips the
governing ADR-034 intervals to the period and groups adjacent economically equal versions, preserving
their stream versions. Identifier edits alone do not split accruals.

Accounting owns the decision to use split accruals. Strict historical mode continues to withhold
unsupported previews before computing any comparison. In compatibility mode, a mid-period amendment
retains the period-end accrual and `SM_TERMS_CHANGED_IN_PERIOD` (Medium). If no segment covers the
period end, the current projection remains a flagged fallback and cannot supply a comparison amount.
`ReconciliationRunDetail.AccrualComparisons` is separate evidence for new runs. It never posts,
reopens a period or rewrites a receipt. The economic-only fixed USD CD fixture uses quarterly coupons
declared in percent and 30/360. On $1 million par in January 2041, the prospective January 16 change
gives 15 days at 5% plus 15 at 6%. Rounding once gives $4,583.33 versus $5,000.00 (−$416.67).

A change recorded after its applicable date is treated conservatively as a correction for the
affected period. In compatibility mode, corrections, incomplete or overlapping coverage, intraday
changes and unsupported terms produce `SM_ACCRUAL_COMPARISON_REVIEW` without a comparison amount. Confirm whether the contract
reprices the entire period before considering automatic splitting. Without a valid-time reader the
existing projection-only behavior remains unchanged.

`CrossStrategyExposureReport.IssuerConcentration` carries ADR-033 issuer concentration when the
host composes it.
