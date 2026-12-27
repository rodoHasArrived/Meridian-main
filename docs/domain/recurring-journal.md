# Recurring Journal

**Status:** active guidance
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-24

A recurring journal schedules a versioned, balanced journal template for a cadence and an exact
tenant, company, fund profile, ledger book, entity and currency. Each effective date identifies one
logical occurrence. That occurrence owns one retained approval draft and its source evidence;
neither a worker restart nor a later definition version creates another draft for the same occurrence.

## Definitions, claims and evidence

`RecurringJournalSchedule` remains the pure calendar primitive. Financial Operations owns
`RecurringScheduleDefinition`, `RecurringTemplateDefinition`, `RecurringOccurrenceRecord` and
`IRecurringJournalStore`. A retained claim copies the full schedule, template, parameters,
dimensions, ownership and source references, including their exact versions and content digests.
Schedule and template versions are part of the claim's provenance, not part of its logical identity.

Every store serializes writers with an exclusive lease across claim, intake and completion. Hosts
with a ledger database use `PostgresRecurringJournalStore`, whose lease is a PostgreSQL advisory lock
held for the whole session, so runners on separate processes and hosts share one authority. Hosts
without one use `FileRecurringJournalStore`, whose lease is an OS-exclusive file lock. Both retain the
same hashed document through the shared `RecurringJournalDocumentSession`. Each store writes every
state transition before returning. A stopped process releases the lease; a new
runner resumes the claim and asks the existing journal-intake path for the same deterministic draft.
The existing workbench retains draft and audit recovery independently, so interruption after draft
save does not authorize a second draft. A previously completed occurrence whose draft has been lost
blocks until retained draft state is restored.

Every source reference must identify retained evidence, its location, source system, kind, retaining
actor, retention time and a canonical content digest or source version. The draft retains a digest
of its complete recurring provenance. The workbench preserves this provenance during resave and
requires its source references at validation, submission and subsequent lifecycle boundaries.
Retained evidence metadata identifies the source; it does not independently certify source bytes.
Submission and lifecycle commands also acquire the recurring registry lease and compare the draft
with the retained occurrence and active definitions. Missing or corrupt registry state and definition
drift block these commands, including retries of a previously retained command.

## Human approval and locked periods

`AutomatedJournalScheduledWorker` calls `RecurringJournalRunner`, which uses
`AutomatedJournalDraftIntakeService` to enter the existing manual journal workbench. The worker
does not submit, approve or post. Browser and WPF queues consume the same
`RecurringJournalQueueDto`, including exact versions, source references, current approval status,
blockers, period lock owner and governed reopen route.

The PostgreSQL ledger is the authoritative period store. Before intake the runner resolves fund
ownership, book currency, active tenant-owned entity/account membership from retained fund structure,
and exactly one covering period. Missing, inconsistent or unavailable
authority blocks generation. A closed period retains its close actor and points operators to the
existing Accounting Close reopen workflow. Reopening a period requires that workflow's evidence
and authorization; retrying an occurrence cannot reopen it. A later period version never rewrites
the period evidence retained when the draft was created.

## Calculated journals

A template either defines fixed lines or names a posting calculation (`calculation.kind`, with
optional string `inputs`). A calculated template has no lines; the runner asks the registered
calculation for them when the occurrence first becomes a draft. Numeric terms stay in the
schedule's parameters, so a rate or high-water-mark change is a new schedule version. The draft is
an ordinary recurring draft: same occurrence identity, source evidence, approval and posting
flow. Its memo states the inputs the amount came from.

| Kind | Reads | Schedule terms and template inputs |
| --- | --- | --- |
| `management-fee-accrual` | Ledger net assets at the close of the day before the accrual window | `annualRate`, `yearBasisDays`; optional input `accrueFrom` |
| `performance-fee-accrual` | Ledger net assets at the close of the mark date plus net income since (capital movements excluded), and the performance fee expense booked since the mark | `performanceFeeRate`, `highWaterMark`, `highWaterMarkDate` (yyyyMMdd), `hurdleAmount`, `crystallize` (0 or 1); optional `hurdleRate` (annual, simple, on the mark) with `yearBasisDays`, and `openingBalanceDate` (yyyyMMdd) when the books start after the mark date. See [Performance fee marks](#performance-fee-marks) for how a crystallization moves the mark. |
| `fund-expense-accrual` | Nothing | `annualAmount`, `yearBasisDays`; input `expenseId`, optional `accrueFrom` |
| `fixed-asset-depreciation` | The fixed-asset register for the fund book | none |
| `fixed-income-accrual` | Security Master cash-flow projection and the position's face-value lots at the effective date | inputs `securityId`, `ticker`, `bookPositionId`, optional `financialAccountId` |
| `bond-coupon-income` | Governed bond coupon recognition (and, with `includeAmortization`, bond income preparation) for one tax lot through the accounting-event spine. It prepares a review candidate instead of a manual draft, carries no coupon cash allocations, and waits until the previous occurrence's coupon receipt is posted. Do not also schedule `fixed-income-accrual` for the same position. | inputs `accountId`, `taxLotRecordId`, optional `includeAmortization` |
| `fx-revaluation` | Foreign-currency journal legs, prior posted revaluations and the dated FX rate for the effective date | `maxRateAgeDays` |

Rules that keep an amount from being drafted twice:

- **Posted history first.** Management fee, performance fee and FX revaluation read balances
  that earlier occurrences post. Such an occurrence is calculated only after the previous one is
  posted, rejected or needed no draft; until then it is blocked. Two periods that come due
  together therefore cannot both be measured against a ledger that holds neither. A previous
  occurrence that was reversed or rebooked counts only once its correction journal is posted. The previous
  occurrence's retained draft decides, so one that was posted and whose period has since closed
  still counts as settled.
- **One performance fee per book.** Every performance fee schedule of a book accrues the same cumulative fee,
  whether they run side by side (monthly accruals and a year-end crystallization) or one continues another. An
  occurrence waits while another schedule has an earlier occurrence that is not yet settled, or an open draft on
  the same date. Retained occurrences count even when a newer schedule version has other dates, and the schedule's
  own ones do too. Occurrences never wait for a later date, or for an undrafted one on the same date, so two
  schedules cannot wait for each other. Ending the other schedule before a blocked
  occurrence releases the rest; an open draft still has to be posted or rejected.
- **Closing balances wait for the day to end.** The runner waits until the effective day ends
  (UTC) before drafting management fees, performance fees, FX revaluations and bond accruals.
  Calculations that read that day's closing balances then include later postings from the same
  day. The accounting date is unchanged.
- **Schedule dimensions apply.** A calculated line keeps the dimensions its calculation set and
  takes the schedule's cost center, strategy and other dimensions for anything left unset.
- **One accrual window per occurrence.** The window ends on the effective date and starts the day
  after the previous occurrence; the first window starts at the covering period's start date, or on the
  template's `accrueFrom` day, which can reach back over at most one cadence interval.
- **A fee continues after an ended schedule.** The first occurrence of a management fee schedule also waits
  until the last occurrence of any earlier management fee schedule of the book is settled. The [fund fees page](../operators/fund-fees.md) refuses two schedules that charge the same day.
- **Calculated once.** A retained draft is never recalculated. An occurrence that correctly has
  nothing to post is recorded as `NoDraftRequired` with its reason and is not retried.
- **Performance fee is cumulative.** The fee above the high-water mark and hurdle is compared with
  the performance fee booked since the mark date, and only the difference is drafted (a reversal when it
  has fallen). Whether the fee was paid does not matter. A crystallization moves the mark by itself. To move
  the mark by hand, end the schedule and continue with the new mark and its date.
- **FX revaluation covers monetary accounts.** That is accounts with no symbol and
  currency-scoped cash accounts such as `Cash (EUR)`. Accounts with an instrument symbol are
  excluded because they can include book-currency fair-value marks. Carrying value combines the
  book-currency amounts of foreign legs with prior posted revaluations for the same account.
  Functional-currency activity on that account is excluded. An account with legs in multiple
  foreign currencies is blocked.
- **A depreciation period is charged once.** Each asset month has its own economic obligation key, so
  overlapping schedules, retries and later occurrences cannot charge it again. The occurrence whose
  window contains the period end drafts it, and charges stop at retirement. A blocked occurrence keeps
  its own periods; the next one does not absorb them. A rejected draft also keeps its keys, so
  correct and resubmit that draft.
- **An earlier depreciation period is never lost silently.** `DepreciatedThrough` on a register entry
  states the last month already recorded elsewhere, or a date before the in-service date for none.
  Later uncharged months join the next occurrence and are named in its memo. When it is not stated and a
  month would be missed, the occurrence blocks. It cannot be changed once set.
- **Month-end schedules stay on month end.** A schedule with `MonthEnd` runs on the last day of each
  target month. Without it, dates step from the anchor, so 30 November leads to 30 December.
  Depreciation schedules always set it; it is omitted from retained content when false, so
  existing definitions keep their hashes and dates. The accrual form offers it when the first date is a
  month end, on by default, and then requires a last date on a month end too, because 30 January would
  drop the 31 January accrual. Accrual schedules retained without it keep stepping from their first date.
- **Registration refuses what would block the book.** The register accepts only the book's currency and
  a time-based method. Operator steps are in [Fixed assets](../operators/fixed-assets.md).
  Assets are registered through `/api/ledger/fixed-assets`. A registered asset's cost,
  salvage value, life, method, currency and in-service date cannot be changed, because periods
  already depreciated are not recomputed; retire it and register the revised asset under a new id.
  Each asset's charge is retained as source evidence with a SHA-256 content hash of the book scope,
  asset, period end and posted lines, because recurring provenance requires every source to carry a
  content hash or source version.
- **A coupon accrues across windows, once.** The bond calculation drafts the day-count share of
  each coupon period that falls inside the window and the premium or discount amortized over the
  same days. Each share is a difference of rounded cumulative amounts, so the windows covering a
  coupon period sum to the coupon exactly. The calculated bullet and sinker projection carries
  the interval each coupon was measured over as working data that is not serialized, so
  retained calculation receipts still replay. A projection that states no accrual interval for
  a coupon period blocks the occurrence instead of recognizing the coupon whole on its payment
  date, and a bond whose Security Master currency is not the book currency is blocked, because
  its amounts would be drafted unconverted. Coupon accrues only on the lots the book holds: each
  lot earns its face share of the projection's interest from the day it was acquired, and a book
  with no lot in the window drafts nothing. A lot carried at a pool factor other than 1 is
  refused, because its share of a factor-adjusted coupon cannot be read from its face quantity.
  The template must name a `bookPositionId`: the accrual runs after its effective day has
  ended, and only a book position lets the holding be read for a past day. Registration rejects
  a template without it. The holding is read for every day of the window and the accrual is
  split wherever it changes, so a lot sold or reduced mid-window accrues through the last day
  it is still open at the close.

Terms are never defaulted. A missing term, an unknown kind, an unavailable ledger, a stale or
non-postable cash-flow projection, or an FX rate that is missing, has no quote date and source, or
is older than `maxRateAgeDays` blocks the occurrence with its reason.

**FX rate evidence.** The revaluation memo records, for every rate used, the pair, the rate, the
quote date, whether it was direct, inverse or triangulated, and the rate table with its content
digest. A triangulated rate is dated by its older leg.

**Period close.** Close readiness has a "Recurring and calculated journals" lane whenever the
period has recurring occurrences. It is ready only when each one is posted or recorded as
needing no draft; an unreadable queue is not ready. An occurrence the scheduled worker has not
yet claimed is not visible to the lane. Run the worker after the effective day ends and before
closing the period.

Current limits. Projected principal paydowns are not drafted. The FX rate table
(`reconciliation/fx-rates.json`) is read once at startup and is operator-maintained; it is not a
governed rate store with approvals. Revaluation needs journal legs that record a transaction
currency, and no production posting path writes a foreign-currency leg yet (manual journals are
single-currency and asset postings are functional-only), so until `W12-BOOK-001` adds governed
foreign-currency posting the calculation reports nothing due. The high-water mark and hurdle are
schedule terms an operator maintains; there is no fee-terms store.

`PostingCalculationConnectionTests` fails when a method that builds journal drafts, lines or
ledger postings has no production caller and is not marked
`[PostingCalculationNotYetConnected("reason")]`. Three markers remain, each stating what it is
waiting for: the corporate-action ledger bridge, the short-lot tuple reversal, and the
whole-coupon ledger-postings builder.

### Performance fee marks

The schedule's `highWaterMark` and `highWaterMarkDate` apply until a fee is crystallized. No mark
amount is stored: each occurrence reads it from the posted ledger.

- A crystallization is a posted journal whose recurring provenance names a `performance-fee-accrual`
  schedule of the fund with `crystallize` 1. A journal posted outside the runner counts when it carries
  the tag `performanceFee.crystallized` with the fund profile ID.
- It sets the mark only when the performance fee expense booked since the previous mark is above zero
  at the close of its effective date. A year-end journal that only takes earlier accruals back
  crystallized no fee, so the mark stays where it was. For example, with a 10,000,000 mark and
  200,000 accrued by November, a year end at 9,000,000 reverses the 200,000 and keeps the 10,000,000
  mark. Recovering to 10,000,000 then earns no fee.
- A crystallizing occurrence whose whole fee is already accrued needs no journal. It completes as
  `NoDraftRequired`, and its date sets the mark by the same rule. For example, with a 10,000,000 mark, a
  1,000,000 gain and 200,000 booked by the December accrual, the year-end occurrence posts nothing and the
  next year is measured from 10,800,000.
- That occurrence retains the fee it settled and the close it was measured from. It sets the mark only while the
  fee booked in between, with every later reversal or rebook of it, still equals that amount, whichever day the
  correction carries. Otherwise the earlier mark applies again and the missing fee is accrued. An occurrence
  completed before the amount was retained is checked for later corrections only, so one dated back
  into the settled period is not noticed. A later crystallization measured from it falls away with it.
- A crystallization that posted its own journal keeps its mark for as long as that journal stands. An earlier accrual
  reversed after it is not charged again.
- Restoring the schedule version of an occurrence that completed without a journal leaves it completed.
- An occurrence of a crystallizing schedule that stopped undrafted when its schedule changed keeps the book's
  other performance fee schedules waiting. Restore that version and complete it, or end the schedule before it.
  When the current version has no occurrence on that date, ending the schedule on any date gives it up.
- An undrafted occurrence dated before a later crystallization of the book blocks, because that crystallization
  already charged its fee. End its schedule before it. When the same schedule made the later one, restore the
  version that did, and likewise when this schedule already has a later journal, because it then cannot end earlier.
  Other schedules do not wait for such an occurrence. A crystallization stops counting when a posted reversal
  cancels it, and counts again when that reversal is itself reversed. A rebook leaves it in effect.
- That check reads recurring occurrences only. A crystallization posted by hand with the tag
  `performanceFee.crystallized` still sets the mark for later occurrences, but does not block an earlier undrafted
  one, so end that schedule before it yourself.
- An occurrence after the end of its schedule was not kept and sets no mark, even when it had completed
  without a journal before the schedule was ended.
- A preview on the [fund fees page](../operators/fund-fees.md) reads the same crystallizations as a run.
- The new mark is ledger net assets at the close of that date, after the fee.
- A reversed crystallization sets no mark. A reversal is recognised by `reversal.of` or
  `reversalOfJournalEntryId`, or by `sourceJournalEntryId` (which a workbench correction carries) when
  its lines cancel the source on every account. Reversing the reversal brings the mark back.
- A correction never sets a mark itself, including a rebook. The original's date stays the mark date.
- Subscriptions and redemptions after a mark do not scale the mark or the hurdle.

**A mark dated before the books start.** The ledger has to state net assets at the mark date. If it
holds nothing by then, or it is below the mark and an opening balance was posted later, the occurrence
is blocked instead of reporting that no fee is due. Either date the opening balance on or before the
mark date, or state `openingBalanceDate` as the day the opening balances made the books complete. The message
names it: the first day the opening balances reach the mark, otherwise the last day one was posted. In that
second case a later one may also be new capital, so the message also lists the earlier days on which the books
may have been complete, and when each applies. The same
check applies at the stated date. Net assets are then read at the close of that day and
compared with the mark, so what the fund earned between the two dates counts, and the rate hurdle still runs
from the mark date. For example, a 10,000,000 mark at 31 December with 10,000,000 opened on 1 January
and 1,000,000 earned by 31 January is stated as `openingBalanceDate` 20260101 and accrues 200,000.

- This assumes no capital moved between the mark date and the opening date. If it did, state the mark
  adjusted for it.
- A performance fee payable brought in with the opening balance counts as already charged. To keep an
  uncrystallized accrual open, leave it out of the opening balance and book it as performance fee
  expense on a later day.
- An opening balance for a further account, posted while the fund is below its mark, also blocks. If it is new
  capital, state `openingBalanceDate` as the mark date to confirm that the books were complete by then. When the
  books opened after the mark date, state both `highWaterMarkDate` and `openingBalanceDate` as the day they were
  complete; a rate hurdle then runs from that day.
- A preview warns when the ledger already reached the mark on a day before `openingBalanceDate`, or already held
  net assets at a mark date before it, because capital posted in between would count as performance. For example,
  with a 10,000,000 mark, 10,000,000 opened on 1 January and 3,000,000 of new capital imported on 10 January,
  20260101 accrues nothing and 20260110 would accrue 600,000.
- An opening balance is recognised by the `portfolio-opening` activity type or a description that
  starts with "Opening balance". Other journals posted after the mark date are not questioned once the
  ledger holds net assets at the mark date.
- A mark of zero states that the fund held nothing, so it does not need books at the mark date.

**Changing a term of a blocked occurrence.** An occurrence stays with the schedule version that claimed
it, so a new version of the same schedule does not release it. End the old schedule before the blocked date,
or before any run, and register a new schedule with the corrected terms, first due on that date.

## Declared CertificateOfDeposit accrual profile

Class admission selects a registered, tested recurring profile instead of a class-wide boolean.
The first new profile, `fixed-bullet-actual365-v1`, accepts only a complete fixed-rate bullet CD:
explicit issue/start date, maturity, principal, coupon and rate unit, Actual/365, AtMaturity,
noncallable and unadjusted. Actual held long face lots must be at par with NoAmortization and a
compatible approved journal template. Fees, OID/discount, premium, floating/reset economics,
PIK, options and unsupported principal schedules remain refused. Declaring a profile does not
bypass source authority, period locks, approval or the declared-schedule posting gate.

CD terms version 6 introduces optional `issueDate`, `principal` and `paymentFrequency`; the new
CD calculation/context uses version 6. A retained CD below declaration stamp 6 keeps its existing
version-5 analytical captures and replay; module policy alone cannot reinterpret it. An explicit
stamp-6 declaration must pass the strict profile and cannot fall back to normalized legacy economics.
Raw issue/principal/cadence keys below their introduction stamp are not reviewed accrual anchors.
An explicit reviewed amendment activates those fields; older-stamp residue cannot activate during
an unrelated edit. Existing Bond/StructuredCredit
version-5 calculations and old retained receipt bytes remain unchanged. Other classes, including
DirectLoan and CommercialPaper, require their own tested profiles.

Before intake, the recurring store pins write-once daily-lot economic-obligation keys to the
retained occurrence under its exclusive document lease. The file and PostgreSQL stores share that
session and its document validation. Identity includes tenant/company/book,
security, book position, lot and accrual date; it excludes schedule, template and model versions.
Overlapping windows from another schedule or cadence therefore refuse rather than create a second
draft. Exact retries retain ownership across process failure and restart. Claims persist after a
failed attempt; a correction follows the existing audited reversal/rebook workflow. The draft's
independent claim digest is checked during recovery, submission, approval and posting. Optional
claim fields are omitted from old occurrence and Bond evidence payloads.

Proof cases are in `SecurityRecurringAccrualPolicyTests`,
`CertificateOfDepositCalculationProfileTests`,
`RecurringJournalCalculationTests.CertificateOfDeposit`,
`RecurringJournalCalculationTests.CertificateOfDepositObligations` and
`RecurringJournalStoreTests.EconomicObligations`. Their presence is implementation evidence,
not deployment or operator acceptance.

## Event-driven calculations

Two posting calculations are events, not recurring accruals, and run through journal-automation
intakes that admit approval drafts the same way:

- **Capital-call default interest**
  (`/api/ledger/journal-automation/capital-call-default-interest-intake`). The called amount and
  receipts come from posted ledger lines, each receipt dated by its own funding journal. The due
  date, rate, day-count convention and grace days
  are operator-attested with retained evidence. Interest is accrued to its cumulative amount
  through the requested date and only the part not already posted is drafted; an earlier
  default-interest draft still awaiting approval blocks a further accrual, a posted reversal of
  an earlier accrual is netted off what counts as posted, a call with a correction journal
  against its receivable (such as a reversed receipt) is blocked, posted interest that exceeds
  what is now owed blocks with the excess to reverse, and requests are
  handled one at a time on a host.
- **Distribution waterfall** (`/api/ledger/journal-automation/distribution-intake`). Each
  investor's distribution is split by the European waterfall. The tiers already paid come from
  the distribution register for posted distributions, so return of capital, preferred return and
  GP catch-up are each paid once. An earlier pending distribution blocks the next. Rejected
  distributions and distributions with a posted reversal consume no tiers. A posted distribution
  or rebook with amounts that differ from its retained waterfall blocks the next declaration
  until it is reversed and redeclared under a new id. The draft retains the declaration terms
  and tiers. After an interruption, repeating the original terms restores the register from that
  draft. A legacy draft missing both its retained terms and its register record requires recovery
  of the original register record. Hosts using the same register serialize declarations through
  its file lease. Private-capital activity tracks each investor's draft and posting separately
  under the shared declaration.

## Ending a schedule

`StopScheduleAsync` ends a schedule after one of its occurrences, or before all of them, by retaining an
activation with a `StoppedAfter` date, actor and reason. The definition and its version do not change, so
occurrences already drafted or posted stay current: their periods can close and their journals can be
corrected. A later occurrence that never became a draft is recorded as `NoDraftRequired`; one that did
refuses the change. Restoring definitions keeps the end date, and a new version of an ended schedule is refused.
So is a new version of a fee schedule with a later `EndsOn` once another schedule of the same fee continues from it. Prefer ending a schedule and starting
another over registering a new version, which marks every earlier occurrence `DefinitionChanged`.

`StoppedAfter` is omitted from retained content until a schedule is ended. After that, a build that
predates it cannot verify the document and reports the store as unavailable.

## Definition correction and recovery

Updating a schedule or template appends a new definition. If an existing occurrence names different
versions, the next claim becomes `DefinitionChanged` and returns a blocker. It preserves the first
draft and never silently replaces its economics. Explicitly reactivating the exact prior definitions
requires actor and reason and retains an activation record; subsequent retries can recover that
same draft. This restoration path does not mutate a posted journal or create an automatic rebook.
Governed reversal and rebook drafts retain the original recurring evidence and receive their own
posting identity. They can use an unlocked adjustment period while preserving the original effective
date and period in that evidence. The workbench verifies their retained source-and-target relationship;
client-provided correction links cannot substitute for it.

The recurring store requires explicit administrator initialization through the recurring-journal
initialization endpoint. Runtime reads never initialize it. For the file store, a persistent
initialization marker distinguishes initial provisioning from loss of an existing snapshot; restore
the retained snapshot and marker together if either becomes unavailable. The supported file-store
concurrency boundary is processes sharing the same filesystem data root; separate data roots are
separate authorities.

The PostgreSQL store keeps its document in one `recurring_journal_state` row
(`V_ledger_074__recurring_journal_state`). Initialization creates that row and the table rejects
deletes and truncation, so lost state cannot read as empty. Each commit advances a row revision by
compare-and-swap; a session whose connection, and therefore lease, was lost faults instead of
overwriting a newer commit. When a host that already retained file state moves to the ledger
database, initialization imports the verified file document once, so earlier claims, outcomes and
draft identities are carried forward rather than reissued; unverifiable file state fails closed and
creates no row. After the row exists it is the only authority, and the file is not read again.

## Implementation and regression references

- [Shared session semantics](../../src/Meridian.FinancialOperations/FundAdministration/RecurringJournalDocumentSession.cs)
- [PostgreSQL definitions and occurrence store](../../src/Meridian.FinancialOperations/FundAdministration/PostgresRecurringJournalStore.cs)
- [File definitions and occurrence store](../../src/Meridian.FinancialOperations/FundAdministration/FileRecurringJournalStore.cs)
- [Runner and shared queue projection](../../src/Meridian.Ui.Shared/Services/RecurringJournalRunner.cs)
- [Posting calculations](../../src/Meridian.Ui.Shared/Services/RecurringJournalCalculations.cs)
- [Calculated draft scenarios](../../tests/Meridian.Tests/Ui/RecurringJournalCalculationTests.cs)
- [PostgreSQL golden-file run](../../tests/Meridian.Tests/Storage/RecurringJournalCalculationPostgresTests.cs)
- [Posting-calculation connection guard](../../tests/Meridian.Tests/Architecture/PostingCalculationConnectionTests.cs)
- [Authoritative period resolution](../../src/Meridian.Ui.Shared/Services/RecurringJournalPeriodAuthority.cs)
- [Authoritative subject membership](../../src/Meridian.Ui.Shared/Services/RecurringJournalSubjectAuthority.cs)
- [Recurring evidence guard](../../src/Meridian.Ledger/RecurringJournalEvidence.cs)
- [Lifecycle registry and correction ancestry guard](../../src/Meridian.Ui.Shared/Services/ManualJournalEntryWorkbenchService.Recurring.cs)
- [Store regression scenarios](../../tests/Meridian.Tests/FinancialOperations/RecurringJournalStoreTests.cs)
- [PostgreSQL store, lease and import scenarios](../../tests/Meridian.Tests/Storage/RecurringJournalPostgresStoreTests.cs)
- [Runner recovery and intake scenarios](../../tests/Meridian.Tests/Ui/RecurringJournalRunnerTests.cs)
- [Lifecycle durable-state and definition checks](../../tests/Meridian.Tests/Ui/RecurringJournalLifecycleTests.cs)
- [PostgreSQL period lock recovery](../../tests/Meridian.Tests/Storage/RecurringJournalPeriodAuthorityPostgresTests.cs)
- [Canonical roadmap status and evidence](../roadmap/data/roadmap-items.yml), item `W10-JRNL-001`.

These references identify the implementation and its regression scope. The pull request carries
actual validation results; implementation evidence does not constitute operator acceptance.
