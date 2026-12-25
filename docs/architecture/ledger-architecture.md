# Ledger Architecture

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-16

Review scope covers run source selection, bond settlement, registration and extension guidance.

Meridian uses double-entry journals in simulations and in governed accounting. Start with the
question you need to answer. A balanced entry establishes an arithmetic invariant. It cannot
establish that every source event arrived, that a broker settled cash, or that an authorized
posting reached the intended book.

## Why a ledger?

A portfolio snapshot describes holdings at a point in time. A journal explains movements between
snapshots. Compare opening balances, scoped activity and closing balances in the same basis and
currency. Reconcile against external statements and GL imports separately. Preserve unmatched
items for investigation.

## Which journal answers the question

The following diagram shows source selection for a visible run in a scoped workstation read.
The arrows represent reads. No step moves a simulated entry into a posted book.

```mermaid
flowchart TD
    R["Visible run in tenant and company"] --> B{"Backtest?"}
    B -->|Yes| M["Retained simulation ledger if present"]
    B -->|No| P{"Posted source result"}
    P -->|Validated entries| J["Run subset of one posted book"]
    P -->|No source or no match| F{"Nonempty retained journal?"}
    P -->|Conflicting provenance| E["Read error"]
    F -->|Yes| A["Audit evidence only"]
    F -->|No| U["Ledger unavailable"]
```

- **Backtest.** The read service uses the retained metrics ledger. A durable backtest journal
  supports replay and verification. Durability does not grant authority over a financial account.
- **Other scoped runs.** The posted source needs the journal store, tenancy registry and resolved
  ownership. It uses an explicit book or requires a unique Primary book for the account. It never
  sums parallel bases. Entries need trusted, exact run attribution. The source checks period,
  strategy, account and line ownership. Contradictory account IDs or conflicting posted
  provenance can throw. Treat that failure separately from finding no matches.
- **Posted subset.** Even a valid match omits unrelated account activity and may lack opening
  balances. The comparison warning still applies. Use the complete account and book population
  for cash and NAV.
- **Fallback.** Without an authoritative match, a scoped non-backtest summary can still expose
  retained audit lines. The service clears accounting position quantity and monetary basis and
  supplies a coverage failure. An empty private journal cannot prove an empty book.

Follow [Investigate a strategy run](../operators/strategy-run-evidence.md) for cutoff and API
examples. The governing reads are
[ReadRunLedgerAsync](../../src/Meridian.Strategies/Services/StrategyRunReadService.Ledger.cs)
and [PostedStrategyRunLedgerSource](../../src/Meridian.Ui.Shared/Services/PostedStrategyRunLedgerSource.cs).
The [journal store reference](../reference/ledger-journal-store.md) covers durable accounting.

## Package layout

| Assembly | Role |
|----------|------|
| `Meridian.Ledger` | Core double-entry engine — `Ledger`, `ProjectLedgerBook`, `FundLedgerBook`, domain types |
| `Meridian.FSharp.Ledger` | F# validation, reconciliation, and matching-rule engine |
| `Meridian.Strategies` | `LedgerReadService` — converts a ledger to workstation read models |
| `Meridian.Backtesting.Sdk` | `BacktestLedger` / `BacktestJournalEntry` type aliases pointing to `Meridian.Ledger` |

---

## Core types (Meridian.Ledger)

### `Ledger`

The main double-entry bookkeeping object. One `Ledger` instance tracks one strategy run or one financial account. It is **not** injectable as a singleton — the backtesting engine creates one per `RunAsync` call and the result is stored in `StrategyRunEntry.Metrics.Ledger`.

Key operations:

| Method | Description |
|--------|-------------|
| `Post(JournalEntry)` | Validates balance (debits = credits) then appends the entry |
| `PostLines(...)` | Convenience overload: builds and posts a balanced entry in one call |
| `GetBalance(account)` | Net balance applying normal-balance rules (debit-normal for assets/expenses) |
| `GetBalanceAsOf(account, t)` | Point-in-time balance |
| `TrialBalance()` | All account balances as of now |
| `SnapshotAsOf(t)` | Complete account snapshot at a past timestamp |
| `GetJournalEntries(...)` | Filtered journal query (date range, symbol, fill ID, etc.) |

Validation is delegated to `LedgerInterop.ValidateJournalEntry` (F#) before posting.

#### Bound ledgers (`LedgerPolicy`)

`new Ledger(LedgerPolicy policy)` binds a ledger to a chart of accounts and a functional currency.
A bound ledger turns three gaps the unbound ledger tolerates into `LedgerValidationException`s,
raised before anything is mutated:

| Gap | Bound ledger |
|-----|--------------|
| Account not in the chart | Rejected. `IChartOfAccounts.TryGetRegistered` matches the exact registered name, type and canonical symbol/financial-account scope; nothing is inferred from a name, prefix or number. |
| Line without currency | `PostLines` overloads without currency stamp `LedgerPolicy.FunctionalAmount` (functional currency, FX 1). `Post` rejects a line with no currency. |
| Line in another functional currency | Rejected. Foreign transaction currencies are fine when converted into the functional currency. |

`StandardChartOfAccounts` also registers the shared fund, investor, valuation, FX and fixed-asset
accounts. Accounts owned by a fund, investor, broker account or fixed asset are registered only with that owner's id,
and all currencies of `Cash (<ISO code>)` share code `1010` while keeping separate balances. A ledger
bound to this chart therefore accepts those accounts too.

`LedgerPolicy.Trading(currency)` binds `StandardChartOfAccounts`. The backtest engine creates its
run ledger this way. `new Ledger()` (unbound) is **transitional**: fund, partnership,
consolidation, lending and workbench callers still post accounts outside the posting chart and
move to bound ledgers area by area. `JournalEntry` itself does not enforce balance at construction,
because reporting builds dimension-filtered journal slices that deliberately do not balance;
balance is enforced when an entry is posted, and therefore before it is stored.

#### Per-security account keys (SecurityId)

Owner decision 2026-11-25 (Security Master review F2): per-security accounts are keyed by
Security Master `SecurityId`. This covers `Securities`, `Short Securities Payable`,
`Dividend Receivable`, `Accrued Interest Receivable` and `Corporate Action Distribution`.
`LedgerAccount.SecurityId` is the identity. `LedgerAccount.Symbol` keeps the ticker as a display
attribute and does not take part in equality while a SecurityId is present. A ticker rename
therefore keeps one account history.

- **Factories take a `LedgerSecurityKey`.** `LedgerAccounts.Securities(key, financialAccountId)`
  and its siblings have no ticker overload, and `IChartOfAccounts.Resolve(role, account, key)`
  resolves per-security roles. `Resolve(role, account, symbol)` throws for those roles, so a
  ticker-only call cannot post silently.
- **Obtaining the key.** `LedgerSecurityKey.Resolved(securityId, ticker)` is the normal case.
  Posting paths take the SecurityId from:
  - the Security Master posting gate (execution ledger consumer);
  - the posting authority, a pricing mark or a journal event (candidates, valuation, automated
    drafts);
  - the fill (`ExecutionReport.SecurityId`). OMS admission stamps the gate's SecurityId onto
    `OrderRequest.SecurityId`, and the fill processor copies it onto reports that lack it. The
    paper gateway also stamps it from the security definition.
  - `ISecurityResolver.ResolveCanonicalAsync`, used by portfolio openings.
- **Canonical resolution.** The resolver is provider-less and returns a typed `Resolved`,
  `Ambiguous` or `NotFound`. An ambiguous ticker always fails closed.
- **Legacy ticker keys.** `LedgerSecurityKey.Unresolved(ticker)` is the pre-decision ticker key.
  It is used only for Security Master `NotFound` holdings (for example automated drafts without a
  resolved security) and for run-local backtest ledgers (`SimulatedPortfolio.SimulationKey`),
  which are simulations rather than books.
- **Paper positions.** A paper position pins its key when it opens, so a holding never splits
  mid-life.
- **Existing journals keep their keys.** A SecurityId-keyed account never equals a ticker-keyed
  one. Retained-journal verification (`LedgerSecurityKeyMigration.IsRetainedEquivalent`) accepts
  a rebuilt SecurityId line against its retained ticker-keyed form, so replays still verify.
- **Mapping and reclass.** `LedgerSecurityKeyMigration.BuildReportAsync` maps each ticker-keyed
  account to its SecurityId through the canonical resolver and lists ambiguous and unregistered
  tickers. `ProposeReclass` builds a balanced reclass proposal. It is submitted through the
  governed adjustment path for approval and never posts by itself.
- **Tax-lot re-key.** A legacy account that carries open tax lots moves through
  `LedgerSecurityKeyRekeyService` instead. `LedgerFeatureRegistration` registers it as a singleton.
  It resolves only where the durable journal, the atomic tax-lot store and the canonical resolver
  are registered. `PlanAsync` builds the mapping report and returns one
  proposal per lot-carrying legacy account. Accounts without lots (for example a dividend
  receivable) are listed as balance-only, and accounts it cannot move are listed with a reason.
  `ExecuteAsync` takes an approved adjustment and posts one atomic `AccountRekey` batch
  (`V_ledger_086__tax_lot_account_rekey`). The batch appends the reclass and re-keys every open lot
  of the legacy account in place. The reclass has one debit and one credit per book position, each
  dimensioned by the SecurityId and position and moving that position's lot basis, so a holding
  spread over several positions moves in one batch.
  - The store refuses the batch unless all of these hold:
    - the target is the legacy account keyed by SecurityId (`IsRetainedEquivalent`);
    - every listed lot is still open on the legacy account at its reviewed version, quantity and
      basis;
    - each lot's instrument is the target SecurityId, and each lot is in the book position its
      instruction names;
    - the listed lots are every open lot on the legacy account;
    - the reclass amount equals the legacy balance and the lots' open basis;
    - the posting is an approved adjustment with retained mapping evidence.
  - Lots keep their record id, label, acquisition date, basis, acquisition facts, lineage and
    wash-sale links. Relief-policy history is copied to the target key with the same effective
    dates.
  - As-of lot reads rebuild from the current row and its dated quantity mutations, so after the
    re-key a lot's whole history reads under the SecurityId account and nothing reads under the
    legacy key.
  - Lots with no Security Master or book-position identity (pre-canonical lots) are listed under
    `AwaitingBackfill`. They re-key after the governed open-lot backfill attributes them.
  - A lot whose label is already taken on the SecurityId-keyed account is relabeled to its first
    free `{label}~rekey` form. The original and target labels are in the reviewed instruction, and
    the record id is unchanged.
  - The `protect_tax_lot_account_key` trigger allows a lot's account key, and label, to change only
    as the batch's instruction lists that lot.
- **Persistence.** Postgres stores the key in `account_security_id`
  (`V_ledger_085__security_id_account_keys`) on journal legs, tax lots, tax-lot policies, balance
  checkpoint rows and wash-sale deferrals. Account-identity predicates and indexes use
  `coalesce(account_security_id::text, symbol, '')`.
- **Manual journal corrections.** Reversal, rebook and correction-inverse drafts keep each posted
  line's `LedgerAccountSecurityId`; the browser and WPF clients send it back unchanged. A line whose
  account SecurityId disagrees with its instrument is refused. Corrections are never re-keyed, so a
  pre-F2 ticker-keyed entry reverses on its own account.
- **Period trial balance.** `LedgerPeriodTrialBalanceLineDto.SecurityId` carries the key. A renamed
  holding is one row, and SecurityId rows never merge with legacy ticker rows.
- **Readers.** Mark-to-market carrying value reads the SecurityId account plus any legacy ticker
  account for the same ticker until a reclass has moved it. Posted-ledger reconciliation groups
  rows by SecurityId and labels them with the broker symbol for the same security.

Book-scoped chart nodes can carry a stable account code. Resolution validates the exact node,
book, type, and financial scope and retains the chart revision on the posting line. New postings
can carry a line memo separately from the journal description. The posted-journal views and
audit exports expose those fields and transaction and functional currency evidence.

Manual journals, posting-rule candidates and operations close postings attach the reference when the
account is coded and the book's configuration is active. Operations lines name accounts rather than
nodes, so a line whose name matches no account, or more than one, carries no reference. The reference
records the chart as posted: an exact retry keeps the retained one, even if the chart was revised or
the journal predates references. A retry that names a different node or code is still refused.

#### Durable run journals (`Meridian.Storage.Ledger`)

`FileLedgerJournalLog` is an append-only, hash-chained journal of posted entries.

- **Storage.** Records live in a `WriteAheadLog` (`EveryWrite`, `CorruptionMode.Halt`). Each append
  is on disk before it returns: one `O_SYNC` write on Linux, write-through plus fsync elsewhere.
  Record 1 is a header (schema, scope id, functional currency, genesis hash).
- **Chaining.** Each later record stores the entry's exact JSON and
  `SHA-256(previousHash + sequence + entryJson)`.
- **Truncation anchor.** `chain-head.json`, replaced with `AtomicFileWriter` after each append,
  records the latest sequence and hash, so records cut off the end are detected.
- **Verification on open.** Opening re-verifies the chain and re-posts every entry into a ledger
  bound to the header's policy. Any break is an `InvalidDataException` naming the first bad
  record; nothing is skipped.
- **Identity.** Re-appending an identical entry is a no-op; the same id with different content is
  rejected.

`LedgerJournalStream.Attach(ledger, log)` streams a live ledger into a log through a bounded
channel without making posting async. A write failure fails later posts and `CompleteAsync`, so a
run never finishes as if its books were saved.

When `ILedgerJournalLogFactory` is registered (storage composition registers
`FileLedgerJournalLogFactory` under `{StorageRoot}/ledger/journals/{sha256(scope)}`), the backtest
engine journals every run whose request sets `LedgerJournalScopeId`. The native Backtest Studio
engine and the covered-call service set it to the run id. `GET
/api/workstation/runs/{runId}/ledger/integrity` and the MCP tool `get_run_ledger_integrity`
re-verify a run's journal read-only, alongside its writer.

Live and paper strategy runs use the same log, scoped by run id. `LiveRunJournal` posts the opening
capital and one entry per fill with deterministic ids, so a redelivered fill posts once across
restarts. A recovered run continues its log. There are no snapshots: a reopen replays and verifies
the whole chain, because trusting a snapshot would skip that check. See the
[strategy live-run notes](../../src/Meridian.Strategies/README.md).

Hosted native paper sessions keep separate append-only journal batches for opening balances,
fills, settlements, and assessed financing. Each batch binds the session, account, source and
posting purpose. Replay verifies the immutable receipt before acknowledging the source. The daily
paper comparison retains the cash and lot evidence at an exchange-session cutoff.

The chain makes tampering evident; it does not stop someone who can rewrite both the log and its
head. Completed runs are also archived write-once by `JsonlStrategyRunLedgerArchive`.

### `ProjectLedgerBook`

Manages a keyed collection of `Ledger` instances within a single host process. Use it when multiple parallel runs or projects need isolated ledgers but a single lookup point.

```csharp
var book = serviceProvider.GetRequiredService<ProjectLedgerBook>();
var key  = new LedgerBookKey(projectId: "alpha-momentum", runId: runId);
var ledger = book.GetOrCreate(key);
ledger.Post(journalEntry);
```

Registered as a singleton by `LedgerFeatureRegistration`.

### `FundLedgerBook`

A thin wrapper around `ProjectLedgerBook` that provides fund-structure-aware accessors:

```csharp
var fundBook = new FundLedgerBook(book, fundId);
var sleeveLedger = fundBook.SleeveLedger(sleeveId);
```

Useful for fund-of-funds structures where assets, liabilities, and P&L must be tracked per entity/sleeve/vehicle.

### `LedgerAccounts`

A static factory that produces well-known `LedgerAccount` values:

```csharp
var cash      = LedgerAccounts.CashAccount(brokerageAccountId);
var realized  = LedgerAccounts.RealizedGain;
var dividends = LedgerAccounts.DividendIncome;
```

### `ChartOfAccounts`

`ChartOfAccounts` registers customizable colon-delimited account paths such as
`Assets:Cash:Brokerage`, creates missing parent accounts, rejects parent/child account-type
conflicts, and aggregates flat trial-balance balances up the hierarchy. This keeps the core ledger
compatible with fixed built-in accounts while supporting fund-specific chart-of-accounts structures
for reporting and close workflows.

### `LedgerFinancialStatementBuilder`

`LedgerFinancialStatementBuilder` projects a current or point-in-time trial balance into
income-statement rows, balance-sheet rows, net income, ending equity, and an accounting-equation
variance. Totals are computed from the flat trial balance to avoid double-counting parent rollups;
rows use the chart hierarchy for operator-facing statement sections.

`BuildIncomeStatementForPeriod` separately measures revenue and expense activity over
`(periodStart, asOf]`. Opening balances and pure transfers into retained earnings are excluded;
ordinary reversals retain their signed period impact. This result remains meaningful after close.
The existing point-in-time statements keep accumulated unclosed P&L for the balance-sheet equation.
`ExportLedgerAsync` in `Meridian.Storage.Accounting` exports both views through the existing CSV,
XLSX, Parquet and Arrow writers. Its financial summary names period earnings and as-of unclosed
earnings separately, and retains exact decimal text for downstream calculations.

Authoritative PostgreSQL hard close also retains a cumulative balance checkpoint in the same
transaction as the period version, close event and audit record. Checkpoints preserve account and
line-dimension identity, including accounts with zero balances. An as-of balance read combines a
checkpoint with subsequent journal activity, including later backdated entries and earlier
future-dated entries that were outside the checkpoint's time boundary. Reopen retains the original
checkpoint and immutable journals. Checkpoint reads verify their retained close evidence and audit
chain; compatibility stores use full journal hydration. Reports that need individual source lines
continue to capture full journal provenance.

Closed-period trial-balance endpoints also expose `LedgerTrialBalanceReportDto`, which wraps the
same server-derived period rows with locked-period status, debit/credit/net-income totals,
accounting-policy lineage, and a SHA-256 checksum signature. The line-list route remains available
for simple grids, while the report route gives export and audit surfaces a single signed payload.
Closed-period P&L endpoints expose realized revenue/expense net income separately from
accrual-basis adjustment impact, using retained ledger line labels and lineage markers to identify
accrual adjustments while preserving the existing total revenue, expense, and net-income values.

### `LedgerReportPackBuilder`

`LedgerReportPackBuilder` packages point-in-time financial statements into export-ready ledger
artifacts. Every pack built from a `LedgerReportPackRequest` contains:

| Artifact | Content |
| --- | --- |
| `trial-balance.csv`, `income-statement.csv`, `balance-sheet.csv` | Statement rows (the income statement uses period income when the request supplies one) |
| `cash-flow-statement.csv` | Cash-flow lines by category; header only when no cash-flow statement was built |
| `partners-capital-statement.csv` | Beginning capital, contributions, distributions, allocations and ending capital per partner account; header only when none was built |
| `financial-statements.json` | The statements above as one JSON document, with preparer attestations when present |
| `tax-lot-realized-gains.csv` | Per-lot sale date, account scope, relief method, proceeds, cost basis and realized gain or loss; header only when no relief projections were supplied |
| `line-provenance.csv` | Which journal lines support each trial-balance, income-statement and balance-sheet row |
| `gl-detail.csv` | General-ledger journal lines in the pack's scope |
| `pnl-by-strategy-symbol.csv` | Profit and loss attributed by strategy and symbol, excluding closing transfers |
| `manifest.csv` | `ledger-report-pack-manifest-v1`: report, fund and period identity; statement totals and accounting-equation variance; GL-detail line, entry and debit/credit control totals; period-lock evidence when supplied; and the artifact list. Built last |

Four more artifacts are added only when their evidence exists: `statement-controls.json` (the
request carries statement controls), `accounting-preparer-attestations.json` (journals in scope
carry preparer attestations), `canonical-open-lot-evidence.json` (relief used canonical open lots)
and `corporate-action-lot-evidence.json` (corporate-action lot reports were supplied). Header-only
artifacts keep the pack shape stable; an empty file means "nothing supplied", not "zero".

Each artifact carries a SHA-256 checksum. The pack signature is the SHA-256 of the sorted
`name:checksum` lines, plus the generator identity and timestamp, so changing, adding or removing
any artifact changes the signature. The request can carry a matching `LockedAccountingPeriod` so
report manifests preserve period-lock evidence without making the ledger domain responsible for
persistence, workflow approval, or endpoint routing.

### `LedgerReportSchedulePlanner`

`LedgerReportSchedulePlanner` projects governed report schedules into concrete export occurrences.
It is not a second scheduler: nothing in `Meridian.Ledger` runs schedules. Its
`PeriodStartingOn(frequency, periodStart)` method is the single definition of monthly, quarterly,
and annual period boundaries and period ids, and the governed reporting scheduler advances
period-close schedules through it (via `Meridian.Reporting.ReportingSchedulePeriodPlanner`), so the
hosted reporting worker remains the only component that executes schedules.
A `LedgerReportSchedule` captures the fund, report name, monthly/quarterly/annual cadence, first
period start, due-day offset, base currency, requested formats, recipients, and creator evidence.
`LedgerScheduledReportExportPackageBuilder` then binds a signed report pack to one scheduled
occurrence and emits delivery artifacts: a recipient/format manifest for all scheduled exports and
a regulator-facing XML summary when `RegulatoryXml` is requested. The XML artifact carries period,
fund, due-date, signature, and statement-total evidence for downstream reporting tools; full
XBRL/iXBRL taxonomy production remains outside the core ledger kernel.
The planner emits period identifiers, report IDs, as-of timestamps, due timestamps, recipients, and
formats, and each occurrence can create a `LedgerReportPackRequest`. Delivery, permission checks,
artifact storage, and notification remain outside the ledger domain.

### `MultiCurrencyLedgerTranslator`

`MultiCurrencyLedgerTranslator` converts local-currency account balances into a reporting/base
currency using explicit FX rates. Currency comes from account-level configuration or ISO-style
account symbols such as the `EUR` symbol on `LedgerAccounts.CashInCurrency("EUR")`. When carrying
base balances are supplied, it can produce balanced unrealized FX revaluation lines against the
monetary asset or liability account and the scoped unrealized FX gain/loss accounts.

Individual journal legs can now carry currency explicitly rather than relying on symbol inference:
the optional `LedgerEntryCurrency` on `LedgerEntry` records the transaction currency, the original
transaction debit/credit amounts, the functional currency, and the applied FX rate, while the leg's
`Debit`/`Credit` remain the functional (base) amounts the ledger balances and reports on. The detail
is persisted in nullable `journal_legs` columns (migration `V_ledger_026__journal_leg_currency.sql`)
so legacy legs stay currency-blind and back-compatible.

### `MultiCurrencyJournalProjector`

`MultiCurrencyJournalProjector` is **superseded and must not be connected to posting**; the class
carries a `[PostingCalculationNotYetConnected("Superseded, do not connect…")]` marker. It converts
local-currency lines with FX rates to a base currency, rounds each converted line independently to
2 decimals, requires an exact base balance with no rounding line, and drops line dimensions, so it
would reject valid FX journals and lose dimensional scope.

Multi-currency journals post through manual journal workbench drafts instead. Their lines carry the
functional amount plus transaction currency, transaction amount and FX rate, and `LedgerEntry`
rejects a leg more than one functional minor unit (at least one cent) away from transaction amount
times rate. Corrected against `src/Meridian.Ledger/MultiCurrencyJournalProjector.cs` on 2026-12-08.

### `DailyPortfolioPricingProjector`

`DailyPortfolioPricingProjector` applies a fund-specific `DailyPortfolioPricingPolicy` to daily
position marks. Each `DailyPortfolioPriceMark` carries quantity, cost price, mark price, source,
evidence reference, optional account scope, and instrument type so listed close prices, broker
quotes, and OTC model marks keep their audit trail. The projector returns per-position valuation
rows plus balanced fair-value adjustment lines: gains debit the security carrying account and
credit scoped unrealized gain; losses debit scoped unrealized loss and credit the security carrying
account. It does not fetch market data or approve valuation policy; those remain provider,
governance, and workflow responsibilities.

### `FixedIncomeAmortizationProjector`

`FixedIncomeAmortizationProjector` produces balanced journal-line drafts for fixed-income coupon
accrual, discount accretion, and premium amortization. Coupon accrual debits accrued interest
receivable and credits coupon income. Discount accretion increases the carrying-value asset and
credits coupon income. Premium amortization debits coupon income and credits the carrying-value
asset, reducing interest income over the amortization period.

Structured cash flow projections reach this projector only through
`SecurityMasterAmortizationLedgerBridge`, on a scratch ledger, to prepare a recurring-journal draft
(see [Structured cash flow → ledger bridge](#structured-cash-flow--ledger-bridge)). No projection posts
directly to the books.

### `LedgerAccountTaxLotPolicyBook`

`LedgerAccountTaxLotPolicyBook` resolves tax-lot relief policy at the `LedgerAccount` boundary.
It keeps ledger accounting aware of whether a security account should use FIFO, LIFO, HIFO, or
specific-lot identification without adding a dependency from `Meridian.Ledger` back to execution
lot selectors. Execution and front-office lot engines can map the ledger enum to their selector
implementations while report and close workflows retain account-level policy evidence.

### `LedgerTaxLotReliefProjector`

`LedgerTaxLotReliefProjector` applies the resolved account-level relief method to open ledger tax
lots and returns the accounting projection for a sale. FIFO, LIFO, HIFO, and SpecificId all share
the same validation path: the sale quantity must be positive, sale price cannot be negative, and
open lots must cover the requested relief quantity. SpecificId requires explicit lot identifiers
and rejects unknown or duplicate selections.

FIFO, LIFO and HIFO order is defined once, in the F# `LotReliefOrdering`
(`src/Meridian.FSharp.Ledger/LotReliefOrdering.fs`), and shared with `OpenLotReliefService`, paper
positions and backtest portfolios. Lots with a durable identity order by acquisition date, then
ascending lot identity. Simulated lots have identities that are random per run, so they order by exact opening
time instead; the two agree whenever lots were acquired on different dates.

The projector permits partial-lot relief, rounds proceeds, per-lot cost basis and wash-sale
disallowed amounts to **2 decimal places** (half away from zero) whatever the lot currency, debits
scoped cash for proceeds, credits the security carrying account for cost basis, and posts the
realized gain or loss to the scoped gain/loss account. It is intentionally deterministic and
in-memory; persistence and approval remain responsibilities of the storage and workflow layers,
while report packs can export supplied projections for tax-reporting evidence.

The PostgreSQL ledger store now owns the durable inputs for this projection. `ILedgerJournalStore`
persists account-scoped tax-lot policies and open tax lots by ledger book/account, including
FIFO/LIFO/HIFO/SpecificId method, effective-date policy evidence, original/open quantity, unit cost,
currency, optional source journal entry, and evidence reference. The store does not perform relief
selection or approve tax outcomes; application/workflow code must load the policy and open lots,
run the ledger projector, and route the resulting journal through the governed posting path.

### `AutomatedJournalDraftProjector`

`AutomatedJournalDraftProjector` turns normalized recurring/lifecycle events into balanced journal
drafts before approval or durable posting. The first supported event set covers dividend
declarations, dividend receipts, cash-interest credits, corporate-action income, and
corporate-action expenses. It also accrues recurring obligations for management fees, performance
fees, commissions, and withholding taxes by debiting the expense account and crediting a scoped
payable account instead of assuming immediate cash settlement. Drafts include normalized metadata
and optional source-event tags so approval, reconciliation, and reporting flows can trace the
automated journal back to the upstream event.

`AutomatedJournalApproval` is the governed handoff from a projected draft into the ledger. It
records submit, approve, reject, and post transitions with actor, reason, timestamp, and evidence
links. Approval and posting require evidence, rejected drafts cannot be posted, and approved drafts
convert to a `JournalEntry` with stable journal/line identifiers plus audit tags for source event,
approval ID, approval status, and approver. The aggregate posts to the in-memory `Ledger`; durable
storage and operator workflow queues remain application/storage responsibilities.

Direct-lending accrual reversals use the same adjustment discipline. `LoanAccountingProjector`
keeps originating accrual projections limited to open accounting periods, but resolves reversal
projections with `LedgerPostingKindDto.Adjustment` so approved reversals can target soft-closed
periods and then pass through the central ledger posting guard for final approval and period-state
validation.

Direct-lending command persistence is transactionally coupled to ledger journal persistence.
`PostgresDirectLendingCommandService` projects ledger-impacting drawdown, accrual, receipt,
discount/premium amortization, restructuring, and write-off events before calling
`IDirectLendingStateStore.SaveAsync`; the generated loan event id is carried as the ledger
`SourceEventId`. `PostgresDirectLendingStateStore` then appends those `LedgerJournalEntryWrite`
records through `ITransactionalLedgerJournalStore` using the same `NpgsqlConnection` and
serializable `NpgsqlTransaction` as the loan state, event, projection, outbox, and snapshot writes.
If the ledger append fails, the loan event append is not committed.

`DailyAccrualWorker` applies the same period-state discipline before it posts recurring daily
accruals. When the worker can resolve the loan's ledger-book period scope, it calls
`LedgerInterop.CheckPostingDate` for the accrual date as an originating posting. A blocked period
does not fall through to `PostDailyAccrualAsync`; the worker logs the block and upserts a
`LedgerPeriodClose` operator-inbox item in the Accounting workspace with
`/accounting/reconciliation` and `FundReconciliation` navigation so controllers can resolve the
period issue from the normal reconciliation workbench.

### `LockedAccountingPeriodBook`

`LockedAccountingPeriodBook` is the in-memory, book-key-scoped period-lock companion for
`ProjectLedgerBook`. It records immutable `LockedAccountingPeriod` audit facts with period range,
lock owner, lock timestamp, and reason, then guards `Post` and `PostLines` calls before the target
ledger mutates. Locks are scoped by `LedgerBookKey`, so a published actuals period can reject late
May journals while a separate shadow-NAV or scenario ledger remains available for independent
validation. Overlapping locks for the same book are rejected to keep close evidence unambiguous.

`ReopenPeriod` removes a lock only with `PeriodReopenEvidence`. It refuses a reopen dated before its
authorizing approval or before the lock it unwinds, refuses a period that is not locked, and keeps
each reopen in `ReopenHistory` so the lock, the approval and the reopen remain auditable.

### `ShadowNavValidator`

`ShadowNavValidator` compares a published/actual ledger book to an independent shadow-NAV ledger
book at a selected close timestamp. It builds point-in-time financial statements for both books,
uses net assets (`assets - liabilities`) as NAV, and emits account-level variance findings from the
two trial balances. `ShadowNavValidationPolicy` keeps NAV and account tolerances plus reviewer
metadata with the report. When a variance exceeds tolerance, the report can produce a
`ShadowNavOverrideDraft` that carries the policy, reviewer group, variance evidence, and source
ledger keys into the later approval workflow without mutating either book.

### `PartnershipInvestorAccountingProjector`

`PartnershipInvestorAccountingProjector` prepares partnership accounting journal drafts for
management fees, performance fees, high-water marks, and investor capital allocations. Inputs carry
the fund, period, beginning NAV, ending NAV before fees, high-water mark, fee rates, and investor or
feeder/SPV allocation weights. The projector calculates the management fee from beginning NAV,
performance fee from gains above the high-water mark after management fees, allocable profit/loss
after fees, and the updated high-water mark. Output lines are balanced: fee expenses offset fee
payables, profits debit retained earnings and credit investor capital, and losses debit investor
capital and credit retained earnings. This is a deterministic projection for review and posting; it
does not persist the journal or replace accountant-approved waterfall policy configuration.

### `PartnershipWaterfallProjector`

`PartnershipWaterfallProjector` handles tiered partnership distributions after period profit is
known. A `PartnershipWaterfallAllocationInput` carries the fund, period, distributable profit,
investors, and ordered waterfall tiers. Each tier can cap the amount it consumes and split that
tier across one or more investors, enabling preferred-return, catch-up, carried-interest, and
residual distribution structures for master-feeder, SPV, and series accounting. The projection
preserves tier-level allocation evidence, rolls allocations up to investor capital totals, and
emits balanced retained-earnings-to-investor-capital journal lines.

---

## How backtesting posts to the ledger

`SimulatedPortfolio` owns the posting logic. Entries are created for:

| Event | Debit | Credit |
|-------|-------|--------|
| Buy fill | Position account | Cash |
| Sell fill | Cash | Position account + Realized Gain/Loss |
| Commission | Commission Expense | Cash |
| Dividend | Cash | Dividend Income |
| Margin interest | Margin Interest Expense | Cash |
| Corporate action (split/spinoff) | Adjusted position | Contra entry |

All entries are balanced (`Σ debits = Σ credits`) and validated by the F# layer before posting.
The run ledger is bound to `LedgerPolicy.Trading()`, so every account comes from
`StandardChartOfAccounts` and every line carries USD functional-currency detail.

---

## Security Master-driven expected accounting

Security Master is also an accounting rule source for reconciliation and close-readiness checks,
not just an identity lookup. The first production slice lives in
`SecurityMasterAccountingEventService` and generates deterministic expected accounting events from
Security Master terms, accounting rules, positions, optional factor schedules, and optional actual
cash activity.

The shared DTO enum reserves the broader expected-event vocabulary needed for accrual reversal,
premium/discount, maturity, call, dividend, and FX events. The current generated event set is still
intentionally narrow:

| Security Master input | Expected event | Journal preview |
|-----------------------|----------------|-----------------|
| Fixed coupon terms plus par position | `AccrueInterestIncome` | Dr Accrued Interest Receivable / Cr Coupon Income |
| Fixed coupon pay date in period | `ReceiveCashInterest` | Dr Cash / Cr Accrued Interest Receivable |
| Factor reduction for amortizing securities | `RecognizePrincipalPaydown` | Dr Cash / Cr Securities |

Generated events include an `AccrualInputSnapshotDto` and deterministic idempotency key so the same
security, account, period, event type, and source snapshot produce the same event identity. The
service emits `ExpectedJournalPreviewDto` records only; posting remains a separate
operator-approved workflow. Previews are balanced before they are exposed to reconciliation
consumers.

Factor paydowns are calculated at par. A factor reduction from `1.00` to `0.97` on `100,000` par
generates a `3,000` principal expectation regardless of carrying or sale price. Factor-based
securities are treated as schedule-dependent when the Security Master terms explicitly require a
factor schedule, carry a current factor below `1.00`, or report current face below original face.
The supported factor-based fixed-income family now includes bonds, mortgage-backed securities,
asset-backed securities, and loan/amortizing-loan instruments, so MBS/ABS principal reductions use
the same par-based expectation path rather than falling into the unsupported-instrument posture.
The reconciliation issue set flags missing schedules, missing coupon/day-count/payment terms,
missing accounting classification, missing actual cash, amount mismatches, and principal/income
classification mismatches.

`ReconciliationRunService` integrates the accounting-event result through
`ISecurityMasterAccountingEventSourceAdapter`. The workstation service graph registers
`SecurityMasterAccountingEventSourceAdapter`, which builds accounting-event inputs from resolved
portfolio positions first and falls back to resolved ledger trial-balance lines when positions are
not available. The adapter loads the current Security Master economic definition for each resolved
security id, maps coupon/accrual/maturity/factor terms into `SecurityMasterAccountingSecurity`, and
preserves the fund-account scope as the accounting-event account id. Existing runs continue to
reconcile portfolio, ledger, bank, and statement inputs when no Security Master query service or no
resolved economic definitions are available. When the adapter supplies Security Master accounting
inputs, the run detail carries expected accounting events, accrual calculations, balanced journal
previews, and structured Security Master accounting issues alongside the existing matches, breaks,
coverage issues, and classification map.

### Why acquisition cost can differ from cash paid

A bond purchase can reconcile exactly even when the cash movement exceeds clean lot cost.
This synthetic USD example follows the
[settlement tests](../../tests/Meridian.Tests/FinancialOperations/Ledger/BondSettlementConsiderationTests.cs).
The quoted price and purchased accrued interest are both per 100 of current face.

| Component | Calculation | Result |
| --- | --- | ---: |
| Current face | 100,000 original face × 0.80 booked factor | 80,000 |
| Clean acquisition cost | 80,000 ÷ 100 × 101.25 | 81,000.00 |
| Purchased accrued interest | 80,000 ÷ 100 × 1.50 | 1,200.00 |
| Fees | Separate amount in USD | 25.00 |
| Expected cash paid | 81,000.00 + 1,200.00 + 25.00 | 82,225.00 |

The [acquisition receipt](../../src/Meridian.Contracts/FixedIncome/BondSettlementConsideration.cs)
includes fees in `DirtyConsideration`. Keep this distinct from a quoted dirty price per 100.
Apply the factor once. Round the clean and accrued components separately to the currency's
minor-unit precision, with midpoints away from zero. Fees must already fit that precision.
Purchased interest stays separate from lot cost. Without adopted `BondIncome` terms the
acquisition must use the clean amount as lot cost. With adopted terms, eligible direct costs
can enter basis once. In the test, capitalizing 20 of the 25 raises basis to 81,020 and leaves
5 as expense. The cash payment remains 82,225. Expensing all 25 as well would count 20 twice.

An observed amount of 82,224.99 fails the exact cash check. Preserve the break and inspect
the source, settlement date, booked factor and retained terms version. Even an exact match
needs [server verification](../../src/Meridian.FinancialOperations/Ledger/BondSettlementConsiderationService.cs)
against the retained calculation inputs. This receipt alone cannot authorize a journal or lot
change. See [account and book scopes](../domain/account-and-book-scopes.md) before comparing
amounts across books.

## Structured cash flow → ledger bridge

Structured cash flow projections (`StructuredCashFlowProjectionDto`) were historically display-only:
the projection math probed instrument terms by fuzzy JSON key aliases, treated the factor schedule
as a free-text field, logged staleness without enforcing it, and served only the workstation UI. The
cash flow projection path now closes those gaps:

- **Typed term resolution.** `StructuredCashFlowTermsResolver` resolves a security's raw term JSON
  into a strongly typed `StructuredCashFlowTerms` once, up front. All vendor key aliases (for
  example `par` / `originalFace` / `notional`) live in one documented, unit-tested place instead of
  being re-probed inline in the amortization math. The resolver and the shared `SecurityTermReader`
  probing primitives live in `Meridian.Contracts` so both the cash-flow projection (Application) and
  the asset-obligation projection (`AssetObligationProjectionService`, Instruments) resolve
  fixed-income terms through the same code rather than each carrying a private copy of the probing.
- **Typed factor schedule.** The resolver parses a `factorSchedule` array into typed
  `StructuredFactorScheduleEntry` points and seeds outstanding balance from the factor in effect on
  the projection date (`StructuredCashFlowTerms.FactorAsOf`), falling back to the scalar current
  factor. The typed schedule is surfaced on the projection DTO rather than remaining free text.
- **Staleness as a gate.** Each projection carries a typed `StructuredCashFlowStaleness` status
  computed from the source's last-updated timestamp. The status is advisory for UI display (stale
  projections are still returned, but flagged) and a hard gate for posting.
- **Ledger wiring.** One bridge remains. The recurring fixed-income accrual calculation
  (`FixedIncomeAccrualCalculation`) runs `SecurityMasterAmortizationLedgerBridge` against a scratch
  ledger and turns the result into a journal draft: coupon accrual, plus premium or discount
  amortization when the position's lots are supplied. The draft then needs the ordinary approval and
  posting steps. Principal paydowns are not drafted this way, because they arrive as cash activity.
  The bridge first consults `StructuredCashFlowLedgerGate`, so a stale source or a rate-shocked
  what-if scenario cannot reach a draft. In order, the gate refuses a projection
  that carries its own `BlockedReason`; one generated from declared schedule conventions (it
  carries `ScheduleEvidence`, ADR-025), until journal identity keys on schedule period identity and
  calendar evidence retention is decided, because journal ids key on payment dates, which a
  calendar change moves; a normalized per-100 schedule; a source whose freshness is unknown or
  stale; and any scenario other than base.
- **Retired path.** The earlier direct bridge, `StructuredCashFlowLedgerBridge`, and its
  `BuildLedgerPostingsAsync` entry point were removed. `PostingCalculationConnectionTests` fails if
  either returns, so do not build on references to them in older records.

## Operations continuity workflow

`OperationsContinuityWorkflow` is the Financial Operations aggregate for the account-period
operations lane. It is scoped to a fund account, accounting period, optional Security Master
snapshot, and broker/custodian/bank source. The workflow models broker intake, Security Master,
ledger posting, reconciliation, and approval as explicit gates. UI clients consume the derived
status from `IOperationsStatusDerivationService`; they must not infer close readiness from local
component state.

The implemented continuity slice provides:

| Component | Responsibility |
|-----------|----------------|
| `OperationsContinuityWorkflowService` | Financial Operations command-driven workflow transitions, optimistic version checks, audit writes, DTO projection |
| `IOperationsContinuityRepository` | Financial Operations workflow snapshot persistence; file-backed by default, or PostgreSQL-backed through `PostgresOperationsContinuityStore` when `MERIDIAN_LEDGER_CONNECTION_STRING` is configured |
| `IOperationsWorkflowAuditStore` | Append-only audit timeline with previous/current SHA-256 hash chaining |
| `PostgresOperationsContinuityStore` | Financial Operations PostgreSQL implementation of `IOperationsContinuityRepository`, `IOperationsWorkflowAuditStore`, and `IOperationsContinuityTransactionalCommitStore`; successful ledger posts share the ledger journal transaction |
| `IOperationsContinuityTransactionalCommitStore` | Strict-atomicity commit seam for successful ledger posting: append journal, append workflow audit, and save workflow snapshot in one persistence boundary |
| `OperationsStatusDerivationService` | Financial Operations deterministic server-side overall status derivation from gate/sub-state posture |
| `Meridian.Contracts.Workstation` operations DTOs | Shared browser/WPF read and command contracts |

Every implemented transition writes an audit record before the workflow snapshot is saved. Audit
records include actor, rationale, correlation id, evidence references, previous hash, and current
hash. Broker import is intentionally separate from normalization. Ledger drafting is intentionally
separate from posting: validation can mark a journal preview ready, but reconciliation requires the
explicit `ledger/post` command with a durable ledger batch reference.

Approval submission is also guarded by the application service and aggregate, not by workstation
clients. The `approval/submit` command now requires reviewer, rationale, and report-pack metadata,
and it refuses submission until broker intake, Security Master, and ledger posting gates have
passed and reconciliation has reached a completed or reviewable posture. Rejected approval
submissions return structured blockers and do not append audit records or mutate the workflow
snapshot.
Once a report pack is marked ready through gate posture, submit, approve, and close commands must
reference that same report-pack id; mismatches return `REPORT_PACK_ID_MISMATCH` without appending
an audit event or mutating the workflow snapshot.
Approval decisions must also come from the reviewer assigned during `approval/submit`.
The shared workstation approve/reject endpoints replace body-supplied reviewer values with the
authenticated operator before calling the application service; mismatched decision reviewers return
`APPROVAL_REVIEWER_MISMATCH` without appending an audit event or mutating the workflow snapshot.
The close command also verifies the existing audit timeline before it appends `workflow-closed`.
If the timeline is missing or any previous/current hash link fails canonical verification, close
returns `AUDIT_CHAIN_MISSING` or `AUDIT_CHAIN_INVALID` on the Approval gate without appending a new
audit event or mutating the workflow snapshot.
When gate posture reports that a report pack exists but is not ready, the aggregate projects a
`REPORT_PACK_NOT_READY` blocker onto the Approval gate with the linked evidence. That keeps
approval and close guidance server-derived for both browser and WPF desktop clients.

The reconciliation command can carry Security Master coverage issue counts, Security Master
accounting issue counts, expected-event counts, and journal-preview counts directly from
reconciliation output. `OperationsContinuityWorkflow` applies those counts to the Security Master
gate during the reconciliation transition, so unresolved Security Master coverage or
accounting-term problems block the close lane without requiring UI-side status derivation.
`OperationsContinuityReconciliationBridge` also preserves the underlying Security Master coverage
and accounting issue rows as workflow break cases, using stable issue codes such as
`SM_RECON_SECURITY_UNRESOLVED`, `ACCRUAL_AMOUNT_MISMATCH`, and
`FACTOR_PAYDOWN_AMOUNT_MISMATCH`. That gives browser and WPF desktop clients the same
server-authored blocker detail behind the aggregate counts.
Security Master override approval metadata is governed server-side as well: override approvals must
carry rationale, policy reference, and an expiration that is not already expired; stale approvals
return `SM_OVERRIDE_APPROVAL_EXPIRED` without appending an audit record or mutating the workflow.
The shared `OperationsWorkflowContractMatrix` also publishes the production blocker and issue code
vocabulary for broker intake, Security Master accounting coverage, accrual reconciliation, factor
paydowns, ledger posting, reconciliation evidence, approval, and close blockers. It also publishes
the audit-event vocabulary, including `ledger-posting-blocked`, so browser and WPF clients can map
timeline rows without local string catalogs. Security Master
accounting event generation distinguishes a missing factor schedule from a stale prior-period
factor source so the continuity gate can route factor-paydown remediation without UI-side
classification.

For successful postings, `OperationsLedgerPostRequestDto` now carries an
`OperationsLedgerJournalCandidateDto`. The application service converts that candidate into a
`LedgerJournalEntryWrite`. The candidate must carry a durable command id, an idempotency key, and
Security Master provenance (`SecurityId` plus a provenance string) before the service will append it
to the ledger journal; missing values return structured ledger-gate blockers without appending an
audit event or mutating the workflow snapshot. When an `IOperationsContinuityTransactionalCommitStore` is registered,
the service commits the journal append, workflow audit append, and workflow snapshot save through
that single commit seam. Production hosts enable the PostgreSQL path with
`MERIDIAN_LEDGER_CONNECTION_STRING`; `LedgerStartup` runs ledger migrations and registers
`PostgresOperationsContinuityStore` for workflow snapshots, audit timeline reads, and transactional
ledger-post commits. The same store commits workflow start by inserting the initial snapshot and
first audit event in one PostgreSQL transaction, which preserves the audit table's workflow foreign
key without weakening file-backed audit-first behavior. The live integration fixture
`OperationsContinuityPostgresRoundTripTests` can use either `MERIDIAN_LEDGER_CONNECTION_STRING` or
Testcontainers PostgreSQL to prove the workflow snapshot, audit hash chain, and durable journal
append round-trip through one migrated schema. When the transactional store is not registered, the workstation file-backed
mode keeps the split persistence path: await `ILedgerJournalStore.AppendAsync`, append audit, then
save the workflow snapshot. If no ledger store or transactional commit store is registered, or the
candidate is missing or invalid, the command returns a structured validation failure and does not
advance the workflow. Requests that fail posting posture checks such as closed period, duplicate
candidate, missing batch id, or missing posting kind still update the workflow to a blocked ledger
gate with a `ledger-posting-blocked` audit event and do not append a journal candidate. If no
durable journal store or transactional commit store is registered, the command follows the same
blocked-audit path instead of silently failing outside the workflow timeline.

The command path now covers start, broker import, broker normalization, Security Master resolution,
governed Security Master override approval, ledger draft, ledger validation, ledger posting,
reconciliation run, break resolution, approval submit, approval approve/reject, close, and governed
reopen. Posting is blocked without Security Master resolution or approved override, a validated
journal draft, an open period posture, a posting kind, and a non-duplicate posting candidate.
Once a workflow is closed, mutation commands are rejected before command-specific preconditions are
evaluated; only the governed reopen command can transition the workflow back into active
reconciliation.

---

## F# validation and reconciliation layer (Meridian.FSharp.Ledger)

### JournalValidation

`LedgerInterop.ValidateJournalEntry` runs before every `Post` call and enforces:

- Debit/credit balance within 0.000001 tolerance
- At least one line, and a non-blank entry description that every line repeats exactly
- At most one functional currency across lines that declare one (legacy currency-blind lines remain
  accepted)
- Every line references the journal entry it is posted under
- Journal entry ID uniqueness within the ledger
- Ledger entry ID uniqueness
- Consistent timestamps across all lines in an entry

`Ledger` and `JournalEntry` additionally require transaction-currency balance when every line
declares the same single transaction currency.

### AccrualTypes

`LedgerInterop.ValidateAccrualEntry` and `BuildAccrualSummary` keep direct-lending accrual inputs
deterministic before they are projected into journals. The kernel validates required loan/source
event lineage, currency, period-slice dates, non-negative interest/fee/penalty amounts, and
aggregate version, then summarizes valid entries by loan, reporting period, and normalized
currency.

### Accounting-period rules

`PeriodRules` in `PeriodManagement.fs` decides whether an entry may post to a period, which close steps
are allowed (open to soft-closed to hard-closed), and when a period can be reopened. A soft-closed
period takes only closing entries and approved adjustments; a hard-closed period takes nothing.

`LedgerPeriodPostingGuard` applies the decision when an entry is stored. The posting candidate service
and loan accounting use the same rules for their earlier checks, but give closing entries no
soft-close exception. Period close, governed reopen, and the daily accrual check use them too.
Approval evidence, error messages, locking, and storage stay in C#.

### Workflow transitions

`WorkflowTransitions.fs` holds which step may follow which for journal approvals, ledger report packs, operator report packs and corporate-action cases. An unknown state has no legal step. `WorkflowTransitionVocabularyTests` fails when a C# state is added or renamed without updating its table.

The ledger and operator report-pack lifecycles are separate on purpose: only the ledger one can archive a pack at any stage or restate it more than once, and only the operator one has review, rejection and return to draft. Roles, evidence, stored-conflict checks and persistence stay in C#. Reconciliation cases use `ReconciliationCaseWorkflow.fs`.

### Reconciliation

`Reconciliation.reconcilePayment` and `Reconciliation.reconcileEventStream` compare projected cash flows to actual `CashLedgerEvent` values:

```fsharp
let results = Reconciliation.reconcileEventStream 0 projectedFlows events
```

Each `ReconciliationResult` carries a `ReconciliationStatus`:

| Status | Meaning |
|--------|---------|
| `Matched` | Amount and timing agree within tolerance |
| `UnderPaid` | Actual < expected |
| `OverPaid` | Actual > expected |
| `CurrencyMismatch` | Currencies differ |
| `TimingMismatch` | Settlement outside the tolerance window |
| `MissingActual` | Expected flow has no corresponding event |

### Shared matching decisions (ReconciliationMatching)

`ReconciliationMatchKernel` in `Meridian.FinancialOperations` calls the F# `ReconciliationMatching` for two decisions used by both matching engines, bank activity and book receipts:

- `SelectAssignment` walks pairs ordered best-first and takes each one whose members are all still free.
- `FindSplit` finds two or more same-sign amounts that add up to a target: smallest difference first, then fewest legs, then lowest ids. A unique search reports a second qualifying split, or too many candidates, as ambiguous.

### Cross-source matching (SnapshotMatching)

`ReconciliationMatchingEngine` compares positions and cash from several sources. The F# `SnapshotMatching` decides which rows match, in this order: exact, scored pairs within tolerance, splits, then (cash only) shared references as a hint. Rows of one source never match each other, and the first tolerance that allows a pair governs it.

- Position score: quantity 50%, market value 30%, price 20%, each as a share of its tolerance. Lower is better.
- Cash score: amount 70%, posting time 30%, less 0.2 when the rows share a reference. A settlement window of a day or longer also counts business days.

`ReconciliationMatchingEngine` supplies the rows and the calendar, and records matches, breaks and evidence.

### Statement matching (StatementMatching)

`StatementMatchingEngine` compares a broker statement with internal positions, cash and ledger transactions. The F# `StatementMatching` decides every match. Each stage only sees rows that earlier stages left:

1. Exact.
2. Configured tolerance rules in order. Without a profile, one set of limits applies instead.
3. Candidates that need operator review.

Positions and cash take the closest pair first. A position whose stated market value cannot be compared, for example without an FX rate, can only be a candidate when the internal position states a market value. When it states none, there was nothing to compare and the position matches on quantity. Settlement windows of a day or more and the candidate trade-date window count business days when the engine supplies a calendar (the statement workflow uses the weekends-only calendar so replay stays deterministic); matcher revision v6 and earlier measured calendar days and replay that way. Transactions differ:

- Transactions outside the statement window are not compared.
- Rows sharing an external ID are compared only with each other. A repeated ID goes to review.
- Other transactions match on economics, as pairs and then as splits of up to four rows. Ties are never broken: all rows involved go to review as one item.

`ReconciliationMatchingEngine` differs here: it picks the best of several equal splits.

`StatementMatchingEngine` supplies the rows and writes rule IDs, break codes, evidence and explanations. `PositionTolerance`, `CashTolerance` and `TransactionTolerance` are the single definition of the tolerance rules both engines use.

### Matching rules (ReconciliationRules)

`ReconciliationRules.apply` evaluates a single `MatchingRule` against a `MatchCandidate`:

```fsharp
let outcome = ReconciliationRules.apply MatchingRule.``default`` candidate
// FullMatch 0.99m | PartialMatch(0.85m, "Timing drift 1 day(s)") | NoMatch(AmountBreak(...))
```

`ReconciliationRules.classifyBreaks` converts all non-matching candidates into `BreakRecord` values with severity (`Critical`, `High`, `Medium`, `Low`, `Info`).

Two predefined rules are provided:

| Rule | Amount tolerance | Timing tolerance | Partial match |
|------|-----------------|-----------------|---------------|
| `MatchingRule.default` | 1 % | 2 days | No |
| `MatchingRule.strict` | 0 % | 0 days | No |

### Portfolio ↔ ledger reconciliation

`LedgerInterop.ReconcilePortfolioLedgerChecks` compares portfolio-level aggregates (cash, equity, positions) to their ledger counterparts and produces `PortfolioLedgerCheckResult` records. Categories include `matched`, `amount_mismatch`, `missing_ledger_coverage`, `missing_portfolio_coverage`, `classification_gap`, `timing_mismatch`, `partial_match`, and `missing_data`. A check only classifies as `matched` when every value both sides supplied was actually compared and agreed; one-sided amount evidence classifies as `partial_match`, `timing_mismatch`, or `missing_data` (never a full match).

Portfolio ↔ ledger checks are evaluated directly inside the F# kernel rather than being coerced through the day-based cash-flow matching rules. This keeps `MaxAsOfDriftMinutes` minute-granular, preserves `partial_match` as an explicit status/category at the interop boundary, and ensures the severity exposed to workstation/governance consumers comes from the F# classification result instead of being recomputed in C#.

---

## REST API

Run reads and operations continuity use separate workstation routes. The run summary, trial balance and journal accept an optional `asOf` timestamp.

| Route | Description |
|-------|-------------|
| `GET /api/workstation/runs/{runId}/ledger` | Scoped `LedgerSummary` when available |
| `GET /api/workstation/runs/{runId}/continuity` | Shared run-centered continuity drill-in that bundles portfolio, ledger, cash-flow, reconciliation, and lineage context |
| `GET /api/workstation/runs/{runId}/ledger/trial-balance` | Trial balance lines, optionally filtered by `?accountType=Asset` |
| `GET /api/workstation/runs/{runId}/ledger/journal` | Journal entries, optionally filtered by `?from=…&to=…` |
| `GET /api/workstation/operations/continuity` | Fund-account/period operations workflow summaries, optionally filtered by `fundAccountId`, `periodId`, and derived `status` |
| `POST /api/workstation/operations/continuity` | Starts an operations continuity workflow and writes the first audit event |
| `GET /api/workstation/operations/continuity/{workflowId}` | Workflow detail with gates, timeline, blockers, evidence links, and next actions |
| `GET /api/workstation/operations/continuity/{workflowId}/timeline` | Append-only audit timeline for explainability |
| `POST /api/workstation/operations/continuity/{workflowId}/broker/import` | Records broker/custodian/bank import progress with expected-version enforcement |
| `POST /api/workstation/operations/continuity/{workflowId}/broker/normalize` | Records normalized external activity before Security Master resolution |
| `POST /api/workstation/operations/continuity/{workflowId}/security-master/resolve` | Updates Security Master resolution and accounting-term blockers |
| `POST /api/workstation/operations/continuity/{workflowId}/security-master/overrides/{overrideId}/approve` | Requires override approver, rationale, policy, non-expired expiration, and audit metadata |
| `POST /api/workstation/operations/continuity/{workflowId}/ledger/draft` | Creates a ledger journal preview without committing it |
| `POST /api/workstation/operations/continuity/{workflowId}/ledger/validate` | Validates balanced journal draft and period posture |
| `POST /api/workstation/operations/continuity/{workflowId}/ledger/post` | Appends a supplied journal candidate through the ledger journal store, then marks the validated ledger gate posted with a durable batch reference; with PostgreSQL Operations Continuity enabled, the journal append, audit append, and workflow snapshot save share one transaction |
| `POST /api/workstation/operations/continuity/{workflowId}/reconciliation/run` | Runs expected-vs-actual reconciliation after ledger posting |
| `POST /api/workstation/operations/continuity/{workflowId}/reconciliation/breaks/{breakId}/resolve` | Resolves or dismisses a break with rationale and evidence |
| `POST /api/workstation/operations/continuity/{workflowId}/approval/submit` | Submits a clean workflow for reviewer approval with report-pack evidence |
| `POST /api/workstation/operations/continuity/{workflowId}/approval/approve` | Records approval decision metadata and marks close readiness |
| `POST /api/workstation/operations/continuity/{workflowId}/approval/reject` | Routes rejected workflows back to ledger draft or reconciliation based on reason code |
| `POST /api/workstation/operations/continuity/{workflowId}/close` | Closes the approved workflow when all gates pass |
| `POST /api/workstation/operations/continuity/{workflowId}/reopen` | Reopens a closed workflow only with governed admin and incident metadata |

Ledger book, period, and closed-period reporting endpoints are exposed under `/api/ledger/`:

| Route | Description |
|-------|-------------|
| `GET /api/ledger/books` | Lists ledger books with optional fund, node, and accounting-basis filters |
| `POST /api/ledger/books` | Creates or returns the ledger book for a fund-structure node and accounting basis |
| `GET /api/ledger/periods` | Lists accounting periods with optional book, fund, node, status, open-only, and accounting-basis filters |
| `POST /api/ledger/periods` | Creates a period scoped to a ledger book |
| `POST /api/ledger/periods/{periodId}/close` | Performs soft-close or hard-close, computes close summary, and contributes a FundReconciliation operator-inbox work item |
| `GET /api/ledger/periods/{periodId}/trial-balance` | Returns closed-period trial-balance rows with accounting-basis and policy metadata |
| `GET /api/ledger/periods/{periodId}/pnl-summary` | Returns closed-period revenue, expense, net-income, prior-period variance, open-break count, and signoff posture |
| `GET /api/ledger/reports/trial-balance` | Returns cross-period closed-period trial-balance rows filtered by book, fund, node, accounting basis, and date range |
| `GET /api/ledger/reports/pnl-summary` | Returns cross-period closed-period revenue, expense, net-income totals, and per-period P&L summaries |

These endpoints are implemented in `WorkstationEndpoints.cs` and `LedgerEndpoints.cs`, then map to route constants in `UiApiRoutes`.

---

## Dependency injection

| Registration owner | Singleton services and boundary |
| --- | --- |
| [LedgerFeatureRegistration](../../src/Meridian.Application/Composition/Features/LedgerFeatureRegistration.cs) | `ProjectLedgerBook` groups in-process ledgers. Resolving it does not select a durable book. |
| [StorageFeatureRegistration](../../src/Meridian.Application/Composition/Features/StorageFeatureRegistration.cs) | Registers the file journal log factory. With `MERIDIAN_LEDGER_CONNECTION_STRING` configured, registers the PostgreSQL journal store, tenancy registry and operations continuity store. |
| [WorkstationServiceCollectionExtensions](../../src/Meridian.Ui.Shared/Services/WorkstationServiceCollectionExtensions.cs) | Uses `TryAddSingleton` for `LedgerReadService` and the posted run source. The source can exist without the durable dependencies needed to select posted entries. |

Check migrations and store readiness separately before relying on durable records. See
[PostgreSQL schema control](../engineering/README.md#postgresql-schema-control) and
[coordinated recovery](../operators/failover-and-recovery.md).

## Extending the ledger

For an isolated simulation, follow
[SimulatedPortfolio.PostFillLedgerEntries](../../src/Meridian.Backtesting/Portfolio/SimulatedPortfolio.cs).
The three-argument [Ledger.PostLines](../../src/Meridian.Ledger/Ledger.cs) overload takes a
`DateTimeOffset`, description and list of `(LedgerAccount account, decimal debit, decimal credit)`
tuples, in that order. Use the bound policy's accounts and functional currency where applicable.
`Post` calls the F# validator with the existing journal and line IDs, checks currency balance
and enforces any bound policy before updating indexes. Duplicate IDs and duplicate economic
events are different problems.

For financial-account activity, use the governed posting workflow. Check authorization, book,
period, source identity, approvals, idempotency and any coupled lot changes at the durable
boundary. A successful local call cannot serve as a posting receipt. See
[posting and close authorization](../reference/ledger-posting-close-api-authorization.md).
