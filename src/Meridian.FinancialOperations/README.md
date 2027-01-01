---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-FINANCIAL-OPERATIONS
path: src/Meridian.FinancialOperations
status: active
owner_lane: Accounting and Ledger
last_reviewed: 2026-12-22
---

# src/Meridian.FinancialOperations

The [extension guide](../../docs/development/modularity-extensions.md) includes the shared statement connector fixtures and rejection cases.

[Statement ingestion](../../docs/architecture/modularity-ingestion.md) describes how a file
gets its parser, when a mapping becomes effective and how to retry interrupted imports.
[Aggregate variance review](../../docs/architecture/modularity-economics.md) explains the
retained scope, version, per-currency totals and decisions used during recovery.

`AccountingClassification` evaluates accepted statement activity against effective-dated
rule revisions and explicit operator decisions. The PostgreSQL decision log retains review
evidence, source revisions and original journal reservations. See
[statement accounting](../../docs/operators/statement-accounting.md).

`BrokerStatementCashService` verifies completed statement artifacts and consumes scoped
broker observations. `FileBrokerStatementCashStore` retains comparisons and claims.
`BrokerStatementCashMatcher` pairs statement transactions with a single broker cash delivery.
It compares original signed amounts within currency, preserves ambiguous and unmatched legs,
and separates trade, settlement and UTC posting dates. It never creates an accounting instruction.
See the [matching rules](../../docs/operators/reconciliation-operations.md#broker-cash-against-a-statement).

`FinancialImportBatchService` assembles bounded statement deliveries, checks independent cash and
position controls and publishes the selected period through the statement report workflow.
`FinancialImportReader` supplies the same accepted activity to recognition and close checks.
`StatementFetchCheckpointService` retains complete provider documents for a scoped retry.
See [period batches and recovery](../../docs/operators/reconciliation-operations.md#reconcile-a-period-from-multiple-deliveries).

Rule-generated journals keep the rule that produced them. `AccountingPostingCandidatePostService` stores
`PostingRuleEvidenceDto` (rule version, definition digest and whether the rule was activated) on first
posting, and `PostingRuleActivationOptions` can refuse rules nobody has activated. `PostedJournalRuleLineageReader`
reads the evidence back and never substitutes today's rule. See
[the rule behind a journal](../../docs/reference/accounting-configuration.md#the-rule-behind-a-journal).

`FinancingCostReadService` can retain the latest 50 events per visible account and currency
from the same population as the full-period totals. Only charged events affect charged net.
The limit is independent of statement paging and the borrow fee check. This read makes no posting.

The posted-balance explanation engine composes the exact retained comparison operands and
journal support into recorded activity drivers, unclassified movement and an explicit arithmetic
residual. It uses the ledger's normal-balance convention, preserves canonical instrument and
account/dimension identity, cancels identical inherited closing lines once and retains unresolved
entry counts even when their net is zero. It owns calculation only, with no posting or evidence
approval authority. Version 2 retains amount-bound support only for the exact fund/book/period,
journal, line and side, and refuses applicable evidence retained or reviewed after the knowledge
cutoff. General journal references remain unverified. See
[the domain contract](../../docs/domain/posted-balance-explanation.md).

The legacy external-GL review state store merges current retained documents across service
instances in one process and compares the observed record and review dependencies before publication.
The `AccountingSystemIntegrationService.State` partial owns the shared retention and dependency
checks. Reads refresh their local projections, and review packages pin their mapping contents. A changed
mapping or concurrent certification requires renewed review. Historical packages without that pin
remain readable but cannot receive a new certification. PostgreSQL destination-bound posting
packages, approvals, versions and receipts remain the production posting authority.

`registered-collections.json` adopts existing review documents without rewriting their records and
records which collections must survive restart. Missing or unreadable registered documents refuse
access; restore the directory from its backup rather than recreating empty review history. Back up
this marker and `registration-established` receipt with the three collection files. Empty collection provisioning permits an interrupted
first write to retry without treating a lost retained document as new. The file store still supports
one process per directory; it does not fence concurrent hosts.

`IntercompanyAgreementWorkQueueService` combines the authorized obligation monitor with durable
operational case history. Explicit observation, assignment, notes and state changes preserve first
seen, actor, evidence and source fingerprint under case-sequence/hash concurrency checks. A missing
finding never resolves a case. Approved guarantee caps remain separate from unavailable measured
exposure. See [agreement lifecycle casework](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#agreement-lifecycle-work-queue).

Operations Continuity workflows carry a `purpose`. A workflow without one remains a legacy `Close`
workflow; `SecurityMasterRevision` names one immutable Security Master revision subject with its
retained maker, source evidence and account/book/period authority, resolved on the server through
`ISecurityMasterRevisionWorkflowAuthority`. Revision workflows stay out of close listings and do not
consume the account/period close lane. They accept only the approval transitions: broker import,
ledger posting and other close transitions refuse with `WORKFLOW_PURPOSE_MISMATCH`. Approval must name
the exact `security-master-revision:{id}` subject, and the retained maker cannot be the reviewer. A
host that registers no revision authority cannot start one. An unknown purpose is never executable.

External-GL reconciliation projects each row's external trial-balance currency and resolved ledger
book currency separately. Unknown or absent source currencies remain null rather than inheriting
the legacy display fallback. This additive metadata lets the workstation preserve conflicting units;
the reconciliation calculations, statuses and retained snapshot hash inputs are unchanged.

Mapped CSV intake preserves the `coupon`, `interest` and `principal` classifications and explicit
receipt metadata through `StatementCanonicalRecord` into the canonical artifact. Reversal references
retain the original provider payment ID; splits name an obligation or projected flow rather than
guessing by an amount alone. The artifact writer keeps the legacy column order and emits the extended
receipt suffix only when needed. New optional DTO fields omit null from JSON, preserving legacy
serialization when absent. Canonical ingestion then validates identity and payment conservation before
the queue can consume this evidence. This transport does not approve an expectation or post a journal.
See [receipt import evidence](../../docs/operators/reconciliation-operations.md).

Mapped statement CSV rejects malformed quotes, null characters and rows whose field count differs
from the reviewed header. Validation and preview report blocking diagnostics, and commit refuses the
whole document before retaining evidence. Valid quoted delimiters and escaped quotes retain their
exact financial meaning. `StatementImportServiceTests.CsvMalformedTail_BlocksWholeImportThenAllowsCorrectedReplay`
proves a valid prefix cannot make a malformed tail complete and that a corrected retry retains exact
source bytes and remains idempotent after service restart.

`StatementHoldingEvidenceReader` proves whether an import holds the whole statement by reading the
retained file again and comparing the rows. The rows it reads also carry `StatementInstrumentTerms` (asset class,
contract size, accrued interest), which are never written to retained evidence. The IB Flex reader skips `BASE_SUMMARY` cash rows, which
restate the currency rows as one converted total.

Statement transaction reconciliation pairs retained external IDs first within the authorized account
and statement window. Economic, date, and identity conflicts preserve both evidence references
for review. Transactions with an ID missing on either side can use a unique configured fallback
pair or settlement group. Competing candidates become one ambiguity break with the associated
source evidence. Recovered Alpaca FILL activity carries its provider identity to the journal.
Historical Meridian-generated fill IDs have no provider identity and remain eligible for fallback.
Casework keeps its existing operator review and approved adjustment path.

The intercompany obligation monitor enriches the existing posted balance schedule with canonical
legal expiry, coverage, lifecycle and guarantee observations. Its default expiry horizon is 30
calendar days; retained source versions distinguish current, stale and unavailable evidence. The
close companion remains advisory and does not change existing schedule blockers, journal controls
or exact consolidation rule versions. See
[monitoring boundaries](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#obligation-monitoring-and-structured-legal-terms).

Expiry warnings follow continuous approved legal coverage across effective-date boundaries, retaining
gaps and termination instead of reporting superseded raw end dates.

`BondIncomeService` resolves actual account/book/lot and adopted US GAAP policy before previewing or
preparing `bond-income-us-gaap-v1` instructions. Eligible direct costs, purchased accrued interest,
coupon income, premium/discount and observed indexation remain separate. Coupon recognition prepares
signed receivable/payable and source-verified cash clearing through the canonical event spine and
atomic posting boundary. Raw model economics remain separate from versioned ten-decimal booked
targets and their retained rounding residuals. Native cash retains its currency minor units. See [policy adoption and review](../../docs/operators/bond-workflows.md).

Held coupon accrual uses contractual earned interest rather than a new purchaser's ex-coupon
invoice adjustment. Terminal principal pins earned rights independently of bank cash timing;
later cash and typed reversals verify the original entitlement, source allocation and complete
native journal history. Unreconciled manual coupon accounting blocks further clearing. Exact
canonical noncash amortization remains distinct from coupon recognition and cash consumption.

Explicit acquisition-captured accrual v2 separates the active period from earlier unpaid earned
coupons, retains purchased-interest rounding adjustments at their native boundary and keeps clean
EIR recurrence independent of receivable/payable balances. Legacy preparation refuses unsafe lag
windows without reinterpreting prior instructions or reversal authority. Generated posting always
uses the canonical human-origin gate before storage and the existing independent approval checks.

Intercompany accounting profiles link to the canonical legal registry through exact approved
GUID/version/payload-hash pins. Legal terms and independent legal approval remain in that registry;
profiles own operational templates, party-book/account mappings and bounded validity only. Native
legal line dimensions and accounting-profile dimensions remain separate through storage, review,
source evidence and both workstations. See [the implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

`ConsolidationTransitionService` reviews membership cutover into a new empty dedicated reporting
book. Source/mapping/rate changes stale the preview; independent approval preserves old history and
opens the new gross-derived target without carrying old overlays. Former-member exposures remain
gross and explicitly non-eliminable; unapproved member or replacement-book changes remain blocked.

`IntercompanyBalanceScheduleService` projects actual posted due-to/due-from amounts with
approved agreement/account revisions and separately approved legacy attribution receipts.
It follows authorized counterpart and consolidation source books, keeps opposing creditor/debtor
directions separate, and reports missing mappings explicitly. Terms supply no balances.
The close cockpit consumes this structured schedule instead of intercompany keywords.
NetSuite guarded export review retains its schedule hash and rechecks mapping completeness
and freshness alongside the existing external NetSuite evidence requirements.

`IntercompanyFeeAccrualSourceBuilder` builds the fixed management-fee source draft with direction from the
agreement's declared roles and detects overlapping posted fees; `IntercompanyLedgerPostingAuthority`
re-resolves every fee slice's authority before review or posting. See
[governed fixed management fees](../../docs/domain/intercompany-agreements.md#governed-fixed-management-fees).

`IntercompanyLedgerPostingAuthority` also re-reads every fixing a floating accrual pinned, so a value
re-approved after drafting stops the draft before review or posting; the source builder retains the
computation's own rule version. See [floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

`IntercompanyBalanceConfirmationRules` and `IntercompanyBalanceConfirmationService` pin both sides'
posted schedule balances for one approved accounting profile at a date, then record confirm, dispute
and resolve steps against the exact version and balance digest shown. Advisory only; close is
unchanged. See [reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

`IntercompanyAccrualSourceBuilder` reads compounding facts (posted accrued-interest balance and standing
accrual windows) and re-verifies them before review or posting. See [periodic compounding](../../docs/domain/intercompany-agreements.md#periodic-compounding).

`IntercompanyAccrualScheduleRules` hold the maker-checker transitions of accrual schedules: active only once
someone other than the proposer approves, rejected or disabled with a reason. See
[opt-in accrual schedules](../../docs/domain/intercompany-agreements.md#opt-in-accrual-schedules).

Intercompany services own approved accounting-profile revisions and governed counterpart templates;
canonical legal terms and independent review remain in Application/FundStructure.
Consolidation dispatches exact book policy versions: retained v1, stable-role/N-entity v2, whole-book
reporting translation v3, and separately enabled income elimination v4. Legacy adoption may create
reviewed overlay reclassification but never changes source journals. Missing authority blocks output.
See [versioned consolidation](../../docs/domain/intercompany-consolidation.md); current tests and
Windows evidence remain separate from source implementation status.

Unreadable operations-close snapshots report the exception type without the workflow path,
identity or exception payload. Reviewed posting candidates require trusted human authority before
store access; nonhuman and undefined origins cannot append a journal.

`AccountingPostingCandidatePostService.PostAttestedCashDividendCandidateAsync` is a distinct,
default-denied cash-dividend path requiring a live native producer lease. It rebuilds the retained
candidate through existing accounting authority, checks the declared receivable/income account
roles and current open-period version, then retains `PreparerAttested` and `Posted` stages with the
journal in the native transaction. It creates no ordinary `ApprovalId` or `Approved` stage and grants
no lot, correction, short-position or FX authority. Ordinary candidate posting still requires an
independent reviewer.

New non-lot corporate-action candidates retain the unique active Security Master ticker selected
by the server. The existing candidate engine uses that retained authority on mapped accounts and
native lineage; caller-selected symbols remain refused. Cash-dividend posting checks the exact
retained symbol and Security Master version again through the native lease transaction. Missing,
ambiguous or changed symbol authority blocks posting; historical ordinary drafts with no retained
symbol keep their existing rebuild behavior. The native lineage guard remains authoritative.

Operations Continuity refuses reserved W14 preparer-assertion references when disposing a break
or reopening a controlled workflow. These refusals preserve the current workflow state and its
ordinary approval requirements; legacy opaque references still do not prove independent review.

Journal construction and accounting/reporting projections carry optional agreement ID/version
provenance through the existing dimensions. Conditional hash/grouping suffixes retain legacy
identities for unreferenced lines. Legal provenance alone grants no accrual or settlement authority. Accounting profiles and
account-role controls govern counterpart drafts and versioned consolidation, while native
legal-only lines retain their separate advisory coverage. See [intercompany agreements](../../docs/domain/intercompany-agreements.md).
`IntercompanyAccrualSourceBuilder` holds the pure pieces of the governed loan-interest accrual
(ADR-028): profile authority by day, principal read from posted `Loan`-profile journals, posted-window
overlap detection and the evidence-pinned source draft. It posts nothing; the counterpart still
arrives through `IntercompanyProposalDraftBuilder` after the source journal commits.
Counterpart and counterpart-reversal drafts label their treasury context with
`IntercompanyProposalDraftBuilder.MirrorFundEventType`; it classifies the draft and is not a fund event.

The asset-accounting event spine freezes an optional canonical redemption disposal instruction
at projection and requires the same instruction at drafting. Selections are compared by their
retained ordinal; every selection and instruction field remains exact. Approved candidates reuse the
existing atomic disposal authority to relieve full quantities and bases together with their
journal. Historical events omit the optional member and preserve their retained fingerprints.
Adopted bond scheduled principal uses its separate governed paydown instruction to preserve
scheduled basis relief without also applying disposal treatment.

The reconciliation engine rethrows caller cancellation during Security Master lookups instead of logging a warning per remaining security and returning a partial lookup.

`AccountingSystemIntegrationService.GetLatestImportAsync` returns the latest persisted import; when
none exists it returns an unpersisted `Previewed` result and does not cache it, so the GET-backed
latest-import and latest-reconciliation reads have no side effects.

`PrivateCapitalLifecycleService` coordinates commitment revision review, effective approved terms,
pro-rata call previews, and retention of the exact reviewed plan over `IPrivateCapitalStore`.
Previews allocate over posted calls effective by the notice date, then validate the full approved
commitment/issuance timeline, including future reductions and later posted calls.
The first slice supports one fund/book/currency per call. It does not reserve capacity at preview
or post journals itself. Missing evidence and unmatched historical capital activity block adoption
until opening reconciliation; no legacy commitment balances are guessed or automatically migrated.
Approved retained terms establish the source-backed investor/capital-account mapping for this slice;
an approved capital account cannot be rebound to a different investor across commitments.

Canonical Operations Continuity commits retain a versioned snapshot of all five required close
gates in the same audit/state transaction. Snapshot-bearing events use an explicit v1 hash envelope;
events without snapshots preserve their original canonical hash bytes. Upgraded readers verify
mixed chains and reject mutated, stripped or unknown snapshot formats. Readers must deploy with
the new writer; older hash validators intentionally refuse the new envelope. Legacy audit events
and nontransactional paths remain explicit history gaps, with no reconstructed or backfilled task
counts. Burndown observations retain workflow versions and break across missing coverage.

Statement import reviews retain normalized row identities, exact decimal display values, source and
executed-mapping hashes, and the authorized tenant/company/account/period/accounting scope. Commits
revalidate that binding before applying explicit row dispositions. Exclusions require reasons and
cannot bypass parse, account, currency, or size errors; sources with supplemental financial evidence
remain non-excludable until exact dependent-row mapping exists. Paged row outcomes retain the
executing actor and disposition receipt. Physical source row numbers remain unavailable when the
connector has not supplied them.

Accounting provider discovery translates the typed ownership-required refusal into an explicit disabled
row while retaining unrelated provider rows. Configuration and storage failures remain errors. Default
QuickBooks, Xero and NetSuite imports cannot consume owned credentials until their runtime selects an
authorized tenant/connection; selected-connection verification does not grant import authority.
IB Flex remote retrieval resolves the guarded legacy-runtime credential-store key. Owned families
cannot use unassigned credentials after rollback. Hosts without that guard, authoritative configuration
or vault service keep file parsing available while remote retrieval remains unavailable.

New declared-bond amortization previews select `canonical-lot-amortization-v5`, using the same coupon, stub, accrual and discount-time calculator as analytics. Settlement verification requests the retained analytics model version. Quote-derived receipts also retain the immutable price selector and its pricing-account scope, then replay that selector instead of substituting a manual clean price. The selector must agree with the hash-bound price-selection manifest entry; missing or inaccessible quote evidence blocks verification. Optional replay fields are omitted for manual-input receipts, preserving their retained fingerprints. Existing review, period controls, balanced posting and immutable lot/journal boundaries remain authoritative.

`CanonicalLotAmortizationService.PreviewExtendedAsync` explicitly selects v3 remaining-face
amortization and/or automatic yield-to-worst. It retains the complete comparison for independent
review; posting recomputes it from the locked lot and Security Master evidence. This service
cannot approve or post. Reversal preparation preserves the original calculation version/policy.
The existing event spine now carries direction through short opening/cover candidates, matching
liability credits/debits to positive retained quantities. The atomic store certifies complete
cash/liability/result economics; approvals, period control and exact replay remain shared.
Projection retains explicit direction before drafting; the candidate cannot change it or use an
opposite-side position. The canonical relief guard also checks the carrying account's type.
A short-correction reversal must invert the posted journal line for line:
`ShortCorrectionGuard.IsExactInverse` consumes each reversal line at most once, so duplicate
economic lines need distinct inverses and one reversal line cannot satisfy two posted lines.

The camt.053 and BAI2 connectors emit the closing booked balance by default; only an explicit
`StatementBalanceRole.Opening` (used by shadow onboarding) emits the opening balance instead.

OFX/QFX imports decode UTF-8 strictly and block the entire import on invalid bytes. An OFX 1.x
`ENCODING:USASCII` / `CHARSET:1252` header is accepted only with ASCII-only content; non-ASCII
legacy encodings are unsupported. Other or incomplete OFX encoding declarations and non-UTF-8 or
malformed, duplicate or misplaced XML declarations block rather than guess. Other processing
instructions, including `xml-stylesheet`, are not XML declarations. An XML declaration without
encoding defaults to UTF-8; undeclared input is also interpreted as
UTF-8; valid UTF-8 bytes alone cannot identify a misdeclared legacy export. Synthetic regression
fixtures cover the policy; live institution compatibility is untested. LibOFX informed the encoding
research only: this implementation does not copy LibOFX source.

All six shipped statement connectors capture executed mapping semantics at parse time. Display labels and review notes do not change that fingerprint; fields, activity mappings, culture, date formats and CSV options do. The retained import supplies comparison proof on replay. Legacy artifact upgrade verifies the original shape and adopts retained bytes without inventing mapping evidence.

Configured reconciliation assignment ranks every available tolerated dimension by its own allowed variance: quantities, cash or market value, observed price, and settlement distance. Missing one-sided prices remain unavailable. Rule-list precedence and retained applied-rule evidence are unchanged.

`AccountCashReconciliationService` adds a bounded two-source cash-balance continuity aggregate.
Exact tenant/company/account/book, source identities and currency determine a stable case;
amounts, row IDs and tolerance versions remain observation evidence. Corrected sources change
or clear the same case after restart, retaining ownership, UTC calendar-day aging and prior
resolutions. Each run freezes original source rows, normalized balances, complete executed
tolerances and canonical matching evidence for deterministic replay. Missing/partial populations,
duplicate balances, unrelated accounts and changed source identities fail closed. Distinct evidence
references and original row payloads are required for independence. Each scoped source/version
binds its complete normalized source content across all retained runs; rebinding is rejected under
the store lease before any case changes. Unchanged revisions can be reused; corrections require
new versions. Null cash-tolerance entries are rejected before rule evaluation. Explicitly
provision `FileAccountCashReconciliationStore.InitializeAsync` before use; loss of retained state
cannot silently restart history. A retry adopts only a valid empty state left by interrupted
provisioning; unmarked retained history still requires recovery. The store partitions retained runs
and cases per exact tenant/company/account/ledger-book scope into content-hashed
`scopes/<sha256>.json` files with per-scope locks and a `scope-index.json` registry under
`reconciliation/account-cash-continuity`, so one scope's corruption or size never blocks another's reads
or mutations (provisioning validates every scope and baseline, so it fails store-wide until the
corrupt scope is restored, and a corrupt or missing index or marker blocks the whole store); a legacy single-file `state.json` is split
losslessly and renamed `state.json.migrated`, and a `.migrated` file left beside a lost layout refuses
provisioning rather than restarting history (a scope it retains is never treated as new while its scope
file is missing). A validated mutation commits its first scope file and then its
registration under one store lease regardless of request cancellation, and an interrupted first commit
is completed by the next provisioning or scoped use, and every store read shares delete
so concurrent atomic replacements succeed on Windows. Corrupt or
missing initialized state raises `InvalidDataException`, and each writer lease times out after 30
seconds with `TimeoutException`. The data root remains host-local (PostgreSQL is the multi-host
follow-on). The migration is automatic and one-way: a pre-partition binary fails every operation once
the legacy file is renamed, so stop every process on the data root before deploying, never mix
pre-partition and per-scope binaries on one data root (rolling restarts included), and roll back only
by restoring the pre-migration backup, which drops records captured after the migration. Source
clearing confers no governed close approval.
See [account oversight evidence](../../docs/domain/account-oversight-evidence.md) and
`AccountCashReconciliationContinuityTests` for the first `W10-RECON-001` acceptance slice.
Migration also retains per-scope baseline envelopes in `migration-baselines/<sha256>.json`.
Scoped operations compare only their active file and baseline; provisioning cross-checks the full
`.migrated` artifact and all baselines before writing recovery state. Older partitioned layouts
materialize these baselines during provisioning, or once per scope under the store lease on first
access after verifying the active prefix. A corrupt baseline affects its scope; a corrupt global
artifact refuses provisioning and cold bootstrap while existing scoped baselines remain usable.
A nonempty baseline proves its active file previously existed: if that file is missing, migration
refuses reconstruction even if its index entry was also lost. Restore the scope files, baselines,
index and marker from the complete backup set; retained baseline-only history cannot be provisioned
as empty, including beside an empty unmarked legacy file. A baseline is committed only beside its
scope's active file (first-time use after migration validates the scope but persists no baseline until
its file exists), so any baseline whose scope file is missing is lost history, even an empty one:
provisioning answers `409` beside a lost marker and index, and `503` while the marker survives.
Retained migrated runs must remain an exact prefix of the active scope document. Migrated cases
retain their identity and observation/assignment prefixes; subsequent observations, assignments,
resolution and reopening may advance the current case metadata. Provisioning, reads and writes
refuse contradictory or incomplete restored histories, even when each file has a valid hash.
Migration refuses any registered scope whose file is missing before writing recovery state;
a stale legacy snapshot cannot reconstruct post-migration activity.
Tolerance profile IDs and versions also bind immutable complete rules across the scoped history.
Owner assignment timestamps cannot precede the latest case observation or assignment.
New runs also require at least one cash rule, no null position/transaction rules, a run ID that round-trips replay routes, a business date no earlier than the retained head, and JSON payloads that stay distinct after reformatting or property reordering; these admission rules apply only when a new run is accepted, so runs retained before them still replay and re-submit idempotently. Decimal overflow during comparison is rejected as invalid input.

`AccountingPostingCandidatePostService` passes the retained approved Security Master and position
versions into new atomic acquisitions/disposals. Storage revalidates and holds that authority in
the posting transaction. A replay may omit the new reference-version field only when the complete
historical command fingerprint equals the immutable retained receipt; new receipts cannot
downgrade their version assertions. This additive internal handoff adds no workstation request
field or schema migration. Drain older writers when deploying the stricter new-write admission.
Separate journal/atomic compositions may lack optional receipt reads. In that case the service
keeps the approved version assertions and delegates replay/collision validation to the atomic
writer; only a readable exact receipt can authorize the historical omitted-version shape.

The asset spine's `Approved` stage attests governed approval evidence after both its actual human
review and its actual retention. Its timestamp is the latest of those evidence timestamps; the
authenticated decision receipt and evidence `ReviewedAtUtc` keep the original decision time,
while `RetainedAtUtc` keeps the real artifact capture time. Neither can be in the future at posting.
An already retained equal-time approval keeps its original stage bytes and exact replay identity.

An exact factor-paydown retry resolves its immutable journal and atomic mutation receipt before
rebuilding against the now-mutated lots. The original Drafted candidate, scoped approval evidence,
journal lines and full storage command fingerprint must still agree. Missing or conflicting receipts
block recovery; this path cannot recreate missing financial history. New postings retain their
current lot, model, policy and period checks.
Replay compares stored timestamps through Storage's existing PostgreSQL-precision comparison,
then restores the exact original retained timestamp and preview decimal representation for command
fingerprinting. It does not substitute the current clock or recalculate the original lot state.

The bounded lot acquisition/disposal spine resolves a Long or Asset book position before retaining
a projection or drafting a candidate. A Short, Liability or unknown side cannot acquire the long
writer's accounting semantics merely by supplying positive quantity. Explicit short lot
instructions remain refused pending direction-aware opening, cover and reporting authority.

`Consolidation/ConsolidationService` resolves two directly wholly owned entities from authoritative
effective-dated ownership, compares reciprocal receivables/payables using posting entity and
counterparty, and produces evidence-bound drafts through the typed `ConsolidationElimination`
policy rule. Same-currency Primary books only; unmatched balances remain explicit. Read
[the first-slice contract](../../docs/domain/intercompany-consolidation.md) for exact chart,
perimeter, correction and currency limits.

`PostgresConsolidationPostingAuthority` revalidates the complete reviewed evidence at the durable
append boundary while holding the configured ownership store's read lease and the accounting
policy service's mutation lock. Both leases survive until the ledger transaction commits. A changed
perimeter, currency, source-book mapping or policy requires a new draft and renewed review; a caller
cannot bypass this check by appending directly to the journal store.

`Onboarding/OnboardingWorkspaceService` owns bounded accounting onboarding across required dates.
Comparisons retain full source payloads, exact mapping versions, criteria and predecessor hashes.
Balance, position and NAV differences retain new/persistent/resolved lineage, owners and evidence.
Missing observations cannot resolve a previous difference. Corrective captures append to the same
date; readiness uses the latest capture for every required date, while earlier results remain
replayable. Independent reviewer decisions bind the current data revision. Frozen packets include
blocked states and complete retained history; they confer no accounting authority.

The `OnboardingWorkspaceService.Shadow` partial adds shadow-mode onboarding (W11-SHADOW-001). An owner
designates the workspace's ledger book as a shadow book. Incumbent opening balances are imported
through `OpeningBalances/OnboardingOpeningSources.cs` (camt.053 OPBD / BAI2 010 via
`StatementBalanceRole.Opening`, an administrator opening-pack CSV, or a retained GL trial balance)
into a separate opening comparison lineage. Each import records `OpeningKinds`, the required kinds it
supplies, and compares only those; complementary sources combine, using the latest import per source
kind, and readiness lists any required kind no source covers. Explanations clear a difference only for its exact
amounts; `MeridianError` never clears and `Timing` lapses after its reversal date. A parallel-run
certificate requires reconciled opening balances, every required period clean and independent
review. Only an independent designated reviewer can promote, with a certificate that still matches
the current revision, and every step is recorded in a hash-chained audit trail.
`OnboardingBookOfRecordGuard` implements `IBookOfRecordGuard` over retained workspaces.
`OnboardingWorkspaceRetention` holds the retention rules every store applies: hash chains verify on read,
history only grows, versions advance once, and scope and final decisions are fixed.
`PostgresOnboardingWorkspaceStore` retains workspaces in `ledger.onboarding_workspaces` (`V_ledger_072`).
A partial unique index lets at most one workspace per tenant hold a ledger book in shadow mode or
promote it, across processes, and retained rows cannot be deleted.
`FinancialOperationsCommandCenterReadService` adds a `shadow-agreement` close-readiness contributor when
a book-of-record guard is composed:

- a book of record is `Ready`
- a shadow book or withdrawn trial is `Blocked`, with clean-period and unexplained-difference figures
- an unreadable status is `Unavailable`

Both banking services refuse to approve a payment intent bound to a ledger book unless
`IBookOfRecordGuard` reports that book as the book of record (`PaymentBookOfRecordBinding`, `409`); a bound
intent on a host without the guard is refused. Unbound legacy intents carry no book to check.

`AccountingSystemIntegrationService.Onboarding` adds a read-only capture seam over an already
retained import and explicitly selected certified mapping. Existing GL reconciliation runs against
a private retained ledger snapshot. Mapping content and full decimal payloads are retained without
using the legacy rounded import hash as the onboarding content identity. See
[onboarding procedure](../../docs/operators/external-gl-providers.md#bounded-onboarding).

`AccountingReportPackageService.BuildPackageAsync` requires every financial input on the request:
beginning capital, contributions, distributions, realized gain/loss, NAV and currency. A missing or
null input throws `ArgumentException` naming each one (the ledger endpoint returns 400) before any
package is built; it is never filled with 0 or USD. Explicit zero amounts are accepted, and the
currency is trimmed and upper-cased. Focused proof: `AccountingReportPackageServiceTests`.

`AccountingClosePreparationService` captures immutable versions of close configuration and previews
them against authoritative ledger books and periods. Deadline rules specify a period anchor,
calendar/business-day offset, and subsequent weekend/holiday adjustment using an explicit retained
calendar. Owners require confirmed mappings; accounting policy differences require review.
Creation starts fresh workflow controls and evidence requirements while leaving source approvals,
reviewed evidence, journal references, and locks in their original period. A durable creation claim
and process-independent lease make retries resume one workflow. Preview fingerprints reject changed
source or target authority; an already retained configuration recovers its original creation receipt.
Ambiguous interrupted starts retain their claim and require recovery instead of creating another plan.
`OperationsContinuityWorkflowService.StartPreparedWorkflowAsync` supplies the atomic fresh workflow
and exact-identity recovery boundary. Focused proof lives in `AccountingCloseServicesTests.Preparation`
and `OperationsContinuityWorkflowServiceTests.PreparedStart`.

`OperationsReviewedAutomationProjection` owns the read-only automation review stages, allowed and
prohibited action guidance, and evidence-linked artifacts projected by
`OperationsContinuityWorkflowService`. The workflow service retains transition, audit, posting,
and close authority; the projection consumes retained state without writing it. Focused proof
lives in `OperationsReviewedAutomationProjectionTests`, with service integration covered by
`OperationsContinuityWorkflowServiceTests`.

Statement reconciliation composition supplies the shared `IAtomicFileWriter` to the canonical
statement store so committed imports use Storage-owned directory durability without an
Infrastructure-to-Storage reference.

`CanonicalLotAmortizationService` prepares read-only canonical face-lot projections from authoritative lot/reference records. Optional workstation postures may construct the service with absent stores, but preview requires ledger, Security Master, and book-position authority and refuses missing stores before any read. `AccountingPostingCandidatePostService` carries an `Amortize` instruction through the existing event-spine and independent approval rail to atomic journal/basis posting; the service itself cannot approve or post.
`CanonicalLotAmortizationService.PreviewReversalAsync` derives an inverse from the immutable original lot mutation and refuses intervening lot changes. Drafting verifies the original snapshot and requires rebooks to reference a retained atomic reversal; independent approval remains mandatory. Reversals after reference changes require newly reviewed current Security Master evidence. Original retained journal lines and the prior lot snapshot determine inverse economics, including for a historical calculation-version receipt. New ordinary postings retain the current calculation-version requirement.

A retained amortization correction may project current reference identity after the security becomes
Inactive or its effective window changes. Drafting permits that reference state only for an exact
retained reversal, with the corrected amortization bound to the same security and position. The
current reference version and currency, immutable original batch, unchanged lot and independent
approval remain required. New amortization and rebooks retain the Active/effective reference gate.
The authoritative position must retain the correction event and its exact evidence before
projection. Fresh reference evidence preserves its observation date, including after the original
accrual date, while event and approval evidence remain bound to that accrual date.
Reversal journal lineage records the reviewed current reference status and version; an Inactive
reference is never relabeled Active to satisfy the ordinary journal gate.

New amortization postings require the current calculation version before approval is retained.
Historical unversioned instructions remain readable for exact receipt replay; unposted legacy
drafts require a fresh preview.

For an unchanged one-for-one Reg S/144A face exchange, preview resolves the successor's immutable
birth receipt and the predecessor amortization it retained. That evidence becomes an optional,
versioned continuation in the reviewed instruction. Existing acquisition dates, original schedule,
yield and FX drive the calculation; the exchange does not restart amortization. Missing receipts,
changed terms/references, successor chains and other action types cannot supply this continuation.
The existing independent approval and atomic posting workflow remains the only posting authority.

The amortization event-spine path retains its existing requirement that the Security Master currency
equal the event's functional currency. The atomic lot boundary preserves acquisition currency and
FX, but this delivery does not extend the event spine's cross-currency workflow. Current-basis
disposal relief is supplied by the separate PR #3050 implementation; these amortization corrections
preserve that relief path and its retained acquisition facts.

`FundAdministration/RecurringJournalState.cs` and `RecurringJournalDocumentSession` own versioned
recurring schedules and templates, exact source evidence, one claim per schedule/effective date,
and retained outcome history. `PostgresRecurringJournalStore` (selected when a ledger database is
configured) holds a PostgreSQL advisory lock across claim, intake and completion, so runners on
separate hosts share one authority; `FileRecurringJournalStore` uses a filesystem lease for hosts
sharing one data root. Retries preserve the deterministic draft identity. Changed definitions block existing
claims until exact retained definitions are explicitly restored with an actor and reason.
Calculated source additions also require a write-once evidence digest on the occurrence, retained
independently of the journal draft. An unpinned pre-existing calculated draft requires trusted
provenance repair; recovery cannot adopt its contents as authority.
Initialization is explicit, and missing or corrupt initialized state fails closed. The runtime
uses the existing PostgreSQL ledger for authoritative periods and governed reopens; the historical
`FundAdministrationControlService` calendar and lock methods remain in-memory primitives, not
runtime authority. See [Recurring Journal](../../docs/domain/recurring-journal.md) and
`RecurringJournalStoreTests` / `RecurringJournalPostgresStoreTests` / `RecurringJournalRunnerTests`
for recovery and evidence boundaries.

OFX account identity is scoped to the containing bank, credit-card or investment statement.
The parser does not borrow an account from a sibling statement or unrelated row. Missing,
blank or conflicting statement headers cannot supply account evidence. The document-level
account summary is populated only when every emitted row shares one nonblank account;
connector validation and import authorization retain responsibility for rejecting invalid rows
and mixed-account imports before evidence retention. Conflicting repeated account tags remain
invalid even when a later tag repeats the first value. The tokenizer recognizes all XML whitespace
before attributes, and mixed accounts produce a blocking connector issue during preview and
validation as well as import.

OFX canonical rows retain the containing statement's `CURDEF` currency when no row-level
currency is supplied. The parser does not borrow currency from another statement; explicit
row evidence takes precedence. Missing currency remains absent for downstream refusal.

OFX imports contain one statement section. Multiple bank, credit-card or investment sections are
refused during validation and preview even when they name the same account or include an empty section.
Case-equivalent account identifiers remain valid within a single containing statement.

Statement preview, validation and commit require currency from the shared recognized-code catalog
before retaining connector artifacts, including supplemental account, tax-lot, and borrow-position
evidence. Activity events retained only as activity evidence, such as IB Flex commission details,
need their own recognized currency; an event mirrored by a canonical row may rely on that row's
proven currency. Canonical CSV and bank connectors apply the same catalog;
BAI2 validates before converting minor units, including zero-decimal UYI and four-decimal CLF/UYW.
Recognized units with no defined ISO minor-unit scale are refused for BAI2 integer amounts.
Pence and other minor units (`GBp`, `GBX`, `ZAr`) are refused before the catalog check, in every
connector and in opening-balance, trial-balance and journal files: one code covers several amounts in a
row, so which of them are in pence cannot be proved. Nothing is converted.
A statement file retained before this rule still resolves to its run, receipt or bank batch when the same
bytes are sent again in the same scope. `StatementSourceDocument.RetainedReplay` selects that earlier
reading, and it is used only after the retained result is found. No new run is created from it, and
no bank publication unless the retained run already names its receipt. A comparison that never finished
is not resumed from it, and the result warns that the amounts may be 100 times too large.
A bank batch retained before publication receipts existed is returned as it is, without staging a delivery that
would compete with it for the date.
A staged or retryable bank delivery is checked against its retained bytes before its first receipt. If a
currency field states a minor unit of the account currency, it ends as `Conflict` with the failure code
`MinorCurrencyUnit`. A delivery that already has a receipt keeps it.
The statement-run matcher keeps a minor unit in the internal book apart from the major currency. Only
those runs get a new comparison-policy fingerprint; a run retained under matcher v4, v5 or v6 replays
under its own rules and keeps its result.
Historical currencies remain available for statement evidence. Service-level diagnostics omit a
source row when the connector has not retained that identity.

Alpaca trade fills may inherit explicit USD from the same account's verified portfolio evidence,
through both legacy fills and rich Trade/TradeFill activities. Explicit activity currencies remain
authoritative. Missing or non-USD account evidence cannot supply a fill currency; cash, dividends,
fees, corrections, and busts still require their own currency evidence before import retention.
Legacy fills with a zero quantity or nonpositive price are refused, because an omitted JSON amount
deserializes as zero. A portfolio snapshot counts as complete evidence only when it is explicitly
marked complete and lists no completeness issues. In IB Flex, an explicitly blank amount that
would otherwise default to zero (cash and activity net amounts) is refused as malformed.

Statement runs pass the accounting scope retained on their import to the internal population
provider, preserving the fund, ledger book, and exact period selected by governed intake during
matching. `StatementRunWorkflowServiceTests` covers that scope handoff.

Accounting-system export package creation, certification, and manifest reads call
`IAccountingSystemExportValidator` when the selected provider implements it.
Xero and NetSuite use this seam to require current live import scope and their
own retained control evidence in addition to the existing mapping, reconciliation,
and human-origin checks. Successful certification never enables posting.
Live GL reconciliation projects all retained Meridian history through the report date
using the imported trial-balance basis, including the provider's income year and
retained-earnings carry-forward. Gross activity within the requested inclusive dates
is retained separately and is the only amount used for generated export review lines.
Hashes cover both the basis and activity, so later journal changes invalidate stale
certifications even when closing account balances remain equal.
Reconciliation requires matching provider and ledger-book currencies, including
zero balances omitted from the provider report. Export review retains Meridian's
currency; a mismatch blocks provider certification even when balanced reconciliation
is not requested. No implicit currency conversion or relabeling is performed.
Journal accounting effective dates control both report and export windows; legacy
entries use their UTC event date. Live accrual reports require a resolved Primary
or Gaap ledger book; Cash, Tax and Statutory books are unsupported at reconciliation
and every export boundary.
Live reconciliation resolves imported account IDs through the scoped certified
mapping, including income-year classification and retained earnings. Export review
uses its selected profile at every boundary. Ambiguous many-to-one mappings and
collisions are rejected. Meridian period-close journals and their reversals are
excluded from provider-basis balances and gross export activity.

Statement matching requires compatible transaction currencies even when a security or external ID
is present, including every split leg. Explicit FX conversion normalizes amount and observed price
before matching; missing rates retain source currencies. Configured rules use their complete existing
quantity, amount, basis-point, settlement-window and price evaluators. Exact pairs precede exact splits;
then declared rule order controls matching, with pairs before splits within each transaction rule.
Matched groups retain the actual configured rule ID. Prices constrain matching when observed on
both sides; quantity-only positions stay quantity-only, and net cash including fees is never
invented as an execution price. Position prices may derive from observed market value and quantity.

Statement matching retains exact tolerance rules/version and matcher revision with population
availability. Missing/failed internal populations and empty statements cannot certify source clearing;
a narrower source feed is a distinct comparison scope. This evidence is retained with the immutable
match artifact so later profile updates cannot reinterpret historical breaks.

Generated candidate posts retain the validated posting actor in the approved command. Replays
use the journal's versioned, command-normalized `postingActor`; unversioned legacy metadata remains unattributed rather
than acquiring the identity of a later caller. Durable mutation/audit atomicity is owned by the
PostgreSQL journal store, including the atomic tax-lot posting path.

Operations Continuity forwards the journal candidate's typed provenance to the governed posting
command. PostgreSQL round-trip coverage verifies that seeded origins retain the `SEEDED` journal
tag and that fixture evidence marked as real cannot commit a journal or a successful posting audit.

## Shared close and lot convergence

Governed disposal posting forwards the approved instruction's optional `DisposalSalePrice` to the
atomic tax-lot command. Storage validates that price against supported cash journal proceeds and
retains the allocation convention; aggregate-only instructions retain no quote and reporting derives
their canonical price from the journal and retained wash-sale deferrals.
Under resolved Asset Accounting Event Spine authority, the exact cash/carrying/optional realized
result disposal shape retains an Investing category for actual proceeds before approval. Carrying
relief must equal the spine's selected-lot basis assertions and cash must equal the retained event
amount. Compound/custom journals and mismatched basis remain unclassified and fail closed when
their opposing noncash legs reach reporting; an arbitrary `Dispose` label is not attribution.

Factor-paydown candidates require lot quantity as of the event effective date, reconstructed by
the journal store from retained mutation history. Missing or inconsistent historical quantity
evidence returns a critical candidate issue and cannot fall back to today's holdings.


The Financial Operations command center owns the shared close decision. It requires an explicit fund profile, ledger book, fund account, entity, and period; validates book/profile binding and exact workflow identity; and includes workflow, calendar, version-matched close-plan, and private-capital contributors. Missing, ambiguous, failing, or older-than-five-minute contributor evaluations block. Asset coverage and fund-wide diagnostic metrics do not establish readiness. Focused proof: `FinancialOperationsCommandCenterReadServiceTests`.

Close acceptance additionally proves account/entity/book subject ownership independently of workflow selection. The real close-plan reader stamps workflow, account, and retained evidence versions from one state snapshot; final projection rechecks those stamps so concurrent sign-off or configuration changes block instead of mixing snapshots. The closing-entry gate is mandatory. Repairing the underlying scope/evidence issue allows a fresh assessment to restore readiness.

Hard close and workflow publication re-evaluate shared readiness before mutation, including callers outside the workstation HTTP route. Complete subject scope, authenticated tenant/company, exact workflow revision, and current retained prerequisites are required. Close packages, locks, and published exports are outputs of that transition; they do not create circular prerequisites. Historical approval decisions stay visible while the current decision controls readiness. The retained close plan proves each task's required sign-offs; calendar reviewer totals describe a different approval dimension.

Strict PostgreSQL workflow mutations require current tenant authority matching the retained
workflow and the requested ledger book's retained and registered owner. Existing identifiers
cannot be reassigned through an upsert. Audit writes and timeline reads check the retained
workflow owner, including transitions that do not persist workflow state. Missing worker
authority fails before mutation; explicit deployment-boundary maintenance remains available.
A bookless workflow may retain its authenticated creating tenant. Unattributed legacy workflows
remain explicit cutover blockers until reviewed attribution or quarantine resolution completes.

Operations Continuity checklist acknowledgments are explicit retained reviewer actions, separate from gate execution completion. The checklist uses gate-specific evidence or the successful gate completion audit receipt, follows retained audit links, and invalidates acknowledgments when prerequisite evidence changes, approval is rejected, or a closed workflow is reopened. Failed attempts do not count as acknowledgments or evidence changes. Submission, approval, and close validate supplied control identities and timestamps against current retained acknowledgments; historical close packages cannot authorize a new close cycle. The assigned independent reviewer records the decision at its actual time, preserving the original submitter and submission time. Successful prerequisite changes return an active approval to Pending while retaining its history.

Private-capital close evidence is selected by fund event, period, and ledger entity. Partner statements must reference a selected event in the same month and match the capital account, investor, and currency. Each selected expense or fee event must retain allocation support; management-company evidence signals also come from selected event records. Cumulative capital-account balances, history, and evidence remain available as diagnostics, but prior-period or other-entity statement and allocation evidence cannot satisfy the selected close.
`PrivateCapitalCloseCockpitServiceTests.EvidenceScope.cs` builds real cumulative subledgers for mixed May/June and mixed-entity scenarios, checks refusal with missing selected-scope support, and restores readiness by repairing that support while preserving cumulative balances and history. A separate scenario rejects a foreign-period statement even when it carries the selected event ID. These focused scenarios form part of W10-SEAM-001, whose acceptance remains in progress pending the required hosted integration evidence.

`CanonicalLotCorporateActionService` connects the unified reviewed successor instruction to the
existing Projected/Drafted rail for exchanges, whole-unit splits, stock mergers, non-taxable
spin-offs and refundings. Spin-off preparation binds the reviewed carried-basis parent/child
projection; taxable recognition recipes cannot use that successor instruction.
Preview binds the source chart path to its mapped predecessor credit and rereads exact predecessor
and versioned source/successor reference authority; the candidate/storage boundary retains durable
account identity checks. Drafting
retains the mapped instruction and requires independent approval before posting.

The same service now prepares reviewed in-place return-of-capital reductions. Preview rereads
the exact canonical lot and reference/position authority; drafting retains the complete reduction
instruction through the existing event spine and requires independent posting approval. The
candidate retains the durable carrying-account identity. Posting dispatches a `CapitalReturn`
batch to the atomic journal/lot store; ordinary journal append cannot consume that instruction.
Corrections and distributions beyond remaining carrying basis remain blocked pending separate
reviewed policy and implementation.

MBS/ABS factor paydowns post the same way. `FactorPaydownLotInstructionService` loads the
Security Master record, book position and the lots of record open in the scope as of the factor
date, runs the registered `FactorPaydownProjectionService` over the lots' par face, allocates the
principal across the lots with `OpenLotFactorPaydown.Allocate` (largest remainder in the store's
lot order, so no lot goes negative) and prepares the canonical `AssetAccounting.CorporateAction`
spine request whose `FactorPaydown` instruction, lineage and projected effect travel through
Projected and Drafted unchanged. The effect has two or three lines: cash for the principal, the
carrying relief when any basis is relieved, and one realized gain or loss line when the result is
not zero. `LedgerFeatureRegistration` composes the service next to `CanonicalLotAmortizationService`
with nullable authorities, and preparation refuses a missing ledger, Security Master, position or
projector authority before reading anything. Shared operator routes use it for reviewed preparation
and durable manual-workbench draft intake. The spine event and
its lineage trigger are typed `AssetAccounting.CorporateAction` and the lineage keeps the model key
`mbs-factor-paydown`; the model's own `MbsFactorPaydown` event type stays on the projector's output
and the persisted Asset Operations lineage. `AccountingPostingCandidateService` requires the
governed lot instruction for every factor-paydown candidate: it accepts one only under spine
authority and only with the `FactorPaydown` lot mutation, recomputes held face and principal from
the lots of record, refuses a lot not at the position's prior factor, re-runs the allocation and
refuses any client shift of principal or basis between lots, supplies the instruction's components
to the rule's `LotMutationComponent` formulas only under the `FactorPaydown` intent, binds the
carrying credit to the lots' exact account and the cash/gain/loss lines to that account's scope,
and retains the instruction as `LotFactorPaydown`.
The governed candidate also retains its Investing cash-flow category against every immutable
journal line ID before approval. Reports classify the actual principal received; premium/discount
realization and relieved basis do not become separate cash movements. Reversal remaps this evidence.
`AssetAccountingCandidateCanonicalizer` remaps validated line-bound cash-flow evidence when it
assigns deterministic IDs to a new draft. Rebuilding the same disposal or factor-paydown request
therefore preserves its approved attribution and exact atomic receipt; changed group/category,
ordered economics, or scope remains a collision. Original drafts and retained journals stay immutable.
The spine service rereads every paid-down lot
and its carrying credit before drafting; posting dispatches a `FactorPaydown` batch to the atomic
journal/lot store. A plain factor journal without the lot mutation is not posting authority.
If candidate construction fails after retaining an undrafted preparation, the same preparing
actor can review fresh lots, period versions and proposed accounts. The spine service revalidates
current authority and appends a predecessor-bound preparation revision for the same source event;
it retains every prior snapshot. The existing store version check makes stale candidate creation
and recovery compete for one next version. Once Drafted authority exists, this recovery is refused.

Bond settlement preparation separates clean acquisition basis, purchased accrued-interest receivable and separately expensed fees. New settlement-bearing acquisition instructions are revalidated at admission and posting against source evidence and balanced journal components. Live amortization observes the shared bond-cutover policy; retained reversals and idempotent posting replay preserve their original economics.

## Purpose

OFX duplicate account or currency tags cannot overwrite conflicting evidence. A row account may
repeat its valid containing header, but cannot contradict or replace missing/ambiguous header identity. Account identity
comparisons use the same case-insensitive equality as the authorization boundary. Currency
validation omits source row numbers when a connector does not provide them, avoiding false
locations based on the retained-record index.

Bank statement currency is source evidence. BAI2 requires an explicit account or containing-group
currency recognized by `CurrencyCodeCatalog` before converting minor units, and each group resets
inherited currency. camt.053 uses
explicit amount currency or an explicit account currency when the attribute is absent; a blank
amount attribute remains invalid. Neither parser supplies USD when all currency evidence is missing.
IB Flex preserves absent account, activity, lot and borrow currency as unknown instead of
supplying USD; canonical activity rows without currency fail before artifact retention.

Canonical CSV connector validation rejects blank required amounts, ambiguous grouped decimals, malformed nonblank fees,
and missing or invalid currency before rendering financial values. Statement import preview,
validation, and commit all require explicit currency recognized by `CurrencyCodeCatalog` before
retaining artifacts. Alphabetic but unknown codes such as `ZZZ` are refused, including before
BAI2 minor-unit conversion and camt.053 amount admission.
OFX statement currency fills only absent row currency; explicit blank or self-closing row tags
remain invalid; mixed explicit and inherited currency rows map through the same canonical key.
Alpaca statement snapshots must supply the required balance fields. The connector refuses a
missing cash field or a flagged balance gap before constructing cash evidence. Explicit zero
cash remains valid. Alpaca legacy fills use the account currency verified against the snapshot identity. Position
currency must be supplied by the gateway; missing or blank row currency cannot borrow the account
currency. Missing account currency remains a refusal. Month-end upload regressions
in `StatementImportServiceTests` exercise these rules through the actual retention boundary.

Structured statement amounts fail closed before retention. camt.053 requires unsigned invariant
magnitudes and derives the sign from the credit/debit indicator; BAI2 rejects malformed closing
balances and detail amounts instead of importing a partial statement. OFX and IB Flex require
invariant amounts regardless of mapping-profile culture and refuse malformed fees and rich Flex
numeric evidence. Cash movements may omit inapplicable quantity and price. Alpaca intake rejects
reported portfolio completeness failures instead of retaining zeroed malformed provider values.

Physical bounded-context module project for reconciliation, accounting records, payment approvals,
bank-transaction records, accounting-basis policy, ledger text-journal reporting, close workflows,
casework, and operational-record ownership conformance.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `src/Meridian.FinancialOperations` - registered source module root.
- `OperationsContinuity/OperationsContinuityWorkflow.cs` - account-period close workflow aggregate, gates, checklist state, audit evidence, and close-readiness posture inputs.
- `OperationsContinuity/OperationsContinuityWorkflowService.cs` - command transitions, optimistic version checks, audit writes, ledger-post coordination, and captured-state reads.
- `OperationsContinuity/OperationsWorkflowReadModelBuilder.cs` - read-only DTO, checklist, dashboard, and evidence-package composition from captured workflow state and its loaded audit timeline; the service retains storage access and close-readiness policy.
- `OperationsContinuity/OperationsContinuityRepositories.cs` - in-memory and file-backed workflow/audit stores plus transactional commit store contracts.
- `OperationsContinuity/PostgresOperationsContinuityStore.cs` - PostgreSQL workflow snapshot, audit timeline, and transactional ledger-post commit store.
- `OperationsContinuity/OperationsStatusDerivationService.cs` - deterministic status derivation from gate/sub-state posture through the F# operations rules.
- `OperationsContinuity/OperationsWorkflowAuditHashing.cs` - append-only workflow audit hash creation and chain validation.
- `OperationsContinuity/OperationsApprovalPolicyMatrixService.cs` - server-owned approval-policy matrix, governed rule upsert validation, audit-event construction, and file-backed policy persistence.
- `OperationsContinuity/OperationsCloseCalendarService.cs` - account-close calendar projection, governed due-date/owner overrides, and audit-event construction backed by Financial Operations policy.
- `PrivateCapital/PrivateCapitalActivityProjectionBuilder.cs` - Financial Operations-owned private-capital activity projection over manual-journal drafts, posted ledger events, report-pack workflow records, bank evidence, readiness, evidence categories, report-output posture, and payment-intent workflow status.
- `PrivateCapital/PrivateCapitalCloseCockpitService.cs` - private-capital close cockpit proof projection for partner capital tie-outs, expense/fee/allocation review, management-company operating records, NAV support packages, administrator-versus-Meridian shadow NAV tie-outs, close-control checklist evidence, close-package evidence, approval history, and period-lock readiness. When the period has recurring or calculated journal occurrences it also adds a lane that is ready only once each is posted or recorded as needing no draft.
- `AccountingClose/` - deterministic journal posting, trial-balance projection, roll-forward,
  FX translation, source-linked audit rows, and period-close evidence gates.
- `AccountingClose/AccountingCloseManagementService.cs` - close-period plan projection over
  Operations Continuity workflow state, checklist dependencies, approval sign-offs, period-lock
  evidence, file-backed late-adjustment requests, materiality policy validation, and ledger-book
  scoped close-control evidence checks, governed close-plan configuration for materiality, task
  ownership, due dates, role-scoped sign-off matrix rows, evidence requirements, dependency predecessors, and
  dependency reasons, including independent-review enforcement for material late-adjustment
  decisions, service-owned operating coverage rows for close setup, dependency graph, sign-off
  matrix, late adjustments, blocker review, and period lock, plus a governed
  close-period lock bridge that fails closed on unresolved plan blockers before delegating to the
  Operations Continuity close-package publication gate. Hard close requires explicit Controller or
  Fund Controller authority; preparation-only closing-entry requests do not acquire that authority
  or seal the reconciliation queue.
- `AccountingClose/AccountingReportPackageService.cs` - accounting report package assembly for
  financial statements, investor capital statements, realized gain/loss, NAV packages,
  dimension-scoped package requests, certification state, validation issues, retained package
  history, evidence-backed package certification, independent certifier enforcement, and
  restatement workflow metadata.
- `AccountingClose/AccountingReportPackageService.Dimensions.cs` - the report package service's
  dimension normalization, matching, conflict detection, scoped keys, and retained scope hash.
  The partial shares package certification state without changing dimension or hash semantics.
- Ledger/AccountingPolicyService.cs - accounting-basis policy creation, resolution, listing,
  and projection metadata stamping for ledger writes.
- Ledger/AccountingJournalDraftService.cs - source-backed journal draft construction, ledger-book scope propagation, treasury-context validation, typed evidence metadata, and posting-command preparation before durable ledger append.
- `Ledger/AccountingPostingCandidateService.cs` - non-posting Rules Studio candidate construction,
  authoritative ledger-book and accounting-policy resolution, and fail-closed typed book,
  economic-event, book-position, projection-lineage, and rule-pack assertion validation.
- `Ledger/TextJournal/` - ledger-compatible text-journal parsing, validation, report rendering,
  and CLI-facing report service backed by the Meridian double-entry ledger engine.
- `AccountingSystem/AccountingSystemIntegrationService.cs` - provider-neutral external GL import, latest-import retention, ledger-truth reconciliation, provider availability projection, and read-only posting posture.
- `AccountingSystem/ExternalGlPostingService.cs` and `ExternalGlPostingDispatcher.cs` retain exact approved journal packages and reconcile provider receipts. The dispatcher queries the retained provider key before replay.
- `AccountingSystem/AccountingSystemIntegrationStateStore.cs` - optional atomic file retention of latest imports, mapping profiles and export packages across restarts; without it the service keeps them for the process lifetime only.
- `AccountingSystem/AccountingSystemIntegrationService.Reconciliation.cs` - provider report balance projection, requested-period activity, currency identity checks, and reconciliation read models.
- `Reconciliation/StatementRunWorkflowService.cs` - statement-run workflow that imports canonical statements, matches rows against Meridian's internal book through the shared sided `StatementMatchingEngine`, and persists linked breaks and case materialization for shared UI consumers. Rows with no internal counterpart — and internal records missing from the statement — surface as genuine breaks instead of self-matches.
- `Reconciliation/StatementMatchEvidenceBuilder.cs` retains signed normalized operands, rule evidence,
  and exact decimal residuals for candidates and accepted groups. The run retains the executed
  tolerance profile by ID, version, statement date, and comparison fingerprint. The v7 comparison
  revision measures settlement and candidate windows in business days (weekends-only calendar) and
  applies the profile's candidate window and limit on differences accepted inside tolerance. v6 covered
  external transaction identity, date-window, ambiguity, execution-price, and unconverted-position
  rules with calendar-day windows. Runs retained by v3, v4, v5, and v6 keep their original evidence and
  fingerprint (computed over the profile shape they knew), and replay is verified under the rules that
  produced them. Clearing is not inferred across revisions.
  Each revision is a named `StatementMatcherRevision`, and its number is its fingerprint token. A new rule
  set adds a name and moves `Current`, so runs retained by the previous one, with or without resolved
  securities, are still recognised. v8 keeps a stated minor unit such as `GBp`, which v7 and earlier
  upper-cased to pounds. Only a run that states one is fingerprinted as v8; every other run keeps its v7 fingerprint.
  Converted amounts retain the original amount, rate, quote date, method, and rate-table revision.
  When a stated market value has no FX rate to the base currency, evidence says "Market value not
  compared" with the currency pair and date (`marketValueNotCompared`). If the book states a value it
  should have been compared with, the position is not accepted: it becomes a Candidate break,
  `POSITION_MARKET_VALUE_UNAVAILABLE`, and its accrued interest is still checked. If the book states no
  market value, as `RetainedInternalReconciliationPopulationProvider` currently does for every position,
  positions match on quantity whether or not a rate exists.
- `Reconciliation/StatementSecurityIdentity.cs` resolves statement and book identifiers through the Security
  Master before matching, so a CUSIP, ISIN, SEDOL, FIGI or OCC symbol matches the ticker the book uses. It
  reads each identifier's recorded windows once per run (`ISecurityResolver.FindClaimWindowsAsync`), at most
  5,000 reads, and retains the answers on the
  match artifact and adds `+security-identity-v1` to the run's comparison policy. Finding the matcher revision of a
  retained run applies the same addition, so such a run is verified under its own rules. Without a Security Master
  the run and its fingerprint are unchanged. An identifier that is ambiguous, could not be read, or is
  recorded for other dates with no certain holder on the record's date (`NotRecordedOnDate`, such as a reused
  ticker) is compared as text and never takes the security it named on another date. One that is
  simply unknown on that date still matches the same text, even when the other side was resolved. One recorded
  only from a later load names the single security ever recorded with it, retained as
  `AssumedFromCurrentRecord`. The explanation of a pairing that relied on it starts with "Identity assumed".
- `Reconciliation/StatementStatedIdentifiers.cs` puts the identifier each record stated back into the match evidence
  after matching, and keeps the shared label beside it (`comparedAs`). A run whose Security Master could not be read
  stops with `StatementSecurityMasterUnavailableException` before its match artifact is saved; creating it again resumes it
  under its first description, and `ResumeAsync` finishes it by run id. An incomplete run is never returned as a duplicate.
  One whose source states a minor unit such as `GBp` is refused instead of finished, because its retained amounts were
  read as pounds. Only a bank delivery that already has a receipt still returns it.
- `Reconciliation/InternalReconciliationPopulations.cs` defines `IInternalReconciliationPopulationProvider`
  for the positions, cash balances and ledger transactions compared with a statement. When no provider
  is registered, `ReconciliationServiceRegistration` supplies `EmptyInternalReconciliationPopulationProvider.Instance` as the fallback.
- `Reconciliation/StatementToleranceAbsorption.cs` - sums what a run accepted inside tolerance (count,
  total and largest money difference), separately per comparison currency, and picks the review break:
  `TOLERANCE_AGGREGATE_EXCEEDED` when the profile's `AbsorbedVarianceCap` is exceeded, or
  `TOLERANCE_AGGREGATE_NOT_COMPARABLE` when a missing FX rate stops the limit being checked
  (reconciliation-008).
- `Reconciliation/StatementToleranceProfileStore.cs` - versioned tolerance profiles. A loosening waits
  as a pending revision until a second person approves it with an effective date. A decision names the
  exact proposal by its content digest (`ProposalId`), not only its version number. Statement runs
  resolve the version in force for their period end (reconciliation-007).
- `Reconciliation/Connectors/StatementIngressLimits.cs` - the single PRD-010 ingress bound shared by
  every statement connector and by `StatementImportService`, with the named diagnostic codes each
  refusal carries. Registered once in `Reconciliation/ReconciliationServiceRegistration.cs`.
- `Reconciliation/Connectors/StatementImportService.cs` - preview and authoritative import-commit
  boundary used by the persisted statement reconciliation report coordinator; a committed import is
  checkpointed before Evidence Vault linkage or JSON/CSV reconciliation artifact retention so
  recovery cannot silently repeat the import. Commit rejects any parsed row or uploaded-document
  account identity that differs from the authorized external account.
- `Reconciliation/StatementReconciliationService.cs` - broker/custodian statement intake, mapping-profile validation, duplicate detection, normalization, matching, and reconciliation result projection. Position rows match through the shared `StatementMatchingEngine` against internal portfolio positions; rows without internal evidence surface as break cases instead of auto-matching.
- `Reconciliation/StatementReconciliationOrchestrator.cs` - staged reconciliation orchestration, checkpoint persistence, failure recovery, and case intake coordination.
- `Reconciliation/StatementRepositories.cs` - statement-run, validation, match, break, and case-link repository contracts and file-backed implementations.
- `Reconciliation/StatementMatchingEngine.cs` and `Reconciliation/ReconciliationMatchingEngine.cs` - deterministic match, tolerance, candidate, and true-break evaluation. The canonical daily pipeline is split across `ReconciliationIngestionContracts.cs`, `ReconciliationNormalizationService.cs`, `MatchingTolerances.cs`, `ReconciliationMatchingEngine.cs`, `DefaultReconciliationIngestionScheduler.cs`, and `ReconciliationRunOrchestrator.cs` (one type per file).
- `Reconciliation/ReconciliationMatchKernel.cs` - deterministic matching primitives under the canonical floor (and the seam the W9-INGEST-009 statement/ledger sided matcher inherits): stable best-first assignment over scored candidate pairs, bounded same-sign one-to-many/many-to-one split discovery, and content-derived identifiers. The floor itself is sided (candidate pairs must span two source snapshots; rows never match their own source), scores tolerance candidates instead of taking the first near-tolerance hit, records split-group shape (anchor, legs, residual) in `MatchEvidence` attributes, requires currency identity before comparing amounts (fail-closed FX surfaces as breaks), and derives match/break/evidence ids from run content so re-evaluating the same run is idempotent.
- `Reconciliation/BusinessDayAccountingCalendar.cs` and `Reconciliation/FileAccountingCalendar.cs` - the production `IAccountingCalendar`: weekend/holiday classification, roll-forward period resolution for postings, and signed business-day distance used by cash staging evidence; deployments load market calendars from `reconciliation/business-calendar.json` with a fail-safe weekends-only default. Canonical-pipeline normalization (`ReconciliationNormalizationService.cs`) converts through the same fail-closed `IReconciliationFxRateProvider` seam the statement lane uses and resolves accounting periods from each entry's own posting timestamp.
- `Reconciliation/ReconciliationIngestionOptions.cs` - capture policy for `DefaultReconciliationIngestionScheduler.cs`: bounded concurrent snapshot capture, per-source attempt timeout, and exponential-backoff retries; capture failures rethrow the final attempt's exception with its original type, and results return in deterministic source-type order regardless of completion order.
- `Reconciliation/StatementBreakClassifier.cs`, `StatementMappingProfiles.cs`, and `StatementToleranceProfiles.cs` - canonical break taxonomy, broker mapping profiles, and tolerance governance.
- `Reconciliation/ReconciliationEngineService.cs` - Security Master-enriched portfolio-vs-ledger
  reconciliation engine that joins positions, ledger balances, and the F# ledger reconciliation
  kernel.
- `Reconciliation/FileReconciliationDecisionJournal.cs` - crash-safe copy-on-write JSONL decision and resolution history persistence.
- `Reconciliation/Connectors/` - custodian/broker statement connector library (ADR-018):
  declarative versioned CSV/OFX mapping-profile documents with a file-backed store, live catalog,
  and format-drift detection; per-column mapping-confidence scoring; connectors for
  profile-driven CSV, OFX 1.x/2.x bank + investment statements, remotely fetched or uploaded IB
  Flex Report XML, fetch-capable Alpaca activity + portfolio snapshots with bounded complete
  pagination, and profile-less ISO 20022 camt.053 and BAI2 institutional bank cash statements
  (content-sniffed, mapped directly to canonical records); `StatementImportService` preview/commit
  orchestration that renders deterministic canonical-CSV artifacts into the existing
  statement-run workflow (positions, transactions, cash balances, fees, and dividends all
  classify per kind), retains a structured canonical-evidence sidecar for account margin, complete
  activity cursors, option lifecycle, tax-lot, and borrow evidence, and returns retained break ids
  plus structured reconciliation case links for the opened reconciliation work while retaining
  legacy case id/route arrays for compatibility; and
  persisted broker/custodian-classified fetch schedules with an idempotent schedule runner whose
  transient failures retain a stable non-sensitive status without advancing the last-successful-fetch
  watermark. Scheduled fetches reauthorize the retained tenant, company, fund, book, period, and
  external-account scope before provider access.
- `Banking/` - payment initiation, approval/rejection workflow, bank-side transaction records,
  deterministic transaction seeding, and PostgreSQL-backed banking persistence adapter.
  `PaymentCommandRules` shares payment initiation, human-origin, rejection-reason and currency
  remediation validation, plus pending-payment selection; atomic review and evidence writes remain
  backend-owned.
  A payment states its direction and external bank account together or states neither; both are
  fixed at initiation and are part of the bank-evidence identity when present. Such a payment cannot
  have more than two decimal places, because the bank transfer is sent in whole cents.
  `ExternalLiabilityService` retains dated observations of money owed to lenders outside the broker
  in the append-only `IPrivateCapitalRecordStore` partition. It posts no journal; see
  [External Liability Observation](../../docs/domain/external-liability-observation.md).
  The lender CSV preview uses the same validation as a manual entry and never appends on preview.
  The treasury register records confirmed counterparties, dated holding pledges and expected
  flows in the same scoped store. Replay compares the supplied observation with the original.
  Corrections and releases supersede the reviewed observation and keep the previous record.

`ConfiguredLedgerAccountResolver` can be composed without accounting configuration, but refuses
account resolution when its host has no authoritative configuration service.

## Important workflows

Use this README to understand the module before editing source files. Update the registry when validation, roadmap links, diagrams, or ownership changes. Operations Continuity workflow state, command transitions, status derivation, persistence, audit hashing, reconciliation-break assignment/escalation, approval-policy rules, and close-calendar configuration live here so close, approval, report-pack, checklist-control, reviewer-independence, due-date, owner override, and retained audit policy remains part of Financial Operations rather than application orchestration or UI endpoints. The Financial Operations command-center read service also owns unified queue-row composition and deterministic status, owner, due/SLA, severity, blocker type, close/report impact, evidence, action, and route labels for browser and WPF clients.

Statement reconciliation also lives here. Broker/custodian statement intake, mapping profiles, validation, duplicate detection, matching, break classification, reconciliation decision journals, statement-run persistence, and durable case materialization are Financial Operations behavior. Application commands and shared UI services invoke the module workflow, but they do not own reconciliation state, matching rules, or statement-run persistence.

The statement connector library (`Reconciliation/Connectors/`, ADR-018) extends that intake seam: connectors parse CSV, OFX, uploaded or Web-Service-fetched IB Flex XML, and Alpaca snapshot sources into canonical records classified per kind (position, transaction, cash balance, fee, dividend), driven by declarative, operator-editable mapping-profile documents rather than code. Institutional bank cash statements are also ingested directly by the profile-less ISO 20022 camt.053 and BAI2 connectors (content-sniffed, closing-balance and signed entries mapped straight to canonical records) so most bank statements reconcile without hand-conversion. Commit renders a deterministic canonical-CSV artifact and hands it to `IStatementRunWorkflowService`, so the downstream matching, break, and case pipeline is unchanged and duplicate-key idempotency is preserved. A sibling `canonical-evidence.json` records the ownership-checked fund account the import was committed for (the retained directory is keyed by fund account as well as content, so importing the same statement for another fund account cannot overwrite that owner) and retains provider account margin, activity subtype and cursor completeness, option lifecycle, tax-lot, and securities-borrow evidence without widening the legacy reconciliation CSV seam. Profiles record the last accepted column layout for format-drift warnings, and fetch-capable connectors reuse the existing brokerage gateways and provider credential store — never a new secret store. Alpaca activity retrieval pages to a bounded complete cursor and fails closed if the provider cannot prove continuity. IB Flex uses the documented v3 request/retrieve flow with bounded polling and trusted-host enforcement. Persisted schedules retain an explicit broker/custodian source classification, support operator run-now and background cadence, and default legacy snapshots to broker; a failed fetch records only the exception type and advances a separate attempt/cadence watermark so provider or configuration failures do not retry every scheduler tick while the last-successful-fetch cursor remains available for recovery.

Statement ingress is bounded (PRD-010). Before this bound a caller-supplied `StatementSourceDocument`
sized the parse rather than the operator: `Camt053StatementConnector` built a whole-document
`XDocument` and `Bai2StatementConnector` split the entire payload on newlines, neither enforced a
record limit, and `StatementImportService` copied the source bytes before a connector was even
resolved — so the transport-level upload and CLI caps never covered that seam. `StatementIngressLimits`
is now one record shared by every connector and by the import service, so both refuse the same payload
and a deployment raises a cap in one place instead of per seam. Connectors refuse mid-parse, before
the allocation; the import service re-checks on preview, validate, and commit as the backstop no
connector can leave open — that check counts `StatementParseResult.TotalRetainedRows`, not
`Records.Count`, because the five evidence-only collections (account snapshots, activity events,
activity cursors, tax lots, borrow positions) are retained just as durably as canonical records.

`StatementIngressLimits.Default` bounds a document at `StatementConnectorLimits.MaxFileBytes`
(20 MiB — the statement-specific cap the workstation endpoint and CLI already enforce, deliberately
not the general 5 MiB data-upload cap, because IB Flex XML exports routinely exceed 5 MiB), 250,000
retained rows, 64 KiB per line, 64 levels of XML nesting, 50,000 nodes in any one materialized XML
subtree, 500,000 parsed nodes per document, 25,000 retained parse issues, and 500,000 flattened OFX
aggregates. Every bound refuses with a named code:

| Code | Bound |
| --- | --- |
| `STATEMENT_DOCUMENT_TOO_LARGE` | `MaxDocumentBytes`, checked by the import service and by every connector before it decodes — IB Flex included, which reported a private `STATEMENT_TOO_LARGE` until it took the shared limits, so a caller routing on this code missed Flex refusals alone |
| `STATEMENT_TOO_MANY_RECORDS` | `MaxRecords`, against total retained rows — charged on the append by every connector, and by the import service as the backstop. Nothing is charged against a prediction of what a payload will yield. camt.053, BAI2 and OFX previously charged *candidates* — an entry, detail line, or aggregate about to be attempted — so a pending camt entry, a malformed BAI2 amount, or an aggregate the mapper rejects consumed a record allowance it never drew on, and refused documents whose canonical rows sat well inside the bound. Work that retains no record is bounded by the budget that owns it instead. Alpaca charges its five evidence collections up front, since `Deserialize` has already materialized them, then one row per canonical append; a rich activity is retained twice (record and activity event) while a corporate action with no amount is not retained at all |
| `STATEMENT_TOO_MANY_ENTRIES` | `MaxDocumentEntries`, the objects a document may materialize before anything is mapped: raw OFX aggregates `OfxDocumentParser` flattens into entry dictionaries, and objects the Alpaca deserializer builds. The Alpaca count is exact: `AlpacaMaterializationBudget` charges each object as it is built and stops at the first one over the limit, so objects under unknown properties, which the deserializer skips, are not charged. Distinct from the record cap because the mapper rejects some aggregates; set above `MaxRecords` so an aggregate that maps to nothing does not consume a record's worth of the allowance. At the shipped defaults `MaxParseNodes` refuses an Alpaca document first, because every object costs at least two tokens. This limit is for deployments that want a tighter ceiling on built objects than on traversed tokens |
| `STATEMENT_LINE_TOO_LONG` | `MaxLineBytes`, measured in UTF-8 bytes |
| `STATEMENT_TOO_MANY_LINES` | `MaxDocumentLines`, the raw lines a line-oriented parser may walk, in both CSV and BAI2; refused before mapping. Blank lines count in both — they produce no canonical row but still cost an iteration to discover, and the byte cap alone permits twenty million of them. Only the synthetic final segment a terminating newline leaves is exempt, so acceptance does not depend on newline convention. CSV derived this from `MaxRecords` until 2026-08-30, which charged rows the mapper rejects to the record allowance one step removed |
| `STATEMENT_NESTING_TOO_DEEP` | `MaxNestingDepth`, inclusive — a document nested at exactly the limit is accepted and one level deeper is refused, identically in every connector that reads it |
| `STATEMENT_SUBTREE_TOO_LARGE` | `MaxSubtreeNodes`, one materialized XML subtree |
| `STATEMENT_TOO_MANY_NODES` | `MaxParseNodes`, the whole-document node budget, charged by the camt.053, OFX and IB Flex parsers, and by the Alpaca JSON pre-scan — one activity's `Metadata` dictionary is open-ended, so members have to be counted before `Deserialize` materializes them |
| `STATEMENT_TOO_MANY_DIAGNOSTICS` | `MaxDiagnostics`, retained parse issues; charged by every connector — the CSV, OFX, IB Flex and Alpaca row mappers, and the camt.053 and BAI2 per-row candidate charges, which also re-check after their parse loop so the final row's diagnostic cannot slip past |
| `ROW_LIMIT_EXCEEDED` | `MaxRecords`, reported by the IB Flex connector against its retained rows |

Preview returns these as issue objects, so a caller can branch on `issue.Code` directly. The other two
paths report as text — commit throws `InvalidDataException`, and `ValidateAsync` returns a
`StatementImportValidationResult` whose `Errors` is a list of strings — so both carry the code in
brackets ahead of the prose. Otherwise the same document yields an actionable code from one path and an
unclassifiable sentence from the others.

These messages advise raising the configured limit deliberately. A deployment does that by registering
its own `StatementIngressLimits` before `AddStatementReconciliationServices`, since registration uses
`TryAddSingleton(StatementIngressLimits.Default)` and takes the first registration that wins:

```csharp
services.AddSingleton(StatementIngressLimits.Default with { MaxRecords = 1_000_000 });
services.AddStatementReconciliationServices();
```

Raise only the bound that actually refused, and record why: the defaults sit well above any real bank
statement, so a breach is far more often a malformed or hostile payload than a large one.

`MaxParseNodes` bounds how many nodes a parse walks, not how deep it goes or how large one subtree
is. It was defined for the XML connectors and, until this change, only OFX charged it: camt.053 could
walk hundreds of thousands of uniquely named shallow elements outside the single valid statement, with
the reader's name table retaining every distinct name string, and no bound fired. Both camt passes now
charge it, and IB Flex charges it in a streaming pre-scan ahead of the `XDocument` it still builds:
`MaxCharactersInDocument` bounds the characters read, not the object graph built from them, so a
permitted payload of many tiny elements could expand well past its own byte size before any row counter
existed. The pre-scan allocates nothing and refuses first.

`IbFlexStatementConnector` reads `MaxRecords` and `MaxDocumentBytes` like every other connector. It previously held a private
100,000-row ceiling, which made the paragraph above false for Flex imports: a deployment could raise
`MaxRecords` and still have a legitimate Flex report refused at row 100,001 by a number it had no way
to configure. Both bounds counted the same thing - retained rows - so they are now one bound. This
raises the default Flex ceiling from 100,000 to the shared 250,000; a deployment that wants the old
ceiling sets `MaxRecords` to 100,000. The same applied to document size, which kept a private 32 MiB
ceiling for one more round: it now reads `MaxDocumentBytes`, moving the Flex default the other way,
32 MiB down to 20 MiB. On the import path the service already refused above 20 MiB before the connector
saw the document, so that tightening binds only the direct fetch path.

The shared Margin Control Center reads retained canonical evidence across providers, accounts, and
prime brokers. Provider-reported buying power, maintenance margin, excess liquidity, and restriction
flags remain authoritative. Meridian displays a clearly labelled Reg T or portfolio-margin shadow
estimate only as a diagnostic comparison, never as liquidation or posting authority. Intraday
snapshots are provisional; end-of-day certification is permission checked and blocked for stale,
incomplete, or critical evidence.

The UI Shared Statement Reconciliation Report intake adapter binds retained imports to an exact
fund, ledger-book, open accounting-period, and as-of scope, starts or reuses the matching Operations
Continuity workflow, and projects source obligations into the existing canonical reconciliation
queue. Those are adapter actions into existing authorities. This module's statement-run, source-case,
and Operations Continuity services continue to own reconciliation state and
posting/approval/close gates; `IReconciliationBreakQueueRepository` and
`IStatementReconciliationCaseworkHandoffService` own governed queue mutation and evidence
synchronization. The adapter and its casework handoff may attach retained evidence, but they do not
post, approve, or close on an operator's behalf.

The statement-run workflow reconciles each imported statement against Meridian's own book rather than against itself: `StatementRunWorkflowService` resolves internal positions, cash, and ledger transactions through `IInternalReconciliationPopulationProvider` (default: an empty book, so every row is a genuine unmatched break) and runs the shared `StatementMatchingEngine` across positions, cash, and transactions in exact / tolerance / candidate / unmatched tiers. Foreign-currency amounts normalize to the reporting base currency through a fail-closed `IReconciliationFxRateProvider` (identity-only by default, so cross-currency lines break unless a rate is configured); cash matching retains its original currency identity after conversion so distinct per-currency balances cannot cross-match. Both statement-only and internal-only records surface as breaks with a truthful tolerance-breached flag and engine-sourced confidence.
Import services capture bounded raw and canonical bytes once, compute authoritative SHA-256 values
from those snapshots, validate any caller-supplied hash only as an assertion, and parse the same
captured bytes. Canonical CSV rendering uses reversible RFC-style quoting for commas, quotes, and
line breaks rather than replacing source characters. Raw uploads are retained under a portable,
single-segment filename; traversal-shaped names keep only a valid basename, while dot segments and
reserved device names use a deterministic safe fallback. Every retained path is resolved beneath
the configured data root and refuses existing symbolic-link or reparse-point traversal. The
retained duplicate key binds the raw and canonical hashes when they differ. Upgrade duplicate
detection also checks the prior canonical-only identity and returns that retained run id, preventing
the first post-upgrade retry from creating a second run for an already imported artifact.
The commit result also carries the specific break ids and structured reconciliation case links
created by the Financial Operations workflow, including each case route, status, priority, reason,
and suggested next action, allowing Evidence Vault and browser clients to point operators directly
at the retained casework instead of only showing aggregate break/case counts.

Operations Continuity reconciliation runs retain the canonical Financial Operations lane coverage
for cash, position, trade, income, MBS factor, bank, and GL support. The workflow aggregate derives
ready/review/blocked posture from retained run evidence plus open reconciliation breaks so close
operators can review reconciliation completeness without browser or endpoint-local rules. Lane
classification uses structured break codes, sources, root-cause/output metadata, case correlation
metadata, and retained evidence labels/routes instead of depending only on display strings. The
bank reconciliation lane also recognizes retained payment confirmation, return, reversal, and
cash-evidence break language so approved payment cash evidence stays a reconciliation input rather
than live payment execution authority.
The same workflow service now derives the source-backed Financial Operations operational dashboard
from aggregate state. Its metrics cover Receive Activity, Match Records, Resolve Exceptions,
Approve Results, Produce Evidence, and Close Support, including retained evidence, route hints, and
required actions so UI surfaces consume a shared core-flow rollup instead of reconstructing
dashboard state locally.
The Financial Operations command-center read service also derives the shared close-support decision
from Operations Continuity, close-calendar, and private-capital close cockpit inputs. That decision
publishes period state, period-lock/reopen posture, NAV/report dependencies, unresolved exceptions,
approvals, and retained evidence gaps as one server-owned readiness posture so browser and WPF
surfaces cannot show synthetic completion while required evidence, approvals, lock state, or NAV
support remain blocked.
Operations Continuity transition commands compose the shared four-state
`VerifiedOperationOutcome`; the compatibility `Success` property is derived from that receipt and
cannot contradict it. Accepted aggregate changes and their outcome-bearing audit event use one
authoritative transition commit: PostgreSQL uses a serializable database transaction, the local
file store atomically replaces a workflow-plus-timeline commit envelope, and the in-memory store
coordinates both structures under one admitted commit. Precondition and policy blocks retain an
unchanged-state `workflow-transition-blocked` audit event with structured issues, source references,
and recovery actions. A commit exception returns `Failed`, retains no succeeded workflow snapshot
or succeeded audit receipt, and attempts a separate truthful failure receipt without upgrading the
result when that secondary retention is unavailable. Workflow snapshots remain rebuildable current
state; the append-only, hash-chained audit and embedded terminal receipts are the durable decision
evidence.
It also derives the reviewed-automation summary from aggregate state and enforces the action-origin
guard for material commands. Automation-origin and assistant-origin requests may carry suggestions,
summaries, drafts, flags, and retained review evidence, but Security Master override approval,
ledger posting, reconciliation break assignment, escalation, and resolution, approval submission or
decision, close-package publication, and governed reopen commands fail closed unless the request
origin is a human operator. Critical or material
reconciliation breaks also require retained resolution evidence before the aggregate can clear the
exception and advance approval posture. When report-pack evidence is ready but not yet submitted for
approval, the same summary surfaces report-commentary and audit-request-list drafts as review-only
work so publication remains behind human approval. Already closed reconciliation breaks reject
duplicate resolution or reassignment commands so retained case evidence and audit history cannot be
mutated after closure. Terminal casework distinguishes resolved, waived, and
superseded dispositions; material waivers and supersessions require independent approval evidence,
and supersessions retain the successor break identifier. Value, quantity, and cost-basis measures
remain attached to the case and its terminal evidence hash rather than collapsing into one amount.
Break assignment, escalation, and resolution commands also refresh the
derived reconciliation lane summaries so active-work queues, dashboards, and evidence tables do not
show stale break counts, required actions, or retained assignment/resolution evidence after
exception work. Lane required actions are derived from retained open break casework, including
source suggested actions, unassigned owner counts, escalation state, and blocked output names, so
MBS factor, income, bank, GL, and other reconciliation lanes keep exception-management guidance
without browser-local reconstruction. The dashboard Match Records and Resolve Exceptions metrics
roll those non-ready lane and open-break actions into the shared operational dashboard summary,
capped for scanability, so operators see specific cash, income, MBS factor, bank, GL, owner,
escalation, or blocked-output remediation work before approval instead of generic lane-completion
or exception prompts. Approve Results actions are likewise derived from report-pack readiness,
assigned reviewer state, approval history, and the same close checklist-control task IDs enforced by
the workflow aggregate, so submission and reviewer-decision work stays traceable without UI-local
approval rules. The same dashboard also derives Close Support actions from the close-readiness
blocker categories, so provider freshness, ledger posting, reconciliation, reporting, approval, and
period-lock work remain tied to the shared close checklist instead of a catch-all close prompt. The
Produce Evidence metric also rolls up incomplete evidence-package actions from accounting-record,
reconciliation-coverage, exception-management, report-pack, close-manifest, approval-history,
audit-support, and period-lock packages so retained evidence work stays source-backed through the
final dashboard stage. A governed
reopen retains the prior close-package manifest as evidence, but the operational dashboard no longer
treats that retained package as a current period lock; Produce Evidence remains in review until
incident remediation is closed again with a new retained period-lock package.
It also derives evidence-package summaries for accounting-record evidence, reconciliation coverage,
exception-management casework, report-pack readiness, close-package manifests, approval history,
audit-support packages, and period lock/reopen evidence from the same workflow, accounting-record,
close-package, lane, and retained timeline evidence. The reconciliation-coverage evidence package
makes cash, position, trade, income, MBS factor, bank, and GL support lane completeness visible as a
first-class audit package. The exception-management evidence package makes reconciliation-run case
inventory, open exception posture, assignment/escalation evidence, and resolution evidence visible
as a first-class audit package. The approval-history evidence package makes workflow
submission, reviewer decision, and retained checklist-control approvals visible as a first-class
evidence package before audit release. Package status and required actions remain Financial
Operations-owned instead of being recalculated by endpoint or browser tables. Close-package evidence
hashes are computed by the workflow aggregate from the published package identifiers, report pack,
retained evidence links, frozen Evidence Vault document snapshots, document object links, immutable
document source hashes, and checklist-control approvals; request-supplied hashes are compatibility
input only and are not trusted as retained audit evidence.
Private-capital close cockpit proof also lives here. `PrivateCapitalCloseCockpitService` composes
the shared private-capital activity projection with Operations Continuity workflow detail to derive
data receipt, reconciliation, journal posting, capital-account, partner-capital tie-out,
expense/fee/allocation, management-company operating records, NAV support, valuation, reporting,
delivery, close-control checklist, close-package, and period-lock lanes plus approval history and
NAV support package rows. The journal lane requires every source-backed fund-event record in the
close scope to be posted with ledger impact before it can pass. The close-control lane requires
retained checklist evidence and required control approvals for reversal approval, recurring-journal
completion, stale-mark resolution, and period lock or governed reopen proof before a closed workflow
can make the cockpit ready. Reporting, delivery, and partner-capital tie-out lanes require approved
report outputs and retained delivery manifests, so published but unapproved statements cannot make a
close package ready. Approval history includes workflow approvals, checklist-control approvals,
governed reopen approvals retained from the workflow timeline, fund-event approvals, and governed
report-output decisions so close reviewers can trace source, journal, report, NAV, period-reopen,
and administrator-tie-out approval evidence from one shared cockpit.
It also publishes explicit private-capital evidence package summaries for fund-event accounting,
expense/fee/allocation review, partner capital tie-outs, NAV support, and close approval/audit
evidence so operator surfaces can inspect package completeness without rebuilding lane rules
locally.
Private-capital activity projection semantics also live here. `PrivateCapitalActivityProjectionBuilder`
derives fund-event records, capital-account subledgers, evidence categories, report-output
readiness, and payment-intent workflow posture from contract DTO inputs while UI Shared only loads
stores, passes snapshots, and maps HTTP routes. Browser and WPF clients consume those projected DTOs
instead of recomputing accounting readiness outside Ledger or Financial Operations.
The management-company lane is read-only proof for retained expense allocation, management-fee,
intercompany, bank/card, budget or cash-plan, and reimbursement evidence; missing source support
keeps the lane in review instead of inventing ERP-like balances. The NAV support lane now requires
retained administrator NAV evidence tied against Meridian shadow NAV within tolerance before close
readiness can pass. UI Shared maps the route and WPF registers the contract, but Financial
Operations owns the readiness rules and retained evidence posture. The close cockpit consumes the
workflow-owned period-lock/reopen evidence package as authoritative period-lock proof, so a closed
workflow with a close package still remains in review when governed reopen remediation has not been
re-locked with retained evidence.

Portfolio-vs-ledger reconciliation engine behavior also lives here. The engine enriches
portfolio/ledger candidates with the contracts-owned Security Master query surface and classifies
matches and breaks through the F# ledger reconciliation kernel instead of Application-local
service/logging ownership.

Accounting-system GL evidence integration lives here as provider-neutral Financial Operations behavior. The integration service lists accounting-system providers, chooses configured QuickBooks Online evidence when available, falls back to read-only fixture providers when live company evidence is not configured, exposes available QuickBooks/Xero/NetSuite fixture import mappings, publishes provider-specific mapping requirements for account mapping, journal lineage, trial-balance tie-out, and dimension mapping, and keeps live Xero/NetSuite rows planned with posting disabled. It validates returned import scope, payload counts, and balanced journal evidence before retention, stamps a stable import content hash, retains latest imports by tenant/company/provider/fund/book, reconciles external trial-balance rows against Meridian-owned ledger totals for that same enterprise scope when a ledger store is available, and stores tenant/company-scoped external-GL mapping profiles for account and dimension mappings. Reconciliation rows retain both provider-side evidence refs and Meridian ledger-entry, journal-entry, period, and source refs; the summary also publishes ledger-book scope plus external-import, Meridian-ledger, and tie-out evidence package posture so close support can distinguish missing ledger proof from unresolved GL breaks. The tie-out evidence package classifies missing-external, missing-Meridian, and variance breaks into operator required actions for assignment, retained provider support, ledger remediation, and close approval evidence. Guarded export-package creation requires an explicit Meridian ledger book, a human-operator action origin, retained export-control evidence that identifies export-control intent plus the selected ledger book and the export fund, provider/fund scope, or exact export period on the same evidence artifact, a certified mapping profile retained for the same tenant/company/fund/provider/book with retained mapping approval, certification, sign-off, or review evidence that identifies the mapping profile or provider/fund scope, account mapping coverage, certified canonical accounting dimension mappings on both Meridian and external GL sides, import/reconciliation evidence for the exact export period and same ledger book, generated mapped export lines from Meridian-owned ledger totals, and no stale-period reconciliation reuse before it can reach ready-for-review certification state; unresolved GL breaks remain critical validation issues when balanced reconciliation is required. Guarded export review and certification require the selected mapping profile to be scoped to the export ledger book; fund-wide profiles can remain catalog/reference profiles but cannot make a scoped export ready for review. Export packages retain mapping profile, reconciliation id, reconciliation content fingerprint, and balanced-reconciliation lineage, and certification revalidates the current mapping profile, latest reconciliation, retained reconciliation id/fingerprint, tenant/company scope, and reconciliation ledger book before moving a retained artifact to Certified. Certified-looking mapping profiles with only generic support evidence or wrong-profile approval evidence are downgraded to Draft and cannot emit generated export lines, while certified-looking mapping profile upserts from reviewed automation are rejected before certification state is retained. Generated export lines are also suppressed when any retained dimension mapping is uncertified or missing canonical fund, entity, ledger-book, operating, investment, neutral account, or external-GL scope on either the Meridian or external GL side. Retained ready-for-review export packages can be certified with reviewer notes and evidence, duplicate or draft certification is rejected, and certification also fails closed if retained package state has live external GL posting enabled, lacks a posting-disabled reason, has current mapping/reconciliation blockers, was supplied by reviewed automation instead of a human operator, or the supplied certification evidence does not reference the retained export package id, certification id, export ledger book, and exact export period in the same artifact. Live external GL posting remains disabled until a separately approved adapter and release gate publish Meridian-owned ledger entries. Controlled export-package manifests retain generated mapped lines, mapping/reconciliation lineage, evidence links, validation state, deterministic content hash, and `ExternalPostingAllowed = false` posture for review without creating a live posting path; manifest retrieval also revalidates current provider posting capability and retained posting-disabled state so tampered retained packages cannot emit a live-posting artifact. UI Shared maps endpoints and supplies credential-backed provider registration, but it does not own GL evidence reconciliation, mapping validation, export-package safeguards, or posting-disable posture.

The canonical external-export dimension mapping scope includes customer, vendor, and project
dimensions in addition to fund, entity, ledger-book, operating, investment, neutral account, and
external-GL scope, so generated guarded-export lines remain blocked until both Meridian and provider
dimension mappings cover the full relationship context.
Guarded external-GL export packages also preserve optional tenant/company scope in package identity,
manifest payloads, and content hashes. Manifest and certification lookup can be filtered by that
enterprise scope so one company's retained external-GL artifact cannot be retrieved or certified
through another company's session.

Guarded export validation also fails closed when the selected mapping profile targets a different
ledger book than the export package, and generated export lines are suppressed until the mapping
profile is certified for that selected book.
It also fails closed when a registered provider advertises live external-GL posting capability, so
the guarded export lane remains import-first and review-only even if an adapter exposes posting in
its capability metadata.

External GL export certification evidence must carry certification intent plus retained export
package id, certification id, export ledger book, and exact-period scope on the same evidence artifact; split support
and approval links are not enough for certification.
External GL mapping-profile certification evidence follows the same rule: retained mapping
approval, certification, sign-off, or review evidence must identify the mapping profile or
provider/fund scope on the same evidence artifact before the profile can feed generated export
lines. Retained guarded export packages can be listed by provider, fund, ledger book, certification
state, tenant, and company so operator/admin surfaces can review retained export history and
certification posture without knowing a package id in advance.

Accounting close projections live here as deterministic Financial Operations behavior. Journal
posting, FX translation, trial-balance, roll-forward, source-linked audit, and close evidence gates
are exposed to UI Services and WPF without making those surfaces own accounting-close state.
Trial-balance projection preserves `LedgerDimensionSetDto` on journal lines, buckets same-account
activity separately by dimensional scope, and supports scoped close/report filters for fund, entity,
sleeve, strategy, investor, capital account, instrument, tax lot, cost center, counterparty, neutral
organization/portfolio/book/account/customer/vendor/project dimensions, and external-GL dimensions
without inferring scope from account names. FX translation adjustments generated from those trial
balance rows retain the same dimensions and roll forward into the matching dimensional close row
instead of collapsing adjustments to account-only reporting buckets.
Production-readiness assessment now requires retained ledger-book-scoped evidence that period
reports, cross-period reports, journal dimension filters, and guarded external-export dimension
mappings preserve those canonical dimensions before dimensional reporting is treated as rollout-ready.
`AccountingCloseManagementService` now projects a `ClosePeriodPlanDto` from the Operations
Continuity workflow, converting workflow checklist tasks into dependency-aware close tasks,
Operations approvals into sign-off rows, close-package publication into period-lock posture, and
retained late-adjustment requests into materiality-policy validation issues. Workflows that are
started with a ledger-book scope retain that `LedgerBookId` through workflow summaries, workflow
detail, and the close plan so report-package, close, and ledger-book review surfaces do not lose
book context after handoff from Operations Continuity. Open workflow duplicate guards allow
distinct ledger books for the same fund period while still blocking same-book or ambiguous
fund-level duplicates. Close-backed accounting report packages inherit the close plan
book when the request omits one, block explicit ledger-book mismatches during package assembly, and
revalidate the current close-plan book before certification so certified exports cannot drift across
books. Report packages with ledger-book scope require retained ledger, reconciliation,
rendered-report, and NAV support evidence links that name the same ledger book before the package
can reach ready-for-review certification; close-backed packages also recheck that evidence against
the close plan book before certification. When `StorageOptions`
is registered, late-adjustment requests and task-level close sign-off decisions are retained
through an atomic JSON snapshot under the configured storage root and reproject after restart.
Malformed, null, or incomplete close-management snapshots fail closed and remain untouched for
recovery; a later sign-off cannot reinterpret missing slices as empty and overwrite retained close
evidence. Once a service has observed or written the durable snapshot, disappearance of that file
also fails closed instead of being treated as first-time initialization.
The final close-plan control is the shared `Post closing entries` gate. After the existing task,
sign-off, evidence, and version checks pass, the management service projects the current scoped
revenue/expense residual, queues the deterministic closing-entry draft into the governed workbench,
and waits for independent submit, approval, and posting. It rechecks that gate at the hard-close
mutation boundary and finalizes the actual ledger period before publishing the workflow close
package; an unavailable workbench, an unapproved current draft, a pending reversal, or any residual
temporary-account balance fails closed. The projection fingerprint makes retries reuse the same
draft while a late approved adjustment queues only its new closing delta. Governed reopen requires
human Controller authority plus retained restatement approval evidence, creates or reuses every
source-linked closing-batch reversal draft before moving the ledger period back to soft close, and
supports deterministic retry if the first reopen attempt stopped after draft creation.
Close blocker/evidence reviews are retained in the same close-management snapshot as explicit
operator review records; they require human origin, notes, scoped close-review/blocker evidence
that identifies the active issue, target, workflow or period, and selected ledger book, and they do
not clear the underlying validation blocker or satisfy period-lock gates.
Close-period plan configuration is also governed through this service: human-origin commands can
retain materiality policy setup, task display/owner/due-date overrides, role-scoped approval counts,
required evidence text, role-scoped sign-off matrix rows, and explicit task dependencies only when retained close-plan setup evidence
names the workflow or exact period and selected ledger book on the same artifact; requests that carry
the loaded configuration timestamp are rejected when a newer retained setup version already exists.
Task sign-off decisions retain authenticated actor, role, notes, and evidence, reject duplicate
actor-role decisions, actors who acknowledged the task, roles outside the task's sign-off matrix,
or incomplete prerequisite tasks, require retained approval/sign-off/control/review evidence that
identifies the close task, workflow, sign-off role, and workflow or exact close period on the same
artifact, count only
approved decisions toward the configured role-scoped approval cap, and promote the close task only when
retained approved decisions satisfy the configured role-scoped task approval count. Rejected retained sign-off
decisions block the close task, close-calendar milestone, and close-plan validation until operators
remediate the failed control; additional role decisions are rejected while that retained rejection
is still active. Each projected close
task now carries sign-off requirement rows so browser, WPF, report
certification, and export workflows can inspect required role, required approval count, approved
count, satisfaction state, and required evidence without rebuilding close matrix rules locally.
Unsatisfied close sign-off requirements also emit critical close-plan validation blockers even when
the upstream checklist row is marked done, so close cockpit, report certification, and period-lock
consumers cannot treat workflow task completion as retained approval evidence.
The same close plan carries close-calendar milestone rows derived from checklist due dates,
dependencies, sign-off counts, evidence, blockers, and period-lock state so accounting/reporting
surfaces can render calendar posture without reinterpreting workflow checklist rows. It also carries
service-owned operating coverage rows that summarize close-plan setup, dependency graph,
sign-off-matrix, late-adjustment, blocker-review, and period-lock readiness from the same validation
issues and retained evidence used by the lock gate, so browser and WPF clients do not infer close
operating coverage from scattered task or validation rows. The late-adjustment command remains a governed close review artifact; it does not
mutate posted journal entries and material adjustments require controller approval before final
close certification. Late-adjustment requests require retained late-adjustment evidence that
identifies the journal entry, workflow, or exact close period on the same artifact before a row is
stored, and review decisions are retained with authenticated actor, decision notes, and approval,
rejection, decision, or review evidence that identifies the retained request, journal entry,
workflow, or exact close period on the same artifact; generic close support evidence and split
support/provenance links are rejected for the governed request/review gates. Duplicate retained requests for the same journal entry within a
close workflow, duplicate decisions, and decisions after close-package period lock fail closed.
Pending material late adjustments now emit critical close-plan validation blockers until a
controller review approves or rejects the retained request, keeping period-lock and report-package
certification consumers from treating unresolved material adjustments as advisory close notes.
The same service exposes a governed close-period lock command that requires human-operator origin,
current workflow version, scoped close-package/report-pack/period-lock evidence, linked report
package id, and a close plan with no critical blockers before delegating to
`IOperationsContinuityWorkflowService.CloseWorkflowAsync`. The result carries the updated close
plan, the underlying operations transition, and service-owned blocking issues so browser, WPF, and
shared endpoints can show the same lock readiness without issuing the operations close command
directly.
`AccountingReportPackageService` assembles the implementation-grade report package DTO family:
financial statement package, investor capital statement, realized gain/loss report, NAV package,
certification, validation issues, deterministic report-line provenance, deterministic export
artifact rows, service-owned close/report readiness rows, and optional restatement workflow metadata.
It accepts explicit canonical
`LedgerDimensionSetDto` scope on package requests, validates conflicting fund, ledger-book,
investor, and capital-account dimensions, preserves optional tenant/company scope, and stamps the
retained ledger book and dimension scope onto child financial statement, investor capital, realized
gain/loss, NAV, export, and provenance artifacts so report consumers do not have to infer
dimensional or tenant scope from package identifiers or parent rows. It carries close-plan
validation into the package certification state, keeps
standalone packages ready-for-review when non-blocking warnings remain, returns draft state when
ledger-book scope is missing, and uses ledger-book-scoped retained package identifiers so primary,
GAAP, tax, or other book packages for the same fund period do not overwrite one another. Explicit
dimension-scoped packages add a deterministic scope suffix so entity, strategy, capital-account, or
external-GL packages for the same book and period can coexist. Tenant/company-scoped packages add a
deterministic enterprise scope suffix so same fund/period/book packages cannot collide across
companies. Package history can also be filtered by ledger book, dimensions, tenant, and company so
close, reporting, and export review surfaces inspect the intended enterprise book/scope rather than
a fund-period aggregate. Missing retained report evidence is a critical package blocker and is
carried into the report-evidence readiness row, so financial statements, NAV, restatement, and
export artifacts cannot appear ready for review without retained ledger, reconciliation,
rendered-report, and NAV support evidence. Standalone package evidence that names a different
ledger book is also carried into that readiness row so operator review surfaces see wrong-book
support evidence instead of only a package-level validation issue. Package dimension mismatches are
also projected through a dedicated report-dimension-scope readiness row, covering fund, ledger-book,
investor, capital-account, and explicit dimension-scope blockers before certification.
Report export readiness also fails closed when retained export artifacts are missing evidence,
content hashes, ledger-book alignment, or package dimension-scope alignment, so downstream
certification surfaces do not treat artifact retention as complete from certification state alone.
It blocks certification when close-plan evidence is missing, close checklist dependencies are
incomplete, the attached close workflow has not reached period-lock, approved sign-offs are missing,
or material late adjustments are still unapproved. It also blocks restatement certification when
retained certified prior-package lineage or retained restatement evidence is missing, requires
restatement lineage evidence to name the exact prior package or certification id being restated, and
retains package history through an atomic JSON snapshot when `StorageOptions` is registered.
  The service also owns the retained certification transition: only ready-for-review packages without
  critical validation issues and with a retained close workflow can move to `Certified`, duplicate
  certification is rejected, and reviewer notes plus evidence links are persisted back across the
  retained package and child report artifacts.
Close-backed packages retain the source workflow id and re-query the current close plan at
certification time, so a package assembled while ready-for-review cannot be certified after a new
period-lock blocker, incomplete checklist item, missing sign-off, or material late adjustment appears.
Certification evidence must be a retained approval, certification, sign-off, or review artifact
that references the retained package id, certification id, ledger book, exact package period,
tenant/company scope when the package is enterprise-scoped, and explicit dimension scope when the
package is dimension-scoped in the same artifact, so split generic support plus wrong-period or
wrong-scope approval evidence cannot certify a different
report package. Report package certification, close task sign-off, and late-adjustment request/review commands also reject
assistant or automation-origin requests before retaining approvals, sign-offs, decisions, or
certified report evidence.
Close task sign-off evidence must name the exact checklist task, sign-off role, workflow or close
period, and ledger book when scoped; extended role or period tokens cannot satisfy retained approval
provenance by prefix.
Late-adjustment request and review evidence uses the same exact-period provenance requirement, so
wrong or extended close-period tokens cannot request or approve material close adjustments for a
different period.
Child export artifacts retain ledger-book and canonical dimension scope, and receive certified
timestamps plus recomputed content hashes that include the book, dimensions, certified state, and
retained certification evidence. When the package is a restatement, final certification also
requires the approval evidence to name the exact prior package being restated, promotes the
retained restatement workflow metadata to approved, and merges the certification evidence into the
statement and NAV restatement records.
Certified accounting report packages are immutable at the retained package boundary; rebuilding the
same fund/period package after certification is rejected so corrections must use governed
restatement lineage instead of replacing certification evidence.
Provenance rows identify the statement, report line, amount, source kind,
fund/investor/capital-account dimensions, and retained evidence used for balance sheet, income
statement, statement of changes in capital, investor capital, NAV, and restatement lineage rows.
Close/report readiness rows classify checklist sign-off, period lock, late-adjustment review,
report evidence, export certification, and restatement workflow posture with blocker counts,
retained evidence, ledger-book scope, and canonical dimensions so operator surfaces consume the same
certification checklist that Financial Operations uses to gate package certification.
Export artifact rows identify the retained output kind, format, route, ledger book, dimensions,
certification-state-bound content hash, source statement id, evidence links, and certification state for financial statement PDFs/workbooks,
investor capital statements, realized gain/loss CSV, NAV packages, report-line provenance
manifests, and restatement manifests. The generated routes resolve to controlled JSON retrieval
manifests that preserve evidence, content hashes, certification state, and an explicit
`ExternalPostingAllowed = false` guard. Actual artifact byte rendering remains downstream report
renderer work; the accounting service owns the certification manifest state.

Accounting-basis policy and ledger text-journal reporting also live here. Application composition
registers the policy/projection services and the CLI command invokes the text-journal report service,
but Application no longer owns accounting policy resolution, ledger write projection metadata, or
text-journal parser/report semantics.
`AccountingJournalDraftService` accepts shared ledger-book scope and treasury ledger context, fails
closed before governed write projection when a draft is missing ledger-book scope or a retained
line-level book dimension conflicts with the draft ledger book, and stamps the resulting journal
metadata with effective date, idempotency, fund-event, capital-account, investor, payment-intent,
and settlement references before a governed ledger write is projected. Keep this behavior in
Financial Operations so private-capital and payment-linked drafts are validated once before browser,
WPF, storage, or reporting surfaces inspect them.
Operations Continuity ledger-posting candidates preserve `LedgerDimensionSetDto` on each candidate
line and map that scope into immutable ledger line dimensions before appending the governed journal
write, so close, reconciliation, report, and external-GL consumers do not have to infer line scope
from account names or journal-level metadata.
`AccountingPostingCandidateService` bridges Rules Studio posting-rule dry runs into that governed
journal draft path. It evaluates a source event through the shared accounting-configuration
service, passes tenant/company/fund/ledger-book scope into dry-run and workspace lookup, resolves
generated account paths through the active chart without guessing account type, preserves generated
dimensions and evidence on the returned candidate payload, carries generated line dimensions into
the draft request, and then calls the draft service to produce only an approval-gated posting
command candidate. The draft request keeps the selected Rules Studio posting rule id/version and
dry-run correlation separate from the accounting-policy rule id, then stamps that provenance onto
the governed journal metadata with source-event identity. The draft service also retains
line-entry keyed dimension tags on the governed write metadata so downstream ledger-book reports
and export mapping can recover line-specific
fund/entity/cost-center/counterparty/external-GL scope without adding a live posting path. It does
not append ledger entries or bypass the manual-journal lifecycle. Source-event posting candidates
now require explicit ledger-book scope and a ledger-book aggregate id that matches that scope, then
fail closed before draft/write creation when the request is unscoped or the aggregate boundary is a
source transaction instead of the target book. Tenant-scoped candidates cannot fall back to another
company's workspace, so Rules Studio dry-run output cannot become a governed posting candidate
through a fund-level fallback configuration.
The generated candidate path also preserves the neutral operational dimensions carried by
`LedgerDimensionSetDto` - organization, portfolio, book, account, customer, vendor, and project -
through generated posting lines, governed draft lines, and approved append writes so reporting and
external-GL mapping do not lose non-fund dimension scope at the rule-to-ledger boundary.
Typed instrument-to-journal fields are additive assertions on that same candidate path.
`AccountingBookContextDto` is re-resolved through `ILedgerBookService`, including book owner,
period, basis, policy/version, currency, fund, and dimension scope; the client snapshot never grants
posting authority. Economic-event and projection references must agree with retained source-event
identity, evidence, effective date, instrument identity, and `BookPositionId`, while candidate and
generated-line `PositionId` dimensions must match. `AccountingRulePackReferenceDto` is validated
against the existing accounting policy rule pack and selected Rules Studio rule/version rather than
creating another rule authority. Any mismatch remains a blocking candidate issue before draft/write
creation.
Security Master remains the canonical source of instrument identity, Instruments/Asset Operations
own economic projections, and this module owns the governed candidate/approval handoff. These
optional fields add no Financial Operations persistence, direct ledger-entry input, or alternate
posting route; the approved immutable `JournalEntry` remains the accounting aggregate.
`AssetAccountingEventSpineService` generalizes that authority boundary across Acquisition,
Capitalization, Valuation, Income, Corporate Action, Impairment, Depreciation/Amortization, and
Disposal. It re-reads the immutable Projected spine version, authoritative book position, ledger
book, period version, accounting policy, and promoted rule pack, rejects any client assertion drift,
and appends Drafted only after Rules Studio returns a balanced approval-gated candidate. Generic
`AssetAccounting.*` candidate requests are rejected so callers cannot bypass this server-owned
authority path.
Amortization may resolve its exact event and evidence from retained position lineage history,
bound to the same current position version, security and ledger book. Unretained or mismatched
occurrences remain blocked; a reviewed preparation does not grant posting authority.
For the MBS factor-paydown model, candidate creation re-resolves the persisted holder role, book
position, factor economic state, and projection lineage, reruns the Instruments projector, and uses
the server amount for Rules Studio. Missing or stale projection state, cross-book identity, evidence
drift, event/lineage drift, a missing or mismatched authoritative rule-pack reference, or a
client-supplied amount mismatch blocks the candidate before approval. Factor detection is anchored
to the canonical event type as well as projection lineage, so omitting or relabeling a client field
cannot bypass server recalculation.
`AccountingPostingCandidatePostService` is the separate append gate for approved generated
candidates. It requires a configured Postgres-backed `ILedgerJournalStore`, a human-operator action
origin, retained source-event identity, approval evidence, an aggregate id equal to the target
ledger book, a pending approval-gated posting command, a matching ledger book/accounting basis,
journal metadata that names the approved ledger book, retained line dimensions whose book scope
matches that ledger book, and a period owned by that book before calling the journal store. Replays
for the same `(ledger book aggregate, source event)` return the existing journal, while the same
economic event may still produce separate GAAP, cash, tax, statutory, or primary postings because
each basis uses its own ledger-book aggregate.
A new amortization batch, reversals included, also awaits the optional `termsCapabilityCheck`
before the Approved lifecycle stage is appended and its posting transaction opens; `LedgerFeatureRegistration` (Application) passes the Security
Master terms capability verifier's `VerifyAsync` when one is registered, because this layer cannot
reference it. An exact replay of a retained amortization journal is still served, and other intents
are not gated.
Canonical asset acquisition and disposal candidates additionally require the Postgres atomic
tax-lot journal store. Acquisition creates the new lot in the journal transaction; disposal consumes
explicit selected lot ids under exact expected-version/open-quantity CAS. Both paths retain the
mutation fingerprint, evidence, relief policy, before/after snapshots, correction lineage, and
idempotent replay result. The event spine records Approved and Posted only from the durable journal
identity and balanced posted amounts returned by that boundary.
New acquisitions always retain canonical quantity basis, acquisition currencies/FX, both bases,
holding date and lot-bound approval evidence. A face acquisition must explicitly state its
amortization method, including `NoAmortization` when that is the reviewed choice. Face terms must
be complete, positive, consistent with ledger quantity, and carry a factor in `(0, 1]`;
constant-yield selections require an effective yield greater than `-1`. Invalid terms and missing
methods fail before a new draft. An older incomplete Drafted or Approved candidate can supply
an independently reviewed `AcquisitionTermsCompletion` on the existing posting request without
rewriting the draft, its original approval or economic-event identity. The supplement binds the
retained draft fingerprint, lot ID, explicit method and yield; it cannot change quantity, price,
scope or other retained facts. The authenticated approving actor must match its independent
reviewer, and its review cannot precede the retained Drafted attestation. Completion evidence joins
the immutable journal command, atomic receipt and Posted attestation. Exact committed legacy
batches replay their retained shape without inventing facts;
their enrichment remains the governed backfill workflow.
Bounded cashless `RegS144AExchange` and `AdvanceRefunding` candidates use the same governed path
with a retained `OpenLotSuccessorInstructionDto`. Independent approval covers its predecessor,
create-only successors, reference versions and exact allocation. Before projection or drafting, the
source Security Master record must cover the event's effective date within its inclusive UTC
effective-date interval, even when a later accounting timestamp falls within that interval.
Before `Drafted` is retained, each successor record must also cover the event date.
Successor source authority uses the economic date even if the source has expired by the later
accounting timestamp; the strict recorded-as-of lookup remains required. Preparation and drafting
compare complete source and target projection hashes with the reviewed instruction. Drafting also
rejects labels reserved by any open or closed lot in the complete carrying account and ledger book.
Successor journal lines preserve that entire account identity, and incompatible mapped accounts
fail before drafting. Atomic posting rechecks these guards under its transaction locks.
Drafting also requires retained wash-sale deferral reads across all sale
dates and follows at most 32 same-book predecessor lots, using immutable acquisition lineage,
the legacy successor instruction, or the retained immutable birth receipt. Any separately retained
deferral on the predecessor or its ancestry is refused until reviewed successor carry lineage is
supported: unchanged or later holding dates still retain a separate basis claim. Missing, ambiguous or
cyclic ancestry also fails closed. Deferrals are not copied or fabricated. Posting rechecks that instruction
against the drafted event, embeds its fingerprint in the journal and sends the complete mutation
set to the atomic store. The journal reclassifies the predecessor's current basis to its successors;
the instruction also retains original acquisition basis, currency/FX, holding dates and refunded-only
Schedule D treatment. This successor path binds Security Master currency to retained acquisition
currency while the event and book retain functional currency; it does not obtain a new FX rate.
Other action types and multiple-predecessor mutations remain unsupported by
this bounded successor path.
For this spine, a same-source journal is a replay only when its deterministic journal identity,
complete Drafted candidate/result fingerprints, policy/rule pack, approval evidence, amounts,
lines, currencies, and dimensions all match. Reviewed correction candidates use the same Pending
approval normalization at drafting and post-time reconstruction. Retained correction review permits
adjustment preparation; the separate
posting approval still requires an independent reviewer before any journal or lot mutation.
Lots retain Security Master and book-position scope;
disposal retains selected acquisition unit cost as a snapshot assertion, certifies current canonical
relief basis across the scoped pool, and rechecks the exact asset-relief journal line under the same
serializable transaction and effective policy revision. A mismatch is a collision and blocks posting.
External accounting-system providers remain read-only import, reconciliation, and export-package
surfaces; this service appends only Meridian-owned ledger facts.
The retained approval evidence for generated candidate append must name approval intent, fund,
ledger book, and source event on the same artifact, plus tenant and company when the request is
enterprise-scoped, so generic workpaper links cannot approve a different book or company by
association. The approving operator must also be independent from the source-event candidate
preparer before the append gate can move a generated candidate into the Meridian ledger.
Production certification profiles also fail closed before persistence when a retained profile marks
posting rules, journal lifecycle, close/reporting, external GL, reconciliation, direct lending,
strategy ledger reads, or dimensional reporting controls as certified without evidence that names
the selected tenant, company, fund, ledger book, and the specific certified control family. Each
positive control requires a complete typed retained-evidence identity; boolean flags, service or
endpoint availability, legacy full-token links, and synthesized profile/report references cannot
certify the profile.

Payment approval and bank-transaction records also live here. `IBankingService` publishes the
approval workflow and `IBankTransactionSource` evidence surface used by reconciliation, Plaid
workstation flows, and Direct Lending tests without making Direct Lending own bank-side
transaction state. Approval and rejection requests carry the reviewed-automation action origin so
assistant or automation-origin drafts can be rejected before payment approval state changes. Payment
approval no longer records bank-side transactions by itself; retained bank confirmation, return,
reversal, or failure evidence is recorded through an explicit bank-evidence command after approval,
and that bank-side transaction retains the operator that recorded the evidence. The bank-evidence
command also carries reviewed-automation action origin and rejects assistant or automation-origin
requests before the cash-evidence record is retained. This keeps payment work in the
request/approval/cash-evidence lane rather than treating approval as live payment execution.
A payment records the tenant and company of the session that started it, with or without a ledger book.
`PaymentCompanyScope` is the one rule for who may see and act on it: only that tenant and company, or
anyone holding the permission when it records neither. `GetPendingPaymentsForCompanyAsync` lists one
company's pending payments in full and says only whether payments with no recorded company exist.
`InMemoryBankingService`, used when no banking database is configured, loses payments on restart.
Operations Continuity also projects reviewed-automation output artifacts for extraction, match
suggestion, journal draft, report commentary, audit request list, missing-support, and evidence
summary review stages. These artifacts are review rows backed by retained workflow evidence; they
do not create a path for assistant-origin posting, approval, payment release, report publication, or
evidence deletion.

## Audit hardening (2026-11)

- **Statement reconciliation cancellation.** `StatementReconciliationOrchestrator` rethrows caller cancellation instead of writing a durable `Failed` checkpoint. The checkpoint stays at its last completed stage, so the run can resume.
- **Daily reconciliation runs.** `ReconciliationRunOrchestrator` keys runs as `recon:<yyyy-MM-dd>:<CCY>`, so runs for different base currencies never share a cached result. Capture is serialized per key: concurrent first runs capture once, and a slow capture for one key never blocks cached lookups or captures for another.
- **Legacy ticker re-key by era.** `LedgerSecurityKeyRekeyService.PlanAsync` reads each legacy ticker-keyed account's posting window (`LedgerLegacyPostingWindows`) and resolves its ticker in that era, so a ticker renamed since the postings still maps to its security, and one reused inside the window stays unmapped (Security Master review Priority 2 step 3).

## Diagrams

`DIA-ASSURANCE-LOOP`

## Recurring accrual economic-obligation claims (2026-11-25)

The recurring document session shared by the file and PostgreSQL stores pins optional daily-lot
economic-obligation keys write-once under its exclusive lease before CD intake, and the shared
document rules refuse a retained obligation owned by more than one occurrence. Keys exclude
schedule/template/model versions, so overlapping schedules or cadences cannot draft the same daily
holding accrual twice. Exact retries and process restart retain ownership; claims survive failure and
corrections use audited reversal/rebook. Optional claim fields are omitted for legacy occurrences.
See [recurring journal](../../docs/domain/recurring-journal.md#declared-certificateofdeposit-accrual-profile).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-FINANCIAL-OPERATIONS -->
| Roadmap item | Title |
| --- | --- |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W5X-FINOPS-001` | Financial operations control center |
| `W5X-CONNECT-001` | Custodian and broker statement connector library |
| `W5X-STMT-ONBOARD-001` | Statement reconciliation onboarding wedge |
| `W9-ASSET-010` | Asset Accounting Event Spine and atomic lot posting |
| `W10-RECON-001` | Durable break lineage identity and run-over-run break diff |
| `W10-RECON-002` | Break clustering and bulk-resolution activation |
| `W10-JRNL-001` | Durable recurring journal schedules and draft runner |
| `W10-SEAM-001` | Unified close-readiness projection behind one shared contract |
| `W10-RECON-003` | Unified tolerance model and what-if replay workbench |
| `W10-RECON-004` | Operator-taught match rules with promotion gate |
| `W10-PERF-001` | Portfolio and investor return measurement |
| `W10-CONSOL-001` | Intercompany elimination on consolidated ledger views |
| `W12-ICAGREE-001` | Intercompany accounting profiles and legacy attribution |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
| `W12-ICPAIR-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
| `W12-ICINCOME-001` | Policy-governed intercompany revenue and expense elimination |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-FINANCIAL-OPERATIONS -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.FinancialOperations/Meridian.FinancialOperations.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~OperationsContinuityWorkflowServiceTests|FullyQualifiedName~OperationsReviewedAutomationProjectionTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~OperationsContinuityEndpoints_ApprovalPolicy --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~OperationsContinuityEndpoints_CloseCalendar --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~OperationsContinuityEndpoints_ApprovalPolicy|FullyQualifiedName~OperationsContinuityEndpoints_CloseCalendar|FullyQualifiedName~StorageFeatureRegistrationTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~StatementValidationServiceTests|FullyQualifiedName~StatementRepositoryTests|FullyQualifiedName~StatementReconciliationOrchestratorTests|FullyQualifiedName~StatementReconciliationContextAdapterTests|FullyQualifiedName~StatementMatchingEngineTests|FullyQualifiedName~CanonicalReconciliationMatchingEngineTests|FullyQualifiedName~StatementReconciliationServiceTests|FullyQualifiedName~StatementImportAndMatchingTests|FullyQualifiedName~StatementFixtureScenarioTests|FullyQualifiedName~StatementBreakClassifierTests|FullyQualifiedName~ReconciliationContractsTests|FullyQualifiedName~BrokerCustodianMatchingPipelineTests|FullyQualifiedName~ReconciliationApiServiceTests|FullyQualifiedName~StatementImportCommandsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ReconciliationEngineServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~AccountingSystemIntegrationServiceTests|FullyQualifiedName~ProviderConnectionEndpointsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~AccountingCloseServicesTests --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PaymentApprovalTests|FullyQualifiedName~BankTransactionSeedTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~AccountingPolicyServiceTests|FullyQualifiedName~LedgerCliCommandTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~Reconciliation.Connectors" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

### API and contract notes

`IOperationsContinuityWorkflowService` publishes account-period close workflow commands and reads. `IOperationsContinuityRepository`, `IOperationsWorkflowAuditStore`, `IOperationsContinuityTransitionCommitStore`, `IOperationsContinuityWorkflowStartCommitStore`, and `IOperationsContinuityTransactionalCommitStore` publish workflow persistence and atomic transition/audit/ledger commit contracts. `IOperationsApprovalPolicyMatrixService` publishes the policy matrix consumed by shared workstation endpoints. `IOperationsCloseCalendarService` publishes close-calendar reads and governed item upserts. `IPrivateCapitalCloseCockpitService` is implemented here to publish the contract-owned close cockpit projection while endpoints remain in UI Shared. Accounting-close services publish journal posting, FX translation, trial-balance, roll-forward, and evidence-gate projections. `IAccountingPolicyService`, `IAccountingBasisProjectionService`, and `IAccountingBasisProjectionSetService` publish accounting-basis policy lookup, ledger write metadata projection, and one-source-event-to-many-book projection candidates for application workflows (a projection set targets each ledger book at most once, so one source event never yields two candidates for the same book-scoped posting identity). `LedgerTextJournalReportService` publishes CLI-facing text-journal parsing and report rendering. `AccountingSystemIntegrationService` publishes provider listing, import preview/latest import, and latest external-GL reconciliation reads over `IAccountingSystemProvider` contracts. `IBankingService` publishes payment approval records, direct payment lookup, explicit bank-evidence recording, and bank-transaction evidence workflows over `Meridian.Contracts.Banking` DTOs. `IStatementRunWorkflowService`, `IStatementReconciliationValidationService`, the concrete `StatementReconciliationService`, `StatementReconciliationOrchestrator`, and `StatementValidationService`, and reconciliation repository contracts publish statement intake, validation, matching, persistence, and casework orchestration for commands and UI services. DTOs remain in `Meridian.Contracts.Workstation`, `Meridian.Contracts.AccountingSystem`, `Meridian.Contracts.Banking`, and `Meridian.Contracts.Ledger`; authorization roles and permissions come from `Meridian.Identity.Auth`; durable local writes use `Meridian.Storage.Archival.AtomicFileWriter` and banking persistence uses `Meridian.Storage.Banking`.
`IAccountingPostingCandidateService` consumes `PostingRuleJournalCandidateRequestDto` and returns
`PostingRuleJournalCandidateResultDto` from the shared ledger contract surface so browser and WPF
can call the same source-event-to-draft candidate path without owning posting-rule execution or
ledger-posting semantics. `IAccountingPostingCandidatePostService` consumes the approved post
request and appends the candidate write through storage only after the ledger-book aggregate,
source-event, approval, period, and basis checks pass. Requests carry tenant/company/fund/ledger-book
scope through dry-run, chart resolution, candidate metadata, and post execution so the bridge follows
the same isolated configuration workspace as the Rules Studio store.

### Migration and archive notes

`OperationsContinuityWorkflow`, `OperationsContinuityWorkflowService`, workflow repository/store contracts and implementations, status derivation, audit hashing, `OperationsApprovalPolicyMatrixService`, `IOperationsApprovalPolicyMatrixService`, `OperationsCloseCalendarService`, and `IOperationsCloseCalendarService` moved from `src/Meridian.Application/OperationsContinuity` into this module. Statement reconciliation models, contracts, services, repositories, orchestration, mapping/tolerance profiles, matching engines, break classification, decision journals, and statement-run workflow services moved from `src/Meridian.Application/Reconciliation` into this module. `ReconciliationEngineService` moved from `src/Meridian.Application/Services` into this module and now consumes the contracts-owned Security Master query surface. Accounting close services moved out of the legacy Application accounting-close folder into `AccountingClose/`. Payment approval and bank-transaction services moved out of the legacy Application banking folder into `Banking/`. Accounting policy/projection services and ledger text-journal parser/reporting services moved out of the legacy Application ledger folder into `Ledger/`. `AccountingSystemIntegrationService` and `PrivateCapitalCloseCockpitService` moved from `src/Meridian.Ui.Shared/Services` into this module. Application composition, command handlers, and UI services consume these module services but do not own their workflow state, policy implementation, reconciliation state, matching rules, statement-run persistence, portfolio-vs-ledger reconciliation engine behavior, external-GL reconciliation, bank-side transaction state, accounting policy/projection behavior, ledger text-journal semantics, accounting-close projections, private-capital close proof, or posting-disable posture.

### Intercompany journal drafts, counterpart picking and confirmation close policy

`IntercompanyConfirmationClosePolicyRules` and `IntercompanyConfirmationClosePolicyService` hold the maker-checker
lifecycle of a book's confirmation close policy (ADR-032): propose with a reason, approval by someone else,
reject or disable with a reason, at most one proposed or active policy per book. `IntercompanyConfirmationCloseGate`
evaluates an active policy at the selected period end through `IIntercompanyBalanceConfirmationSummarySource`
(implemented by `IntercompanyBalanceConfirmationService`). `FinancialOperationsCommandCenterReadService` adds the
`intercompany-confirmation` contributor only for a book with an active policy: `Blocked` for a listed finding,
`Ready` otherwise, `Unavailable` when the period or confirmation status cannot be read. The advisory list is unchanged.

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the nearest docs when behavior or workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`

### Configured posting accounts and automatic policy authority

`ConfiguredLedgerAccountResolver` exposes the shared chart lookup through Contracts. It requires
an exact owner/book/configuration revision and one active account with the expected classification
and compatible account/instrument bindings; no account name or numeric prefix infers a type.
Execution and direct lending consume this seam without introducing another chart.
`AccountingAutomaticPostingPolicyValidator` resolves the exact effective policy/rule and requires
retained evidence, `AllowsAutoPosting=true` and `RequiresApproval=false`. Its authority lease uses
the existing policy mutation gate and remains held through a new posting, preventing a rule edit
from racing the append. This is separate from the human candidate review workflow, whose approval
requirements remain unchanged. Ledger storage independently checks the durable operator grant.

Automatic fill grants retain immutable policy snapshots. `AcquireRetainedPolicyAuthorityLeaseAsync`
restores an absent policy version after process restart under the existing policy mutation gate; it
compares exact policy content (excluding creation time) when the version already exists and refuses
to overwrite changed content. The matching lease remains held through each new append. Grant
revocation and exact effective source-rule authority are independently checked in PostgreSQL.
