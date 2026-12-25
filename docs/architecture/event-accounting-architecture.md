# Event Accounting Architecture

**Owner:** Accounting and Ledger
**Scope:** Event-backed accounting postings, durable journal writes, and audit evidence
**Last updated:** 2026-12-16

## Purpose

Meridian treats accounting impact as the result of reviewed operational events. Source systems,
Financial Operations, direct-lending workflows, and accounting workbenches may prepare journal
candidates, but durable accounting impact is represented by append-only ledger journal entries with
posting metadata, evidence references, and storage-owned validation. `JournalEntry` remains the
accounting aggregate; `Transaction` continues to describe broader business and operational events
and is not an alias for a posted journal.

## Current Contract

- `AccountingPostingCommandDto` in `src/Meridian.Contracts/Ledger` is the shared posting intent
  envelope. It carries command identity, aggregate and period identity, effective and posting dates,
  idempotency key, source/correlation/causation ids, reviewer state, treasury context, correction
  lineage, action origin, and retained evidence references.
- `AccountingBookContextDto` is the additive shared snapshot of the ledger-book, period, basis,
  policy, currency, owner scope, and dimensions asserted by a posting workflow. Services resolve
  authoritative book state through the ledger-book service and reject mismatches; clients do not
  establish accounting authority by supplying the snapshot.
- `AccountingRulePackReferenceDto` identifies the existing accounting policy rule pack and selected
  rule/version used to prepare a candidate. It does not introduce another rule engine or parallel
  rule-pack authority.
- Asset Operations contracts carry additive `InstrumentRoleDto`, `BookPositionDto`,
  `PositionEconomicStateDto`, `EconomicEventReferenceDto`, and `ProjectionLineageDto` records.
  Posting candidates may reference this typed lineage while retaining legacy source-event fields for
  compatibility; when both shapes are present, they must agree.
- `AssetAccountingEventSpineDto` is the canonical lifecycle envelope for `Acquisition`,
  `Capitalization`, `Valuation`, `Income`, `CorporateAction`, `Impairment`,
  `DepreciationAmortization`, and `Disposal`. It binds Security Master identity, an authoritative
  versioned book position, ledger book, period, accounting basis, economic event, projection
  lineage, retained evidence, projected effects, durable journal impact, lot-mutation batch, and
  correction lineage without making a projection a balance fact.
- `Expected`, `Projected`, `Drafted`, `Approved`, `Posted`, `Reconciled`, and `Reported` are distinct
  lifecycle states. A stage carries its own actor, timestamp, reference, and typed retained evidence;
  stage names are not synonyms for one another and cannot be inferred from endpoint availability or
  UI labels.
- `FactorPaydownProjectionService` in Instruments is the single calculator for factor-driven
  principal economics. It requires retained factor evidence, validates held face, factors,
  currency rounding, and position version, and derives a deterministic source event from Security
  Master identity, book position, effective date, factors, and source-content hash.
- `LedgerJournalEntryWrite.PostingCommand` is optional for legacy-compatible callers, but when it is
  supplied `AccountingPostingCommandValidator` normalizes and validates the write before it reaches
  `PostgresLedgerJournalStore`.
- `JournalEntryMetadata.EvidenceReferences` is the ledger-native typed evidence list. Projection code
  should prefer it over parsing tag strings, while retaining tag fallbacks for older journal facts.
- Financial Operations `AccountingJournalDraftService` builds posting commands for source-backed
  drafts. Approval-required drafts remain pending and cannot be appended until an approved or
  not-required reviewer state is supplied to the durable write path.
- Direct-lending journal projections now attach deterministic idempotency, typed source evidence, and
  a posting command before handing the write to storage.
- Operations Continuity remains a governed candidate path: it validates durable command id,
  idempotency key, period, duplicate candidate posture, Security Master provenance, and line mapping
  evidence before creating a journal write. Its append path remains compatible with legacy writes
  while storage command validation applies to typed posting-command callers.

## Invariants

- Posted journal entries are immutable accounting facts. Corrections must append adjustment,
  reversal, rebook, or restatement records and preserve the original source event and evidence chain.
- Material posting commands require `HumanOperator` action origin. Reviewed automation may prepare
  draft support, but storage rejects material commands that claim assistant or automation origin.
  One narrow exception exists: an `AuthorizedSystem` command carrying a typed automated posting grant
  (`V_ledger_069__automated_posting_grants.sql`) may post synthetic-source execution fills,
  commissions and fees (`execution.trade-fill`, `execution.trade-commission`,
  `execution.trade-fee`) as `Originating` entries with `NotRequired` approval, only within the
  grant's book, period, accounting policy and financial account, and only as account-scoped
  USD lines at FX 1. Anything outside that scope is refused, and a human-origin command cannot claim
  a grant (`AccountingPostingCommandValidator`). This exception does not cover real-provenance data.
- Posting commands require a durable idempotency key. Canonical `AssetAccounting.*` commands require
  complete typed retained evidence identity, content hash, source reference, accepted reviewer,
  review time, effective date, evidence version, retention metadata, and subject scope; operator
  rationale and string links cannot substitute for that evidence. Duplicate command, source-event,
  and normalized idempotency keys are also protected by the Postgres journal indexes.
- Reversal, rebook, and restatement command intents require source journal lineage before append.
- Candidate journals remain unposted review artifacts. Projection events, position economic state,
  and balance snapshots remain rebuildable operational views; none is a second accounting truth.
- `PostedJournalImpactDto` may exist only after a durable journal can be re-read. It must identify the
  immutable journal, ledger book, period, accounting basis, posted status, currency, balanced debit
  and credit totals, and the underlying lines; candidate previews and approval state never satisfy
  this contract.
- Acquisition lot creation and disposal of explicitly selected, expected-version lots share one
  serializable transaction with the journal append. The storage-owned mutation batch retains the
  canonical fingerprint, before/after lot snapshots, selected-lot evidence, relief method and policy
  revision, correction lineage, and exact-replay result; any stale period or lot CAS rolls back both
  journal and lot consequences.
- Ledger projections are rebuildable views over durable journal facts. They may consume report-pack
  outputs, approval metadata, and evidence references, but they do not redefine posting policy or
  survive as authority when they disagree with the immutable journal.

## Multi-Book Accounting and Cross-Basis Reconciliation

One reporting entity may keep several ledger books over the same economic activity — for example a
`Primary` book and a `Gaap`, `Cash`, `Tax` or `Statutory` book on the same fund-structure node. The
basis is not a report filter: each book has its own accounting basis, functional currency, current
accounting-policy id and version, periods, close status and postings.

- **Book scope.** A journal belongs to a book only through a period that book owns. Storage rejects
  a journal whose basis, policy id/version or functional currency differs from its retained book.
- **Book identity is frozen once the book holds a journal.** `PostgresLedgerJournalStore.SaveLedgerBookAsync`
  applies `LedgerBookIdentityRules` inside its save transaction. A book must declare a fund profile,
  fund-structure node, functional currency, supported basis and policy id/version
  (`ledger-book.identity-incomplete`; nothing is inferred). Once the book holds a retained journal, its
  basis, functional currency, fund profile and fund-structure node (and kind) cannot change
  (`ledger-book.identity-frozen`); a different representation is a separate book. Before the first
  posting the identity may still be corrected. Display name and description are presentation only.
- **Book identity history is append-only.** Every creation, pre-posting identity correction and policy
  revision appends a row to `ledger_book_identity_revisions` (migration `V_ledger_091`, update/delete
  refused by trigger) with the prior policy id/version and the journal count at that moment. Books that
  existed before the migration start at a `LegacyBaseline` revision; earlier changes were never retained
  and are not reconstructed. The history is served read-only at
  `GET /api/ledger/books/{ledgerBookId}/identity-revisions`.
- **Policy revisions are governed, effective-dated and forward-only.** Before a book's first posting
  its policy may be corrected by a plain save. After it, `SaveLedgerBookAsync` refuses a policy change
  (`ledger-book.policy-revision-governed`); the policy changes only through
  `ReviseLedgerBookPolicyAsync` (`POST /api/ledger/books/{ledgerBookId}/policy-revisions`,
  `AdminMaintenance`), which states the policy the caller reviewed as current (a stale view is refused),
  the new policy, the first accounting date it governs, and a reason; the actor is the authenticated
  caller. `LedgerBookPolicyRevisionRules` refuses an effective date on or before the end of the book's
  latest closed period, on or before the date of any posting the book already holds, or not after the
  previous governed revision (`ledger-book.policy-revision-backdated`), and an effective date after today
  (`ledger-book.policy-revision-future-dated`, because the current policy changes on save, before the date
  it is meant to govern, and not every posting producer resolves the policy in force on its accounting
  date; the posting-rule candidate service, asset event spine, manual journal workbench (posting, controlled
  close and intercompany), security-key re-key and consolidation calculation do, and the remaining producers
  are refused by storage for a back-dated posting rather than mislabelled), so closed periods and retained
  postings keep the methodology they were made under and nothing is restated. Migration `V_ledger_092`
  adds `effective_from`, `revised_by` and `revision_reason` to `ledger_book_identity_revisions`; older
  rows keep nulls (never inferred). At posting, a journal must carry the policy **in force on its
  accounting date** (the UTC journal date the period guard also uses): a date before the first
  governed revision resolves to that revision's prior policy, so a late posting into an earlier open
  period stays under the earlier version. A book with no governed revision resolves to its current
  policy, as before. A revision must also take effect on the **start date of one of the book's open
  periods** and may not fall inside any other period of the book, since periods may overlap
  (`ledger-book.policy-revision-not-period-start`); a period created or re-dated later may not span a
  governed revision date either. So exactly one policy version governs each period. Period records report the policy in force at their start, and
  `ILedgerBookService.GetBookAsOfAsync(bookId, accountingDate)` returns the book with the policy in
  force on that date. The posting-rule candidate service and the asset accounting event spine load the
  book that way for the posting's accounting date, so a late posting into an earlier open period is
  checked against, and stamped with, the policy then in force. Storage-specialized paths that still
  compare with the book's current policy (amortization, FX settlement, corporate actions, factor paydown,
  lot reference authority) refuse such a posting rather than misattribute it.
- **Shared economic event, separate postings.** One economic event may be posted once per book. The
  book is the posting aggregate, so source-event and idempotency collisions are book-scoped: a replay
  in one book has no second effect and does not suppress the other book's posting. Trade-fill
  accounting stamps a book-scoped source event, so the execution fill is the identity both books share.
- **Book-scoped source-event uniqueness is audited, not yet enforced.** Storage enforces source-event
  uniqueness per posting aggregate (`ux_journal_entries_aggregate_source_event`). Governed paths use the
  book as the aggregate; direct lending uses the loan, and today posts to one configured book. So one
  book can hold two originating postings of the same source event under different aggregates — a
  PostgreSQL fixture demonstrates it. Before any `(ledger_book_id, source_event_id)` index is added,
  run the read-only audit (`ILedgerSourceEventDuplicateAudit`,
  `GET /api/ledger/books/{ledgerBookId}/source-event-duplicates`) per book, or this query against a
  **copy** of the database, and review every group:

  ```sql
  select p.ledger_book_id, je.source_event_id, count(*) as journals,
         count(distinct je.aggregate_id) as aggregates,
         count(*) filter (where je.posting_kind = 'Originating') as originating,
         array_agg(je.journal_entry_id order by je.journal_entry_id) as journal_entry_ids
  from ledger.journal_entries je
  join ledger.accounting_periods p on p.period_id = je.period_id
  where je.source_event_id is not null and p.ledger_book_id is not null
  group by p.ledger_book_id, je.source_event_id
  having count(*) > 1
  order by originating desc, journals desc;
  ```

  Groups classify as `OneOriginatingWithFollowUps` (an index would need to exempt adjustments and
  closing entries), `MultipleOriginatingAcrossAggregates` (what a book-scoped index would refuse),
  `MultipleOriginatingOneAggregate` (should be impossible; investigate) or `NoOriginating`. The index
  is deferred until direct lending posts to more than one book.
- **Period isolation.** Periods are per book. Closing or reopening one book's period does not lock,
  version or otherwise change another book's period.
- **Corrections are read from retained evidence, once.** `LedgerCorrectionLineage` (in `Meridian.Storage.Ledger`)
  links each correction to the journal it corrects within one book; coverage, the close gate and the
  basis reconciliation all use it. A journal is a reversal when it carries the explicit
  `reversal.of`/`reversalOfJournalEntryId` tag, **or** when it is an `Adjustment` whose
  `SourceJournalEntryId` names a journal of the same book and its lines cancel that journal exactly on
  every account. Governed workbench corrections retain only the second form. A predecessor link alone is
  not a reversal, because a rebook has one too. Reversing a reversal reinstates the original.
  Posting refuses to reverse or rebook a journal that an earlier reversal or rebook, still in effect, already took back
  (`ledger-journal.already-reversed`; correct the earlier one instead), under the audit-head lock every append takes, so concurrent reversals
  cannot both commit. Books that already hold two keep them, and the comparison shows the surplus. A correction belongs to
  the event it corrects even though its command stamps its own draft id as source event, unless it is a
  non-reversing adjustment that retained a different `sourceEventType`.
  Manual journals stamp their own id, so two books' manual postings of one event are **not** matched. Their
  `FundEventId` is deliberately not used instead: a capital call's investors and its later funding share one, so
  grouping by it would hide a missing investor or receipt from the close gate. A finer shared key is open work.
- **Cross-basis reconciliation.** `LedgerBasisReconciliation` and `LedgerBasisReconciliationService` (both in
  `Meridian.Storage.Ledger`, served at `GET /api/ledger/books/{ledgerBookId}/basis-reconciliation?comparisonBookId=&asOf=`)
  compare two books of one entity at a cutoff. They are read-only and require the same fund profile,
  fund-structure node and functional currency; books of different entities are a consolidation
  question, a dedicated consolidation book holds eliminations rather than a basis of the entity, and
  different currencies would need a translation policy, so all three return `Incompatible`
  instead of a number. Per account, the difference is attributed to economic events — resolved from the
  posting's fill, then source event, then fund event — as `Measurement` (both books posted the event to
  the account at different amounts), `Classification` (both posted the event, to different accounts), or
  a one-sided kind when only one book still carries the event. The other book's retained event-recognition
  declaration, for its policy in force on the event's date, settles which: `NotRecognized` (the declaration leaves
  the event type out; an omission may be an oversight, so the browser asks for it to be confirmed), `AwaitingPosting` (it requires the type, so the posting is missing or was reversed), or
  `RecognitionOrTiming` with an `UnsettledReason` when there is no declaration or no single retained event type,
  so neither is assumed. A book's closing entries (and their reversals on reopen) are `PeriodClose`: they roll
  temporary balances into equity and leave net assets unchanged, so closing one book before the other is no longer
  reported as an unexplained residual. An entry must move income or expense into
  equity, and touch nothing else, to qualify; whether it closed the right amount is not judged.
  Postings without an economic-event identity stay
  an explicit unexplained residual. The books are never forced to agree. Each result records the
  policy versions the included postings were made under and a deterministic content hash.
  Each compared result also carries a statement-section `Bridge` (assets, liabilities, equity,
  revenue, expenses and net assets = assets less liabilities): per section,
  `primary + measurement + classification + recognition-or-timing + not-recognized + awaiting-posting + period-close + unexplained residual = comparison`,
  exactly, summed from the same per-account attributions. It is derived from the account lines the
  content hash already binds. The methodology is `ledger-basis-reconciliation-v2`; its hashes are not
  comparable with v1. `EventsAwaitingPosting` counts missing postings separately, because an attributed difference can
  still need action. `Incompatible` and
  `Unavailable` results carry no bridge. The browser Trial Balance screen offers **Compare with another
  book** (`accounting-basis-reconciliation.tsx`), limited to other books of the same fund profile and
  fund-structure node. It shows both books' basis, current policy and the policy versions the postings
  were made under, the bridge and the account lines, and refuses (rather than redraws) a response whose
  book ids, cutoff, exact-decimal amounts or bridge arithmetic do not check. The WPF workstation does
  not yet have this panel; it consumes the same endpoint when added.
- **Economic-event coverage across books.** `LedgerEconomicEventCoverage` and
  `LedgerEconomicEventCoverageService` (in `Meridian.Storage.Ledger`, served at
  `GET /api/ledger/economic-event-coverage?fundProfileId=&fundStructureNodeId=&asOf=&requiredBookId=…`)
  list every economic event posted in any book of one reporting entity at a cutoff, with each
  book-specific posting's journal, source event, posting kind and the policy id/version it was made
  under. Event identity is resolved exactly as the basis reconciliation resolves it; postings with no
  event identity are counted per book as unattributed. The caller may declare the books that must
  have posted each event (`requiredBookId`, repeatable). With no declaration every event is
  `NotEvaluated`, because a basis may legitimately never recognize an event; with one, an event that
  any required book has not posted by the cutoff is `Incomplete`, so a posting set that committed in
  one book and failed in another stays visible instead of passing. Coverage compares which books
  posted, never amounts, so books in different functional currencies are covered without
  translation. Only an *effective* posting counts:
  a reversal (as `LedgerCorrectionLineage` recognizes it) and the posting it fully reversed by the cutoff leave no effect, so a book whose
  postings for an event were all reversed is listed in `ReversedBookIds` and is missing when
  required; a later rebook or adjustment for the event restores coverage. The reversal is grouped
  with its original's event even when stamped with its own source event, and each posting carries
  `ReversalOfJournalEntryId`/`ReversedByJournalEntryId` so the chain stays visible. A reversal of a
  journal outside the population is unattributed; two tagged reversals of one journal in effect together are a source defect.
  Period-close `ClosingEntry` postings, and reversals of them on reopen, finalize one book's own period, so they are counted
  per book and never reported as an event another book missed. Dedicated consolidation books on the
  node (`consolidation-v1`…`v4`) are left out and named in `ExcludedConsolidationBookIds`; the endpoint
  authorizes every book of the entity before reading and refuses the whole entity if any is
  inaccessible. Required books outside the entity are refused, a population that changes between the
  bracketed reads is `Unavailable`, and each result carries a deterministic content hash
  (methodology `ledger-economic-event-coverage-v6`; each event's posted, missing and reversed books are
  part of the hash, so results that differ only in which required book is missing never share one).
- **Declared event recognition and the close gate.** Which source event types a book recognizes, and
  therefore must post, is declared once per book **and policy version**
  (`POST /api/ledger/books/{ledgerBookId}/event-recognition`, `AdminMaintenance`; read with `GET` on the
  same route). Declarations live in `ledger_book_event_recognition_declarations` (migration
  `V_ledger_093`, update/delete/truncate refused by trigger): an identical replay returns the retained
  declaration, a different set for the same policy version is refused
  (`ledger-book.event-recognition-conflict`), and a different set is declared under a revised policy
  version, so past periods keep the requirement that applied then. The policy must be the book's
  current or a retained prior version. Nothing is inferred: a book with no declaration for the policy
  in force has an unknown requirement and never counts as missing. Coverage with
  `requirementSource=Policy` takes each event's type from the `sourceEventType` tag its postings
  retained and its accounting date from its earliest original posting (its UTC day, or the trade date of an
  automatic fill), then requires every book whose
  declaration for the policy **in force on that date** names the type; books without a declaration are
  listed in `UndeclaredBookIds`, and an event with no retained type or conflicting types is
  `NotEvaluated` with a reason. Caller-supplied `requiredBookId` values and the policy source cannot be
  combined. `LedgerPeriodRequiredEventGate`, called by `PostgresLedgerBookService.ClosePeriodAsync` for
  soft and hard close, refuses to close a book's period while **that book** is missing an event dated
  (by the same accounting date, not by the end of the UTC day) inside the period that its own declaration requires and another book of the entity posted
  (`ledger-period.required-events-missing`). Another book must still hold an effective posting of the
  event, so a book's own posting that it fully reversed is a cancellation, not a gap. When the closing
  book has a declaration, the close first takes an entity posting hold
  (`ILedgerEntityPostingHoldStore`, a PostgreSQL session advisory lock on the fund profile and
  structure node): it waits for the entity's in-flight appends, then every append to any of the
  entity's books is refused with the retryable `ledger-entity.close-in-progress` until the period
  transition commits, so no posting or reversal lands between the check and the close. Appends take
  the lock in shared mode without waiting, so a hold never deadlocks with an append. A declaration
  recorded while such a close is already past its declaration read is not held for. Another book's gaps never block it, so period isolation
  holds; an entity with no declarations, or a store that cannot hold them, closes exactly as before.
  Report-pack gating on coverage is not implemented.

## Instrument-to-Journal Boundary

The semantic alignment follows this dependency and evidence flow:

```text
Reference Data / Security Master
-> Instruments / Asset Operations
-> Financial Operations
-> Ledger / Storage
```

- Security Master owns canonical security identity, identifiers, classifications, and retained
  reference-data evidence. Instruments and Asset Operations consume `SecurityId`; they do not own a
  replacement instrument master or make Security Master subordinate to one.
- Instruments and Asset Operations own instrument roles, book-position context, economic-state
  projections, and projection lineage. These records explain economic impact without writing ledger
  facts.
- Financial Operations resolves authoritative book context, applies the existing promoted accounting
  policy/rule pack, builds the posting candidate, and preserves the approval and evidence workflow.
- Ledger and Storage validate and append balanced `JournalEntry` aggregates with child
  `LedgerEntry` records. The immutable journal is authoritative after posting.

The shared Asset Accounting Event Spine follows one path for all eight event kinds:

```text
retained source evidence
-> Security Master identity / versioned book position
-> Expected then Projected asset accounting event
-> Rules Studio posting candidate
-> independent human approval
-> immutable JournalEntry plus atomic lot mutation when applicable
-> Reconciled evidence
-> Reported lineage
```

`AssetAccountingEventSpineService` re-reads the immutable projected event, the authoritative book
position, ledger book, period version, accounting policy, and promoted rule pack before Rules Studio
drafting. A submitted event kind, amount, currency, event identity/version, book, position version,
period version, evidence set, or lineage that does not match server state blocks candidate creation.
The Drafted transition retains the complete candidate request and generated result together with
canonical fingerprints and any lot instruction. Posting must reproduce that exact authority; a
same-source journal, changed dimension, changed rule outcome, changed approval artifact, or changed
lot selection is an idempotency collision rather than a replay.
The existing factor-paydown calculator remains one source-specific projection producer; it no longer
defines the boundary for other asset accounting event kinds. Compatibility bridges and backtesting
adjusters may call projection calculators, but they do not establish production posting authority.
A factor paydown posts as the canonical `AssetAccounting.CorporateAction` event carrying the
governed `FactorPaydown` lot mutation: the projector's event is retyped to the canonical kind, and
so is the trigger of the lineage it carries, which keeps the model key `mbs-factor-paydown` (the
model's own `MbsFactorPaydown` event type stays on the projector's output and the persisted Asset
Operations projection lineage, not on the spine event or its lineage), the per-lot
instruction sets each open lot's current factor, relieves its basis pro rata to the principal repaid
and recognises the difference as realized gain or loss, and Rules Studio resolves the journal's
cash, carrying-relief and realized lines from the instruction's `LotMutationComponent` values rather
than the event amount. A factor journal without that lot mutation is not posting authority.
Consistent with that boundary, the shared instrument-to-journal proof
(`FinancialRecordExplorerReadService.InstrumentJournalProof.cs`) reconstructs the source-event ->
role/position -> projection -> posting-candidate -> approval -> immutable-journal chain for any
position whose projection lineage is authoritative, self-consistent, and triggered by one of the
eight canonical asset-accounting event kinds, regardless of model key. It no longer special-cases
the factor-paydown model, so "prove the number" is demonstrable on any security and any canonical
asset accounting event kind; non-canonical projection producers require a validated typed spine
before they can establish accounting proof material. The source-evidence label is
derived from the triggering event kind (for example "Corporate Action Evidence" or "Income
Evidence") rather than fixed to factor-paydown wording.

The Slice 1 semantic alignment is additive and transport-compatible. Slice 2 added only the planned
Asset Operations role, book-position, and append-only economic-state projection tables needed for
production candidate re-resolution. Slice 3 places a dedicated store contract over those tables:
effective-dated security/book lookup, book-position lookup, transactional expected-version writes,
append-only state history, and fail-closed role, overlap, cross-book, owner, and date validation.
The shared Asset Operations read service composes durable typed history with the existing
security-scoped projection and never treats it as a balance fact.

The event-spine slice adds append-only projection versions and a journal-backed posted-impact link;
it does not migrate existing Security Master, direct-lending, portfolio, fund-account, or
asset-family records and does not create a parallel balance store. Shared read models resolve the
typed spine and immutable journal by ledger book plus source event, and expose the same truthful
lineage to the active browser and WPF workstation lanes without moving policy into either client.
The projection store independently resolves the asserted Posted impact from the durable journal
store before accepting it. Acquisition and disposal use one serializable journal-plus-lot
transaction. Tax lots and mutation evidence retain immutable Security Master and book-position
identity; disposal compare-and-swap rechecks lot version, open quantity, unit cost, selected cost
basis, asset account, journal relief, policy revision, and evidence before commit. Corrections name
the exact prior event version, posted journal, and mutation batch when applicable.

This bounded slice fails closed when asset transaction currency differs from the ledger-book
functional currency. Foreign-currency asset accounting requires an explicit FX rate identity and
retained conversion evidence before it can enter this spine; clients must not infer a conversion.

## Implementation Map

| Concern | Owning Surface |
| --- | --- |
| Posting command DTOs | `src/Meridian.Contracts/Ledger/AccountingPostingCommandDtos.cs` |
| Accounting book and rule-pack references | `src/Meridian.Contracts/Ledger/AccountingBookContextDtos.cs` |
| Instrument role, position, economic-event, and projection lineage contracts | `src/Meridian.Contracts/AssetOperations/InstrumentPositionDtos.cs` |
| Canonical asset accounting event, lifecycle, posted-impact, and lot-intent contracts | `src/Meridian.Contracts/AssetOperations/AssetAccountingEventDtos.cs` |
| Complete retained evidence identity and fail-closed validator | `src/Meridian.Contracts/AssetOperations/RetainedEvidenceIdentityDto.cs` |
| Instrument and Asset Operations projections | `src/Meridian.Instruments/AssetOperations` |
| MBS factor-paydown calculator | `src/Meridian.Instruments/AssetOperations/FactorPaydownProjectionService.cs` |
| Durable role, position, and economic-state projections | `src/Meridian.Storage/AssetOperations/IInstrumentPositionProjectionStore.cs`, `src/Meridian.Storage/AssetOperations/Migrations/002_instrument_position_projections.sql`, `003_instrument_position_projection_guards.sql` |
| Append-only Asset Accounting Event Spine versions | `src/Meridian.Storage/AssetOperations/IAssetAccountingEventProjectionStore.cs`, `src/Meridian.Storage/AssetOperations/Migrations/004_asset_accounting_event_spine.sql` |
| Journal evidence metadata | `src/Meridian.Ledger/JournalEvidenceReference.cs`, `JournalEntryMetadata.cs` |
| Durable write validation | `src/Meridian.Storage/Ledger/AccountingPostingCommandValidator.cs`, `PostgresLedgerJournalStore.cs` |
| Source-backed journal draft commands | `src/Meridian.FinancialOperations/Ledger/AccountingJournalDraftService.cs` |
| Accounting-basis projection handoff | `src/Meridian.FinancialOperations/Ledger/AccountingPolicyService.cs` |
| Authoritative event-to-candidate spine | `src/Meridian.FinancialOperations/Ledger/AssetAccountingEventSpineService.cs` |
| Atomic journal and tax-lot persistence | `src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.AtomicTaxLots.cs`, `src/Meridian.Storage/Ledger/Migrations/V_ledger_027__atomic_tax_lot_posting.sql` |
| Direct-lending event postings | `src/Meridian.Application/DirectLending/LoanAccountingProjector.cs` |
| Private-capital fund-event projection | `src/Meridian.Ledger/PrivateCapitalFundEventLedgerProjector.cs` |
| Operations Continuity candidate gate | `src/Meridian.FinancialOperations/OperationsContinuity/OperationsContinuityWorkflowService.cs` |
| Shared instrument-to-journal proof | `src/Meridian.Ui.Shared/Services/FinancialRecordExplorerReadService.cs` |

## Accounting policy and rule selection

Posting services resolve an accounting policy through `IAccountingPolicyService.ResolvePolicyAsync`
and choose a rule from its rule pack through `AccountingPolicyRuleSelector`
(`src/Meridian.FinancialOperations/Ledger/AccountingPolicyRuleSelector.cs`). Both are deterministic
and fail closed:

- **Policy precedence:** basis, pinned id and version, effective window and every scoped dimension
  must apply; then the most specific scope wins, then a default policy, then the latest
  effective-from date. Policies equal on all three are **ambiguous**: resolution throws
  `InvalidOperationException` and selects nothing. Policy-id spelling and retention order never break
  a tie.
- **Policy versions:** resubmitting identical content is idempotent. Replacing a retained version's
  content remains possible by design: the authority lease serializes it against in-flight postings,
  and retained automated-posting grants detect the divergence. Making retained versions immutable is
  an open governance decision.
- **Rule precedence inside a pack:** an explicit rule id (never substituted, and it must agree with
  any requested treatment and source event type), then treatment plus source event type, then
  treatment, then source event type. More than one rule at the deciding step is ambiguous. A
  single-rule pack's only rule is reported as the `SinglePackDefault` catch-all, and the journal draft
  carries an `ACCOUNTING_POLICY_RULE_DEFAULTED` info issue. Automatic posting never accepts the
  catch-all: it needs one exact, evidence-requiring, auto-posting rule for the source event type.
- **Inspection:** `ExplainResolutionAsync` returns the decision trace from the same evaluation:
  every candidate, marked selected, tied, out-ranked or excluded, with reasons.
  `GET /api/ledger/accounting-policies` and `GET /api/ledger/accounting-policies/resolution` and the
  `explain_accounting_policy_resolution` MCP tool expose it read-only, with ledger read permission.
  They need a `fundProfileId` and omit policies scoped to other funds. Inspection confers no posting
  authority.
- **Version comparison:** `AccountingPolicyVersionComparer`
  (`src/Meridian.FinancialOperations/Ledger/AccountingPolicyVersionComparer.cs`) compares two retained
  policy versions before a reviewer relies on the candidate. It reports policy field changes (basis,
  scope, effective window, rule-pack version), added, removed and modified rules, whether each change
  relaxes or tightens the approval, evidence and automatic-posting controls, and, for every source
  event type either pack names (plus any requested), the rule `AccountingPolicyRuleSelector` would
  select under each version and whether `RequireAutomaticPostingRule` would grant automatic posting.
  Findings carry stable codes: `candidate-routing-ambiguous`, `candidate-duplicate-applicability`,
  `routing-newly-unresolved` and `effective-window-tie` are critical (the candidate would refuse or
  cannot deterministically route); `automatic-posting-granted`, `governance-relaxed`,
  `rule-changed-without-new-version` (journal lineage records the rule version), `routes-to-catch-all`,
  `candidate-backdated`, `effective-window-overlap` and `effective-window-gap` need review.
  `GET /api/ledger/accounting-policies/comparison` and the `compare_accounting_policy_versions` MCP
  tool expose it with ledger read permission; a version scoped to another fund is reported as not
  found. The comparison activates nothing and never re-evaluates posted journals, which keep the
  policy and rule versions they recorded.

### Economic components in Rules Studio postings

One economic event often carries several measured parts: a $1,200 loan payment is $1,000 principal
and $200 interest; a bond purchase pays principal, accrued interest bought and commission in one cash
movement. Before this slice a Rules Studio rule could price lines only from the single event amount
(`SourceAmount`, `PercentageOfSourceAmount`, `FixedAmount`), or from a governed lot instruction
(`LotMutationComponent`), so a mixed event had to be split into artificial events or approximated
with fixed percentages.

- `AccountingRuleFormulaKindDto.EconomicComponent` resolves a line's amount from a measured component
  the event supplies on `RuleDryRunRequestDto.EconomicComponents` /
  `PostingRuleJournalCandidateRequestDto.EconomicComponents`. The formula id names the component; the
  formula value is unused.
- The vocabulary is closed (`AccountingEconomicComponents` in
  `src/Meridian.Contracts/Ledger/AccountingEconomicComponents.cs`): `component.principal`,
  `component.interest`, `component.accruedInterest`, `component.commission`, `component.fee`. Adding one
  is a reviewed code change because it adds a financial meaning, not an account mapping.
- `component.interest` is interest not recognized before the event (normally income);
  `component.accruedInterest` is interest already in, or added to, a receivable (a collection relieves
  it; a purchase records it). The caller states which applies from the event's accrual history, so a
  collection cannot recognize the same income twice through a rule choice.
- Measurement stays with the calculation owner. A rule maps components to accounts; remapping a
  component (for example capitalizing commission instead of expensing it) changes accounts, never amounts.
- Fail-closed controls (all critical; the dry run then generates no lines and no candidate posting
  command): `rule-dry-run.economic-component-missing` (a component the selected rule posts was not
  supplied; missing is not zero), `-unmapped` (a non-zero supplied component has no line in the selected
  rule, so it would silently drop out of the journal), `-unknown`, `-duplicate`, `-negative` and
  `-precision` (more decimals than the currency's minor unit). Rule configuration rejects an
  `EconomicComponent` formula whose id is not supported (`posting-rule.economic-component-unsupported`)
  and an allocation weighted by a component (`posting-rule.allocation-economic-component`). A component
  supplied as zero generates no line. Balance still applies: components that do not reconcile to the cash
  line leave the journal unbalanced (`rule.generated-unbalanced`).
- The generic post path rebuilds the candidate from the request, including its components, so a stale
  review is revalidated against the current rule and mapping, and a changed split under an already-posted
  source event is refused rather than replayed. Saved rule test cases and impact scenarios replay the
  components because they live on the dry-run request.
- `AccountingRuleFormulaKindDto.EconomicComponentTotal` resolves to the sum of the supplied components,
  for the single settlement line that moves the whole consideration (for example the dirty cash paid for
  a bond). It is valid only when every component moves cash the same way; a mixed event leaves the
  journal unbalanced and is refused. An event without components reports
  `rule-dry-run.economic-component-total-unavailable`.
- `component.withholdingTax` names tax withheld at source from income; it is never income.

#### Components fed from existing calculations

- **Bond settlement.** `AccountingEconomicComponentSources.FromBondSettlement`
  (`src/Meridian.FinancialOperations/Ledger/AccountingEconomicComponentSources.cs`) turns a verified
  `BondSettlementConsiderationDto` on a spine acquisition into components:
  - `component.principal` = clean consideration plus fees the retained bond-income terms classify as
    an eligible direct acquisition cost (the lot's cost);
  - `component.accruedInterest` = purchased accrued interest;
  - `component.fee` = the remaining fees, which the settlement posting guard posts as expense.

  The parts sum to the dirty consideration. `AccountingPostingCandidateService` and the spine's
  selection dry run feed them to the rule with a server-only `RuleDryRunRequestDto.EconomicComponentSource`
  (`[JsonIgnore]`, so a client cannot set it). A rule that maps no components ignores them entirely: its
  journal is governed by `BondSettlementPostingGuard` exactly as before, and drafts retained before this
  change rebuild unchanged. A rule that maps any component must map all of them. A caller-stated split
  that differs from the receipt is refused (`posting-candidate.economic-components-calculation-mismatch`).
  Component rules cannot yet post an ex-coupon purchase (negative purchased accrued interest); a
  pre-component rule still can.
- **Coupon recognition.** The coupon calculation already produces its own lines. Each line is named
  by the account role the calculation bound (`BondCouponBookAccountsDto`):
  - income → `component.interest`;
  - receivable or payable → `component.accruedInterest`;
  - tax → `component.withholdingTax`;
  - fees → `component.fee`;
  - cash → no component (it is the settlement).

  An instruction without retained account roles is not guessed at. The calculator nets accrual and
  collection on the receivable line, so that line's lineage says "accrued interest" without separating
  the two movements.

#### Per-line component lineage on posted journals

`JournalEntryMetadata.EconomicComponentLineage` (`JournalEconomicComponentLineage` in
`src/Meridian.Ledger/JournalEconomicComponentLineage.cs`) is a versioned, null-omitted field.
- **Contents.** It lists, for each line that carries a known component, the line index, component id,
  side, transaction-currency amount and who measured it:
  - `{source} via rule:{ruleId}/{version}` for a rule line, where the source is
    `bond-settlement-consideration:{model}` or `event-supplied`;
  - the calculation model version (for example `bond-coupon-recognition-v1`) for a calculation line.
- **Storage.** It is stored with the journal metadata (jsonb), so no migration is needed.
- **Validation.** `AccountingPostingCommandValidator` refuses a lineage that does not describe its
  journal: unsupported schema version, unknown component, duplicate or out-of-range index, wrong side
  or amount, or a missing measurement owner. The schema version is
  `AccountingEconomicComponents.LineageSchemaVersion` (1); readers interpret each journal under the
  version it was posted with.
- **Replay.** `RetainedPostingEquivalence` treats a changed or dropped lineage as a different posting.
  A retained journal without lineage, posted before the field existed, is judged on its lines alone and
  is never given lineage after the fact.
- **Where it is attached.** The lineage is written to the journal metadata, not to the candidate
  result or posting command, so drafted asset candidates retained before this change still rebuild to
  their retained fingerprints and post.

#### Operator inputs

- **Browser.** The Rules Studio dry run shows one input per component the selected rule posts, plus an
  optional event amount (`accounting-screen.economic-components.ts`). A blank part is not supplied and
  is never sent as zero. The components that dry run sent are carried into the journal candidate and
  any regression test case saved from it.
- **WPF.** The desktop posting-candidate preview offers the same inputs
  (`AccountingConfigureViewModel.EconomicComponents.cs`) over the same request contract.

Not covered yet for economic components:
- Servicer imports and broker confirmations do not yet supply components.
- The factor-paydown and amortization lot paths do not use them.
- Journals posted before the lineage field existed have none.

Not covered yet: the Postgres automated-posting grant store still applies its own exact-match rule
check (the storage layer cannot reference `FinancialOperations`). The in-memory policy registry is
not persisted.

## Validation

Focused coverage lives in:

- `LedgerJournalStoreTests.PostingCommand_ApprovedCommand_NormalizesWriteMetadataAndEvidence`
- `LedgerJournalStoreTests.PostingCommand_PendingReviewerState_RejectsBeforeAppend`
- `AccountingJournalDraftServiceTests.Scenario_AccountingClose_SourceBackedAccrualDraft_ReturnsGovernedWrite`
- `LedgerIntegrationTests.AutomatedJournalDraftProjector_PreservesEventAccountingMetadataAndTypedEvidence`
- `FactorPaydownProjectionServiceTests.Project_ShouldCalculateGoldenMbsPrincipalAndTypedLineage`
- `AccountingPostingCandidateServiceTests.BuildCandidateAsync_MbsFactorPaydown_RecalculatesPersistedProjectionBeforeDrafting`
- `AccountingPostingCandidateServiceTests.BuildCandidateAsync_MbsFactorPaydown_PremiumLotRelievesProRataBasisAndBooksTheLoss`
- `AssetAccountingEventSpineServiceTests.FactorPaydown_RequiresRetainedInstructionAndIndependentApproval_ThenPostsAtomicallyAndReplays`
- `AccountingEconomicComponentSourcesTests` (settlement and coupon component sources, pre-component rule pass-over,
  wire-spoofing refusal, component total)
- `RetainedPostingEquivalenceTests.ComponentLineage` (lineage replay, legacy journals, storage validation)
- `AccountingPostingCandidateServiceTests.EconomicComponents` (principal/interest, accrued-interest relief,
  purchase with accrued interest and commission, missing/unmapped/invalid components, saved regression
  replay, post/replay/duplicate refusal, rule revision history, hard-closed period)
- `AssetAccountingEventSpineServiceTests` (projection across all eight kinds, drafting authority
  resolution, evidence-only lifecycle-stage restrictions, positive-event-amount gates)
- `AssetAccountingEventSpineContractTests` (lifecycle contract plus acquisition, disposal, and
  correction lot-instruction branches)
- `AssetAccountingLifecycleSeparationTests`
- `AssetAccountingEvidenceSubjectContractTests`
- `InMemoryAssetAccountingEventProjectionStoreTests` (append-only store CAS, replay, fingerprint
  conflict, continuity, and posted-impact journal-authority fail-closed behavior)
- `AssetAccountingPostingEvidenceValidatorTests`
- `AtomicTaxLotJournalStoreTests`
- `WorkstationEndpointsTests` asset-accounting endpoint suite (projection, lifecycle, and posting
  candidate routes: trusted actor/tenant stamping, permission denial, and 501 when the spine
  service is absent)
- `WorkstationEndpointsTests.MapWorkstationEndpoints_SecurityInstrumentExplorer_ShouldExposePassportOperationsAndReportUsage`

Use the narrow test filter for this slice before broader ledger or Financial Operations validation.
