---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-APP
path: src/Meridian.Application
status: active
owner_lane: Runtime Host
last_reviewed: 2026-12-10
---

# src/Meridian.Application

### Month close

`Accounting/MonthClose/MonthCloseReadService` returns the authoritative version of each ledger period as
invariant integer text. Current checks can still need attention in a hard-closed month. The [month
inspector](../../docs/operators/monthly-close.md#inspect-a-locked-month) uses the selected version to
retrieve the retained journal population independently of those checks.

### Opening balances

`Accounting/AccountOpening/AccountOpeningService` separates the [opening review](../../docs/operators/account-opening.md#review-and-post)
from the retained posting. A blocked review can contain incomplete lot subtotals. Only the posted view
reads the journal attestation and receipt. Reviewing a staged file never posts an opening.
The reader carries each posted lot's own journal ID from the receipt period, even for split costs.
It refuses inconsistent journal sets and reports only the posted quantities. A same-date repeat
identifies the original opening. A new opening needs evidence for self-attestation or separate users.
The review reports an incomplete file list and includes a verified older selection. Both a repeat
upload and a direct lot read verify that the retained file belongs to the requested scope and stage.
The reports from `LotReconciler` carry the ordered IDs of the verified files alongside the display labels.

### Security Master consumer safeguards

The [operator guide](../../docs/operators/security-master-repairs-and-evidence.md) covers
independent identity repair, file approvals, dated valuation and outbox recovery. Lifecycle
proposals retain both versions for merges. Each individual draft gets its own workflow under
the revision ID. A dedicated workflow also binds each import row to its reviewed file, book
and maker. The selected close supplies accounting coordinates and remains unchanged. A retry
checks the original decision and impact receipt before completing an interrupted approval.
The change dispatcher proposes closed-period review and records the delivery decision before
acknowledgement. Quoted price v4 checks currency and contract units and uses reported
pool factors. Discounted cash flow v3 separates same-day cash from closing value.
Pool and swap schedules use cash-flow context v8. New floating scenarios use v9 and
the reviewed accrual profile keeps v6. Historical contexts retain their schedule rules.

`SecurityMasterMoneyMarketFundDirectory` joins the typed fund projection to the lifecycle
record and reads event histories in a batch. Its dated response uses the current economic
segment's effective date and version. Treasury retains overrides and verifies a canonical
rebuild before writing a checkpoint.

The [host capability guide](../../docs/architecture/modularity-capabilities.md) explains module selection, worker ownership and redacted dependency checks.

[Opening principal and price-source limits](../../docs/architecture/modularity-economics.md)
are documented with their replay and compatibility rules.

Security Master price evaluation is shared between indicative previews and explicit retained selections. Only the selection operation issues a receipt. See the [workspace reader guide](../../docs/architecture/modularity-workspace.md).

The [domain guide](../../docs/architecture/modularity-domain.md) covers conditional conflict resolution, corporate action refresh and bond composition.

The [registration guide](../../docs/architecture/modularity-registration.md) documents the
ordered host plan and database setting precedence. The composition adapters in
`Composition/Features/SecurityMasterServiceRegistration.cs` and
`InstrumentServiceRegistration.cs` bind optional stores and register their services.
An explicitly supplied host configuration owns even missing keys. Invalid settings on an
enabled store fail startup with the setting name and a redacted error.

Security Master file imports return the IDs opened or reopened by each confirmed write on its existing row receipt. An empty list confirms zero. A legacy writer, missing committed readback, newer revision or recording failure leaves attribution unknown (null). The import counts distinct IDs only when every confirmed row has known attribution. Conflict refresh availability is independent of that count. Completed status retains only aggregates.

`BackfillCoordinator.DescribeRequestProviders` projects the tenant's selectable
historical routes from the service that validates requests. The adapter catalog
stays separate. A composite route can combine several adapters and their
intervals. Listing a route does not verify credentials, quota or availability.

Direct-lending in-memory terms validation, terms versions and projection runs reuse the durable
command support's validation and terms-hash owners. Commitment and servicing command amounts
follow the stored currency scale in both paths; persistence and lifecycle handling remain separate.
Fee, write-off, collateral, status, PIK and amortization command retries use the retained request
evidence to prevent a second effect; conflicting command-ID reuse is rejected.
Local workflow collection reads snapshot under the mutation lock and honor cancellation; full
rebuilds replay retained events before advancing the local checkpoint.

Cross-source historical reconciliation requires a known common price basis before comparing
prices or volumes. Missing basis evidence and raw/adjusted mismatches block closure while
retaining each original observation. Equal numbers alone cannot certify comparable prices.
Focused coverage: `CrossSourceBackfillReconciliationServiceTests`, `CrossProviderSimulationTests`.

The JSONL pipeline, scheduled retention and `MarketDataScopedRetention` resolve the same
disposition assessor. The scoped singleton keeps only bounded, short-lived approvals. Maintenance
requires working-set and strategy-history coverage. A host missing the workstation source preserves
candidates. A pipeline without maintenance services does not start automatic removal.
See [market-data disposal](../../docs/architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented).

Direct-lending restructuring validates principal relief before mutation and retains the same applied
amount for servicing principal, drawdown lots, event evidence and the restructuring journal. A stable
command retry returns committed state; changed terms, dates, reasons or amounts conflict. New events
retain the original terms-version and servicing-revision evidence for recovery.

The loan event rebuilder covers every accepted credit and lifecycle event, including historical
in-memory aliases. Recovery applies recorded write-off/amortization amounts, nullable servicer
observations, collateral identity and original status/terms evidence without reposting journals.
Exact duplicates have one effect; conflicting or incomplete aggregate histories fail. New amortization
events retain opening/closing basis, and historical nonzero amortization without basis evidence remains
explicitly unrecoverable. Focused coverage: `DirectLendingLifecycleReplayTests`,
`DirectLendingEventRebuilderTests`, `PostgresDirectLendingCommandServiceTests`,
`DirectLendingRestructuringTests`.

Accounting closes require the historical adapter's explicit raw-price capability. The mark source
validates its raw basis, positive price, symbol, session window, actual provider/feed and source-record
digest. Unsupported or incomplete evidence leaves the mark unavailable and lets the registered chain
try its next provider. The immutable price reference retains these facts through valuation drafts,
journal metadata and retry fingerprints. Research-bar adjustment settings remain independent.
Focused coverage: `AccountingCloseMarkPriceSourceTests`, `AlpacaAccountingClosePriceTests`.

The workstation and desktop close compose `CrossCheckedMarkPriceSource` around that source. It
reads the same session's raw close from an independent real provider (a different provider and
feed, never a simulated one) and grades the mark: `High` when the two agree within
`CrossProviderTolerancePolicy.DefaultBackfillCloseTolerancePercent`, `Low` (so the freshness
policy blocks it) when they disagree, and `Medium` when no second source answers. The verdict is
appended to the evidence reference after `&crossCheck=`; `ValuationMarkCorrectionService` compares
references with that suffix stripped. Focused coverage: `CrossCheckedMarkPriceSourceTests`.

Historical backfill can apply the same idea to research bars. `Backfill.EnableCrossValidation`
(off by default) compares fresh daily composite results with another configured provider under
`CrossProviderTolerancePolicy`. Comparisons require matching instrument identity and a known common
price basis. Observed and simulated bars are compared only within the same evidence type. Stale
fallbacks carry their existing routing status. `CrossProviderValidator` returns a typed
`ProviderCrossValidationResult` (`Agreed`, `Discrepant`, `NoComparisonProvider`, `ComparisonEmpty`,
`ComparisonFailed`, `NotCompared`, `ComparisonSkipped`) with bounded per-session samples measured in
basis points against the midpoint. A missing or failed comparison is never recorded as agreement.
Comparison requests obey the same failure backoff, shared rate-limit state, unmetered quota and
admission slots as serving requests; they take only a free slot (never wait, which could deadlock two
jobs) and are recorded as `ComparisonSkipped` otherwise. The validation profile records the tolerance
and bar limit in effect, so a clone is refused once either has changed. The results are kept on
`ProviderProvenanceReceipt.CrossValidationResults` (null when validation did not run) and shown in
the workstation provenance panel and its exports. Focused coverage: `CrossProviderValidatorTests`,
`CompositeHistoricalDataProviderTests`, `BackfillRoutingRuntimeTests`.

`CorporateActionLotPlanProposer` generates an unreviewed lot successor plan for an accepted split,
reverse split, stock merger or spin-off case (states `TermsConfirmed`, `AllocationPending`,
`AccountingReview`) from the book's open canonical lots the day before the ex-date, and attaches it
as `LotPlanProposal` case evidence keyed by the plan's SHA-256. Spin-off allocations, fractional
units and missing successor securities are left blank and listed as issues. It never drafts,
approves or posts; the reviewer still prepares the reviewed successor instruction for
`CanonicalLotCorporateActionService`. Exposed as `POST
/api/security-master/corporate-actions/cases/{caseId}/lot-plan-proposal`. Focused coverage:
`CorporateActionLotPlanProposerTests`.

`CorporateActionImpactPreviewService` lists the lots and posted journals a source proposal could affect
before it is accepted. It is read-only and calculates no money effect. It finds the replaced action
through `CorporateActionSourceAncestry`, the same walk acceptance uses. Lots come from the retained lot
history on the day before each ex-date, for books that have held the security. Quantity comes from the
as-of lot read; cost comes from `ListTaxLotStatesAsOfAsync`, because the as-of read keeps today's basis,
and is null when that history cannot prove it. Lots with no security identity are not listed; their book
is reported when the ticker matches or is missing. Journals come from every
book the caller's company owns and the caller may read: `RecordedLink` rows name the action through a
`DividendJournalKeys` key, a case's posted journal, or the journal they reverse; other rows only share
the security or ticker. `IsReadComplete` means every read succeeded and no such
lot was found, not that the list is exhaustive. A
failed book is named and never blanks the others. The lot read takes the ledger's shared book lock, so
it can wait briefly behind a posting. Exposed as `GET
/api/security-master/corporate-actions/source-proposals/{proposalId}/impact`, which needs
`ViewCorporateActions` and `ViewLedgerReports`. Focused coverage:
`CorporateActionImpactPreviewServiceTests` and `CorporateActionImpactPreviewPostgresTests`.

Cross-source backfill reconciliation resolves a complete, bounded exchange-session calendar before
judging provider agreement. Missing leading, interior or trailing sessions block closure even when
every provider omits the same date. Results retain the calendar identity, range and expected sessions;
unknown or partial calendar coverage and older receipts without it remain incomplete. A confirmed
holiday-only window can close with no bars. Focused coverage: `CrossSourceBackfillReconciliationServiceTests`.

Reconnection and automatic gap remediation stamp an opaque repair-operation reference onto their
backfill request. The historical writer binds that purpose and the assessment known at ingestion
to its existing flushed batch receipt. Ordinary backfills do not infer historical repair status.
The live market-event tap captures the same assessment snapshot with the feed-cache update so paper
fills never attach a quality score fetched later during accounting.

Loan reconciliation now consumes eligible nonvoid incoming receipts and their retained allocations
once, by currency and due date. Current durable and synthetic allocation aliases share a matcher;
PRD-115 principal prepayments, prepaid interest and unapplied cash retain their explained dispositions,
and outgoing refunds cannot satisfy projected receipts. Retained unapplied-cash application events
consume their original allocation pools once and match on the application date; refunds reduce those
pools before later applications. Results retain the application and funding evidence without creating
another cash receipt. Multiple applications can settle one unambiguous projected obligation; an
exact combined amount takes precedence over a tolerance-only match. Competing obligations and
arbitrary subsets remain unmatched. Unlinked, insufficient or incompatible funding leaves coverage
unavailable.
Optional amount/day tolerances are pinned
to the retryable command; omitted requests preserve exact matching. Canonical balance comparisons
use the registered loan account roles, an atomic exact-book journal capture and any pinned configured
chart revision, including PIK, prepaid-interest and unapplied-cash balances. Missing role, currency or
book evidence stays unavailable. A changed canonical security reference or incompatible chart history
cannot hide earlier carrying legs: the comparison reports unavailable with its captured journal IDs.
Migration `012_direct_lending_reconciliation_evidence.sql` retains
new request/source evidence across restarts while leaving legacy evidence unknown.

Historical ticker-era retagging preserves `HistoricalBar.PriceBasis`. The daily-close accounting
source requires an explicit Raw basis and records `basis=Raw` in new evidence references; adjusted
or unknown latest observations produce an unavailable mark rather than an older raw substitution.
This guard does not supply the dedicated raw accounting-close capability or expand its provider
coverage. Legacy `IsAdjusted=false` alone cannot qualify an accounting mark.

`SecurityRateRepairService` governs bulk repair of a missing scalar `rateUnit`. Discovery is a
bounded, paged live scan that reports projection gaps and per-record blockers instead of treating
them as zero records. A frozen batch retains the exact security IDs and base versions, source
system/field/schema, rate role, declared unit, effective date and server-hashed Evidence Vault
identity; a matching request ID recovers the same roster instead of reselecting current data, and the
numeric scalar is never changed. Stage, Submit, Approve and Publish are separate versioned commands
under a cross-host command lease, with a resumable per-item outcome. Each item gets its own governed
revision, retained impact receipt and subject-scoped approval workflow whose authority
(`SecurityRateRepairWorkflowAuthority`) is resolved from the retained batch, revision and ledger
scope. Only the original maker stages; the reviewer must differ from maker and submitter; the maker
cannot approve. The service requires PostgreSQL Security Master, revision and ledger stores. See the
[operator procedure](../../docs/operators/security-master-repairs-and-evidence.md).

The picker projects only the frozen request ID, manifest timestamp, source system and roster count.
It takes the newest 200 joined batches in the tenant before matching the manifest company. Missing
or duplicate outcomes for a frozen item fail the read. Opening a batch still resolves current
revision and workflow authority.

Replay, posting and impact comparison share `SecurityCashFlowRowValidation` in Contracts.
Comparison uses only the retained schedules. Posting additionally requires matching lot
history and retains its own accounting checks.

`SecurityMasterImpactPreviewService` retains an immutable, content-addressed impact receipt for a
governed Security Master draft: full previous and proposed terms (built by the shared
`SecurityMasterProposedTermsBuilder` that publication also uses), typed before/after cash-flow
projections where calculable, conservative candidate ledger books for the draft's fund, known
accounting periods and an explicit `LotImpactUnverified` issue. Unavailable evidence stays
unavailable; it is never reported as zero impact. No released-report lineage query is registered
in this increment, so the receipt records report impact as `Unavailable`. Approval binds the
reviewed receipt to the revision once, and approval and publication revalidate canonical terms and
the dependency fingerprint. A stale approved receipt requires a fresh draft and workflow. A receipt
is required under the Institutional governance profile, for a revision that carries repair context,
or whenever the caller supplies one. Finalization then requires PostgreSQL revision, canonical and
cash-flow source stores on one database plus the ledger dependency guard; canonical publication
joins the ambient mutation transaction and derived cache/conflict work runs after commit. Revisions
retain their immutable maker (`DraftedBy`), first submitter and optional repair batch/evidence
context, and a repair revision's reviewer must differ from both maker and submitter.

Security Master validation composes one built-in contribution for each of the 32 asset classes
through `SecurityAssetValidationModules` (`SecurityMaster/Validation/Modules/`). Each class-owned
factory keeps the rules the class had in `AssetClassValidatorRegistry`; the registry keeps shared
schema validation, the shared rule types and its public custom-registry constructor. Composition
refuses a duplicate, missing or mismatched class. `SecurityAssetValidationModuleTests` covers it.

`SecurityMasterMapping.AssetPackCodecs` composes the decode contributions generated from the
Contracts binding rows, with the handwritten CustomAsset profile decode and Bond's existing
diagnostic-order hook. It checks exact catalog coverage before dispatch, so a catalog class
without exactly one decoder fails at type initialization. The mapping keeps its guards, its
write refusal and read fallback for an unrecognized class, and the generated-code check in
`SecurityFlatCodecGenerationTests`. The F# writer and replay behavior are unchanged.

Corporate-action ingest forwards specialized source terms and the provider's original JSON
record into durable source proposals. Exact raw-text digests are checked before recording; source
versions remain idempotent across JSON formatting changes without replacing the first retained
payload. Amendments retain earlier versions. Providers can preserve unknown upstream currency,
and fetch outcomes retain explicit endpoint/type coverage. These observations remain review-only;
source agreement does not accept a canonical event or authorize accounting.

`SecurityMaster/Valuation/AssetPositionMarketValuationService` adapts an owned book's exact dated
instrument-position projection to registered valuation models. It resolves retained-only dated
Security Master terms, validates their economic window, checks position/state identity and all
book/policy/account/currency boundaries, and replays the exact golden-copy receipt for quoted
prices. Stale or mismatched evidence blocks amounts. Supported long holder share/unit conventions
and original-face DCF delegate to existing kernels; any retained current factor is reconciled with
the model amount even when current face is absent. Multiplier/notional and ambiguous signed
conventions require dedicated adapters. DCF dirty values withhold P/L without a compatible
carrying/accrual basis. The comparison is market value less retained carrying amount, separate
from posted ledger, realized, tax-cost or total-return P/L. `KnownAt` is refused because projection
history does not certify historical transaction visibility. Tests: `AssetPositionMarketValuationServiceTests`.

Native intercompany legal rules validate structured declarations without turning them into accrual
or settlement calculations. The shared preview reuses schedule/day-count/calendar kernels for
dates only. The separate pure `IntercompanyAccrualPreviewService` (ADR-028) reuses the same schedule
mapping and day-count kernel to calculate fixed-rate simple loan interest over server-resolved
revisions and principal; it reads no ledger and authorizes no journal. An explicit evidence-bound external-review attestation lets the preparing operator
record external legal review while ordinary independent review remains available; legal lifecycle
revisions retain the same separate audit facts. See
[terms and review boundaries](../../docs/domain/intercompany-agreements.md).

`IntercompanyFeeAccrualPreviewService` is the pure calculator for fixed management fees under rule
`intercompany-fee-v1`: per-period fees prorate by covered days, per-annum fees by the declared day count.
See [governed fixed management fees](../../docs/domain/intercompany-agreements.md#governed-fixed-management-fees).

`IntercompanyAccrualPreviewService` computes floating slices under rule `intercompany-accrual-v2` from
the approved fixing of each period plus the spread, and refuses a window with a missing fixing.
`IntercompanyRateFixingRules` and `IntercompanyRateFixingService` own maker-checker fixing history;
`IntercompanyEntityServiceRegistration` composes its PostgreSQL or file store. See
[floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

`IntercompanyAccrualPreviewService` compounds at each schedule period start on posted accrued interest under
rule `intercompany-accrual-v3`, refusing uncovered earlier days and multi-period windows. See
[periodic compounding](../../docs/domain/intercompany-agreements.md#periodic-compounding).

Structured decimal normalization preserves representable declarations when canonical formatting
uses an exponent. Retrying an externally reviewed lifecycle append repairs an interrupted local
profile projection from the latest retained revision while holding the history read lease.

Shared `ConfigStore` saves retain a host-lifetime activation record containing only field names,
impact classes and timestamps. Symbol changes are `Live`, streaming provider selection/options
require `ReconnectProvider`, and construction-time settings conservatively require `RestartHost`.
The current runtime cannot rebuild providers in process, so pending provider reconnects also expose
`RequiresRestart=true`; clients must not imply that a connection retry applies new provider options.
Later live saves retain outstanding restart/reconnect changes; reverting a field to its host baseline
clears that field's pending state. The journal stores value hashes rather than configuration values.
After a durable save, `ConfigStore` offers changed settings to local runtime appliers attached to
the file. Each managed save, including template publication and verified Alpaca feed changes,
records a distinct revision ID and SHA-256 digest beside the configuration. Only a committed
receipt matching the current file can carry collector evidence for the `DataSources` section.
The collector's file watcher reconciles the latest saved document under the same lease as
configuration writers.
It records the revision, collector instance, application time, and typed setting paths and
outcomes. The journal retains the current revision only and stores no configuration values.
A stopped collector, an externally edited file, or an interrupted receipt yields unknown
application status. Unacknowledged provider paths carry forward until the collector confirms
them. A deferred or failed application leaves the saved file intact.

`ProviderConfigReconciler` can apply failover rule thresholds, backup order among providers with
a live client, the health-check interval and source enable/disable live. Settings the streaming
runtime ignores are reported as `NoRuntimeEffect`. `CrossProviderPolicyApplier` applies
`DataQuality.CrossProvider` tolerances to the local `CrossProviderComparisonService`. The collector
also publishes its coordinator to `StreamingFailoverRegistry.Process` and honours
`Sources[*].Enabled = false` at startup. A single-source collector acknowledges source toggles
as changes to failover eligibility and reports a restart requirement when failover is configured.
`SaveAsync` now also refuses to overwrite a malformed existing authoritative document.
Feature-capability override saves record their setting changes after the document is durably saved.
The effective configuration projection reads declared fields and reports activation impact and
source. It summarizes dictionaries, leaves additional sections out of the response, and masks
credentials and free-form text.

Provider routing rejects disabled connections and policy-gated fallbacks consistently across direct
and scored selection. Catalog metadata placeholders yield to the first concrete capability factory.
Corporate-action ingest and inbox outcomes distinguish complete empty history from unknown, failed
and partial coverage; incomplete histories are withheld from proposal staging.

`SymbolSearchService` ranks distinct listings using FIGI or provider-supplied venue and asset facts.
Unambiguous OpenFIGI matches can enrich listing details. Best-effort autocomplete serves available
matches and caches only completed searches. An explicitly empty response is cacheable where its
provider contract establishes that outcome.

`SymbolSearchService.SearchAuthoritativeAsync` supplies explicit single-provider candidate lookup.
Provider failures propagate to the discovery surface as unavailable, separately from a successful
empty search. It never consumes best-effort autocomplete cache entries; swallowed autocomplete
failures cannot become authoritative candidate evidence. The browser discovery journey currently
uses Alpaca's fixed-income filter and stages identity evidence for review without approving terms.
The authoritative request establishes availability directly, without an unrelated tolerant symbol
health probe. Typed failures preserve missing/rejected credentials, transport, malformed payload,
incomplete response and throttling distinctions. Unsupported strict decoders fail closed.

Runtime credential selection pins the retained tenant, connection, external account and environment.
Reusing a removed connection ID cannot retarget a host binding; historical selections without those
pins require explicit rebinding. Asynchronous runtime application publishes success only while the
exact selection and owner still match, including intervening selection changes back to the same account.
Production selection changes, operator credential edits/removal and bound connection deletion/disable
serialize with runtime application and require `StopAndDrainAsync` authority before mutation. The
default host has no such authority and refuses these changes with a maintenance conflict. A capable
host must stop new dispatches, drain in-flight work and dispose captured-key instances. Refusal
without a drain preserves prior application status; a completed drain or uncertain failure/cancellation
leaves application pending. Connection IDs are normalized before maintenance admission and persistence.
Provider-owned conditional OAuth rotation retains its
scope/generation CAS path so an in-flight refresh can finish while an operator's change drains.

The final production ownership policy also guards every supported configuration writer. Browser,
CLI and desktop setup refuse literal provider credentials before persistence or backup; interactive
setup refuses provider-wide validation and raw credential previews. Legacy documents remain readable
for explicit migration and purge. A secret-free write can proceed after all retained generations are
reviewed and purged, without deleting owned vault credentials or assigning them to another account.

Provider integration mappings read a currency field before its transform runs. A minor unit such as
`GBp` is refused with the critical issue `currency.minor-unit`, so an `uppercase` transform cannot turn
it into `GBP`. This applies to every template, to OpenAPI-derived mappings, and to dry runs and replay.
The exception is `security.currency` in security reference data, which covers no amount: there pence is
kept as `GBX`, and only a minor unit without an accepted code is refused.

Provider integration HTTP transport checks streamed response length against a declared
`Content-Length` after enforcing its byte cap. Truncated bodies fail instead of becoming successful
partial provider evidence. Synthetic transport tests cover connection-time DNS rebinding, redirects,
mixed public/private DNS answers, declared and unknown-length oversize bodies and truncated-body retry.
REST dry runs retain partial HTTP response evidence but refuse mapping or staging for HTTP 206 or
Content-Range responses. Replay checks retained HTTP completeness across the entire source history,
so a later format marker or newer mapping cannot promote a known partial capture.
Reaching the page cap with a continuation cursor also leaves incomplete evidence. Review, identity
preview and selected-row handoff verify complete retained source capture, exact manifests, conserved
accepted and quarantined populations, and the full cursor-page chain, including empty terminal pages.
Selected rows still require their own validation and review. Complete source capture may retain
quarantined rows outside that selection; whole-run activation still requires every row to validate.
Missing or unfinished source evidence remains reviewable and blocks promotion; replay refuses partial
captures before publishing a new run.

Loan portfolio reads include server-decimal maturity buckets by contractual quarter and currency;
these summarize current principal and do not project repayments. Corporate-action calendar reads
use the scoped retained date population before pagination and bind cursors to the range revision.
Deadline capture and CSV import reuse the append-only case evidence lifecycle, source precision,
predecessor validation, frozen-case checks and durable command replay without changing economics.

`BondHoldingImportService` bridges tenant-scoped raw/mapped integration evidence and retained
reconciliation handoffs into the account statement authority. It rejects omitted unreviewed rows,
unresolved identities, mismatched dates/currencies and cost-derived marks. The versioned fixed-income
workflow template adds explicit terms and nested bond holdings without changing retained v1 manifests.
Full-snapshot admission verifies completed source counts, quarantine and failed-page evidence.
Unknown account attribution and unreviewed accepted rows block; an other-account exclusion requires
exact authenticated identity. A rejected-row replay does not supply a complete corrected statement.
See [bond import and account workflows](../../docs/operators/bond-workflows.md).

`StatementHoldingPromotionService` turns one complete, reviewed statement import into custodian position
lines and one balance snapshot. Both identities derive from the import, so a retry finishes an
interrupted accept. It changes no lot, journal or period. `StatementHoldingValuation` checks options by contract
size and bonds as a percentage of face, and keeps accrued interest apart from the value.

`StatementTieOutService` compares an account with its accepted statement for a declared date, using a balance recorded
separately for that date. Reviewing records nothing; recording keeps each difference as an open break.

Corporate-action inbox projections read actual election cutoffs only from the retained, versioned `electionCalendar` companion. Staged proposals and durable cases preserve source offsets and evidence; absent or malformed companions remain unavailable and never inherit operational SLA or ex-date deadlines.

Intercompany accounting profiles link to the canonical legal registry through exact approved
GUID/version/payload-hash pins. Legal terms and independent legal approval remain in that registry;
profiles own operational templates, party-book/account mappings and bounded validity only. Native
legal line dimensions and accounting-profile dimensions remain separate through storage, review,
source evidence and both workstations. See [the implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

`IntercompanyEntityServiceRegistration` composes shared agreement/lifecycle, account-binding,
legacy-attribution and FX authority for CLI and workstation hosts. PostgreSQL registration supplies
book-control, atomic proposal and consolidation commit boundaries; local file counterparts preserve
scope and explicit unavailable capabilities. Generic posting delegates validated consolidation to
its specialized authority instead of reacquiring the same fences. See
[the staged implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

`IntercompanyEntityServiceRegistration` also composes the advisory `IntercompanyBalanceConfirmationService` over a
PostgreSQL store (ledger migration `073`) when a ledger database is configured, otherwise an atomic
file store. See [reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

`IntercompanyEntityServiceRegistration` also composes the accrual-schedule store: PostgreSQL (ledger
migration `074`) with a ledger database, otherwise an atomic file store. See [opt-in accrual schedules](../../docs/domain/intercompany-agreements.md#opt-in-accrual-schedules).

`DirectLendingJournalLines.ForEvent` owns the loan journal templates consumed by both
`LoanAccountingProjector` and `DirectLendingOutboxDispatcher`. Their trading cash and loan-specific
account roles resolve through the shared `IChartOfAccounts` registry while preserving historical
account names, instrument symbols and loan account scope. The outbox produces the same economic
lines as authoritative posting, including reversal, principal receipt, amortization and restructuring.
Unknown roles, unbalanced projections, missing required amounts and negative source amounts fail
before posting or draft creation, and the error names the journal entry, loan and source event.
`LoanAccountingProjector` also refuses a loan whose currency differs from its linked security
(`SecurityCurrencyMismatch`); `LoanSecurityDriftReader` lists such loans without changing either record. A new
loan event type must be mapped to accounts or listed as non-accounting in `ForEvent`; any other type is
refused instead of being recorded without a journal. Public compatibility line helpers use registry definitions without
inventing a posting scope; zero-line filtering cannot discard a malformed monetary component.

Loan discount and premium follow the lender's side. A `loan.drawdown-booked` event carrying
`discountAmount` or `premiumAmount` debits `LoanPrincipal` at par, credits `Cash` for par less discount
plus premium, and puts the difference in `LoanDiscount` (credit) or `UnamortizedLoanPremium` (debit).
Amortization debits `LoanDiscount` against `DiscountAccretionIncome` and credits `UnamortizedLoanPremium`
against `PremiumAmortizationExpense`, so both run down to zero. No command writes those drawdown members
yet; see the [discount and premium blueprint](../../docs/engineering/blueprints/direct-lending-discount-premium-accounting.md).
`LoanAccountingProjector` derives journal and line ids from the loan, event type and source event id, so
replaying an event reproduces the same journal. Proof: `DirectLendingLedgerProperties`.

Loan restructuring uses shared haircut validation against outstanding principal in both the in-memory
and PostgreSQL command paths. Null means zero; a negative amount or one above outstanding principal
is rejected before terms, state or history changes. The admitted amount reduces principal and
drawdown lots using the existing earliest-drawdown policy and supplies the restructuring journal.
The event retains `appliedPrincipalHaircut`, matching journal amount aliases, and the exact new
terms version and servicing revision. `DirectLendingEventRebuilder` restores these facts, including
their recorded timestamps, and rejects inconsistent amounts or projection evidence. Older events
without embedded revisions use their retained event timestamp. Identical command retries reuse
the committed restructuring, including after a full haircut; altered requests under the same
command ID conflict. Restructuring outbox messages use the retained event ID in their duplicate
key so earlier loan events cannot suppress their publication. Rebuilding state leaves retained
events and posted journals unchanged.

Backfill diagnostics render date ranges invariantly and encode line breaks in untrusted log fields.
Provider requests and coverage checkpoints retain the original symbol identities.

Intraday historical-backfill coverage and resume checkpoints follow the date of the bar's start
in its session timezone. The current US-equity providers default to `America/New_York`; callers
for other markets can pass `intradaySessionTimeZone` explicitly. A bar ending after UTC midnight
does not mark the following US trading session as covered. Daily bars retain their declared
`SessionDate`.

The W14 cash-dividend lane is a separate preparer-attestation path, not an exception inside
ordinary approval. `CorporateActionCaseAccountingService.CashDividend.cs` composes the retained
case, exact accounting projection, complete-book entitlement authority and native declaration /
budget store. It binds the confirmation to the server's entitlement digest and uses the
`PreparerAttested` case state. Posting requires the producer-owned native lease and the dedicated
spine posting authority; no ordinary `ApprovalId` or `Approved` lifecycle evidence is manufactured.
The bounded treatment recognizes a regular mandatory USD dividend on its source ex-date with
dividend receivable and income, capped at USD 10,000 gross for the complete related event and
USD 100,000 for the book's source-ex-date calendar month. A book declaration and explicit domain
grants remain separate, and the runtime feature defaults off. Historical command replay does not
depend on current write grants; new writes still require them. Ordinary maker-checker behavior
is unchanged.

`CorporateActionCashDividendEligibilityResolver` derives materiality from every retained long-held
unit lot in the selected book, including other financial accounts. It compares pre-ex and record-date
quantities, requires current accepted source terms and reviewed source evidence, and composes the
existing promoted native rule with active chart accounts. The explicit declaration binds those
existing accounts to dividend receivable and income; names are not inferred from account paths.
An explicit record date strictly before the server's current UTC date bounds the completed
unchanged-holdings window. A unique active canonical ticker must match the retained candidate,
all holdings and any explicit chart mappings. Complete retained case
facts must contain no options, elections, custom methodology or unclassified typed metadata.
Every held account also requires current retained external reconciliation support. Missing canonical
inventory, source, reconciliation, scope or rule authority excludes the case. Its immutable snapshot
retains exact source, holdings, reconciliation and rule evidence and stays stable when only the
preparer-attestation lifecycle stage is appended.

Security asset-profile approval and rollback reject reserved W14 preparer-attestation references
before changing profile state. Existing actor-separation and governed version checks still apply;
other opaque reference strings retain their existing validation limits.

Subscription application trims symbol names and keeps the first declaration when names repeat
case-insensitively. Duplicate declarations are logged; providers receive the trimmed symbol and
hot reloads preserve the existing subscription instead of failing on a duplicate dictionary key.

`IntercompanyAgreementService` owns tenant-scoped proposals, independent approval, exact-command
receipts and effective-date selection over the durable agreement store. Retrospective amendments
preserve posted versions; semantic bases follow effective chronology rather than approval order.
`PostgresIntercompanyAgreementPostingAuthority` validates pinned references under a structure-store
lease retained through ledger commit. See [intercompany agreements](../../docs/domain/intercompany-agreements.md).
Main composition supplies that authority through a deferred factory, and journal validation and
transactional writer interfaces resolve to the same durable ledger singleton.
`IntercompanyAgreementRules` uses the shared optional-text normalizer and SHA-256 helper while
preserving trimmed optional terms, meaningful internal whitespace and lowercase canonical JSON
fingerprints for retained commands and reviews.

Provider holding normalization identifies bond-style records through the catalog coupon-structure
capability, while preserving the legacy FixedIncome wire designation. Fixed-income term validation
uses the shared versioned term keys for call schedules and schedule conventions.

Observed bond fixings are retained as append-only receipts under `bonds/observed-fixings`, outside
the bond term codec and forward-curve store. Exact reset dates, source units and raw observations,
security/version, reviewer and justification remain bound to a content hash. Retrieval-only retries
return the original receipt. Calculations use explicit receipt IDs; retention never changes a prior
unpinned calculation or selects a changing latest fixing.

Fixed-income holding imports require explicit original face, current factor, per-100 quotation,
clean/dirty price and market-value bases, and total accrued interest with matching currencies.
The mapped record retains exact-string `bondValueReconciliation` evidence (provider value,
normalized consideration, signed variance and calculation inputs). Template v2 requires reviewed
currency and explicit coupon units, frequency, day count, calendar, settlement, call schedules and
factor history; its sample-payment preview uses shared schedule and bond kernels before staging.
Configured holiday calendars are resolved by the host rather than inferred.

Provider capability matrices separate terms, evaluated prices, executable quotes, trades, curves,
fixings, factors and lifecycle notices. A configured connection or general certification never
establishes task entitlement, freshness or verification: missing instrument evidence remains unknown.
IBKR bond support no longer implies unsupported bond streaming in the detailed adapter profiles.

`PortfolioImportRunService` retains the complete broker snapshot and its content hash before
subscription changes. Explicit account selection, strict quantities, IB position pagination and
cash summary retrieval prevent an incomplete population from becoming opening books. Run IDs bind
the tenant/company, financial account, book, period, source account and command; partial runs resume
the retained symbol plan, deterministic watchlist and opening-draft receipt after restart. The new
`/api/portfolio/import-runs` route requires an authenticated human operator and retained account
ownership. Opening intake supports same-currency, unit-priced equities with observed cash and cost
basis; unsupported price conventions, missing evidence and mismatched direction fail closed.
Drafts await the existing submit/approve/post lifecycle; import success never means posted books.
Canonical acquisition lots require their separate reviewed acquisition/backfill evidence.

`LoanAccountingProjector` retains explicit transaction and functional currency amounts on every
new lending line (the loan's contractual currency at rate one), preserving them through Security
Master and dimension enrichment. A different ledger-book functional currency requires a supported
FX treatment; the durable book guard refuses an unexplained currency mismatch. The source-history
completeness reader uses `HasAccountingImpact`, which shares the posting kernel so zero-value and
non-accounting events do not create false missing-journal breaks. Malformed and negative source
amounts raise validation errors rather than disappearing from the accounting population.

Cash-flow context v5 persists schedule row version 2 with piecewise interest-principal evidence.
Frozen row-0 and row-1 serializers preserve context v1–v3 and v4 receipt hashes and arithmetic.
Unsupported model/row combinations refuse replay. Fixed-rate pool accrual reconciles dated source
factors with typed daily lot history and earns interest through a paydown date before reducing face.
Consecutive windows subtract cumulative owned coupon targets, including earlier holdings in the
same coupon. Acquisition quotes retain their explicit par basis; cost-basis relief instead uses
monetary cost per recorded quantity. Non-face amortization lots are refused, and face-unit deltas
retain decimal precision until monetary relief. Blocked empty schedules report their blocker.
The unused whole-coupon posting helper and direct corporate-action poster have been retired;
historical corporate-action characterizations live only in test fixtures.

The governed Security Master field-edit lifecycle accepts `assetSpecificTerms.rateUnit` on scalar-rate
classes without schedule anchors. Publishing the approved edit promotes only its declaration,
preserves the stored rate amount, emits `rateConvention` economics, and feeds the same normalized
unit to cash-flow, preview, obligation and accounting readers. The explicit replacement stamps the
new contract version; unrelated amendments cannot activate a stray old unit key. Direct and system
ingest amendments cannot change this field, even where other direct edits are permitted.

`DeadLetterSink` and `DroppedEventAuditTrail` append each record in place instead of rewriting the whole file, and records that queue behind a write share the next one. One background writer does the appends and completes each caller as soon as its own record is on disk, so a caller never waits for a later batch. At most 10,000 records wait for the disk at once, so sustained backpressure cannot pile up pending audit writes; drops over that cap are still counted and are reported as `AuditRecordsNotWritten`. A dead-letter write that fails keeps its record in memory and is retried by a later record (after a one-second back-off), by `FlushAsync`, and on disposal; `TotalPersisted`, `PendingRetryCount` and `TotalLost` report the outcome.

`PersistentDedupLedger` compacts its own file once it holds twice the lines the last rewrite kept (never below 100,000 lines), so the file no longer grows for the life of the deployment. Only an instance that loaded the whole file compacts. The rewrite runs in the background and copies the lines whose identity and time the ledger still holds; commits wait for it only while the last appended lines are copied and the file is renamed. In memory an identity is 128 bits of its key's SHA-256, so the readable key exists only in the file, whose format is unchanged.

Historical backfill enforces its adaptive concurrency: after a provider rate limit, workers beyond the reduced limit wait for a slot instead of continuing at the original parallelism.

Backfill resume depends on verified date coverage: `HistoricalBackfillService` skips only dates recorded as written by the same provider and feed, fetches every uncovered part of the requested range (before, inside and after that coverage), and ignores date-only checkpoints when deciding what to skip. Corporate-action ingest calls `FetchWithOutcomeAsync` and records an unavailable or incomplete provider fetch in its `Errors` instead of treating it as no actions; staged observations keep the provider's release status (`ReviewOnly` for Alpaca).

Backfill resume checkpoints are written only after the final pipeline flush succeeds, and a flush failure fails the run, so a crash or flush error can no longer skip dates on resume that never reached disk. `PersistentDedupLedger` rolls its cache entry back when the ledger write fails or is cancelled (a retry is no longer dropped as a duplicate) and fsyncs compacted ledgers before the rename. Scheduled catch-up skips an empty window instead of queueing From > To.

`PersistentDedupLedger.CommitDurableAsync` fsyncs committed (version-2) lines before publishing
them, and syncs the ledger directory on first commit and after each compaction rename, because WAL
recovery trusts those lines to suppress replay. A failed fsync or directory sync fails the commit
and leaves the claims pending, so the caller retries instead of publishing unconfirmed entries.
`BackfillScheduleManager.DeleteScheduleAsync` acknowledges a deletion only once the tombstone rename
is synced; on a sync failure it renames the schedule back and rethrows, so a retry starts clean.
Pipeline durability state is split per `PipelineWorkload`: `CompositionOptions.PipelineWorkload` (`Collector` by default, `Backfill` for
`CompositionOptions.BackfillOnly`) selects `_wal/{collector|backfill}` and
`_dedup/{collector|backfill}` through `PipelineDurabilityPaths`, so a collector and a backfill can
share a data root while a second instance of the same workload is refused by the WAL owner lock.
The collector adopts segments and the ledger left in the legacy shared `_wal/` and `_dedup/`
locations. `--wal-repair` visits every workload directory (`--workload` selects one) and refuses a
directory a running process owns.

A repair keeps the original of every segment it rewrites under that WAL directory's
`quarantine/` folder and lists the copies in its output and `--output` report. Interrupted final
writes are reported separately from corruption, so the command exits with the data-corruption
code only when corrupt records were found.

Backfill runs publish into an `EventPipeline` with `BoundedChannelFullMode.Wait`, so a
provider that outpaces the JSONL sink is back-pressured instead of silently evicting queued bars.

Storage composition registers the PostgreSQL private-capital authority alongside the ledger store.
Its banking schema follows `BankingStartup.SchemaVariable`; funding requires retained banking rows
in the same database as the ledger for atomic source validation. Business workflows remain owned
by Financial Operations and shared workstation services, rather than this composition layer.
With a ledger connection string, storage composition also selects `PostgresOnboardingWorkspaceStore`
for onboarding and shadow-mode workspaces, and `PostgresRecurringJournalStore` for recurring journal
definitions and occurrence claims, replacing the workstation's file fallbacks.

Bond cash-flow context `bond-cash-flow-context-v5` introduced fixed-rate interest-principal segments alongside existing declared/floating evidence. Replay dispatches v1–v4 through their original row contracts and arithmetic. Declared observed rates must match the exact supported period reset; an explicit missing or empty fixing schedule cannot revive an older observation. A scalar current rate requires its reset date and source. Future resets use retained forward inputs; other instrument families keep their existing fixing behavior.

A rate scenario moves only coupons that are not yet known. On every floating leg,
a period that has already reset keeps its recorded fixing (or the retained current
fixing) and takes no shift. New floating scenarios use `bond-cash-flow-context-v9`,
which also splits periods at notional changes. Version 7 retains its original schedule
and held fixings. Versions 1 through 6 replay the shifts they originally applied.

Current unsigned Security Master cash-flow readers return `NegativeInterestUnsupported` with no
schedule when effective interest is negative, after contractual caps and floors. Ledger gates reject
an entire signed-interest schedule before any period posts. Calculation-only signed-interest
previews keep their existing signed model; explicit v1/v2 receipt replay retains its original arithmetic.

Hand-written asset-class validators (the per-class modules under `SecurityMaster/Validation/Modules/`) must agree with the declared
sign and fraction range of each rate field in `SecurityRateFieldUnits`;
`SecurityRateFieldUnitsValidatorParityTests` enforces this for Error-severity rules. A negative Bond
`spreadBps` therefore validates, as the unit table declares. Negative Deposit, Repo and CashSweep
rates are legal and raise only a Warning (`SM_*_NEGATIVE`), and a StructuredNote principal
protection above 1 raises only `SM_STRUCTURED_NOTE_PROTECTION_ABOVE_FULL` (owner decisions of
2026-11-29).
DirectLoan and Swap also carry Warning-level economic consistency rules (spread without an index,
principal and notional schedule order, swap-leg index, fixed rate, day count and payment frequency);
they surface issues for review without blocking a write. `SM_CURRENCY_NOT_ISO4217` is a Warning
for currency codes that are not ISO 4217 (record currency, schema-declared pair, settlement and NAV
currencies, swap-leg currencies; crypto pair tickers are skipped). The asset-position market-value
service blocks Balance-quoted classes (Deposit, Repo) with `BalanceValuationUnavailable` instead of
pricing them as a percent of par.

## Configured direct-lending accounting

Loan journal lines retain their transaction and functional currency through symbol and dimension
projection. The configured integration slice is opt-in through
`MERIDIAN_DIRECT_LENDING_LEDGER_BOOK_ID`, `MERIDIAN_DIRECT_LENDING_LEDGER_CHART_MAPPING_REVISION`,
and `MERIDIAN_DIRECT_LENDING_LEDGER_ACCOUNT_PATHS` (a JSON object mapping economic roles such as
`LoanPrincipal`, `Cash`, `AccruedInterestReceivable`, and `InterestIncome` to chart paths).
All three settings are required together. The selected book must be USD, have retained tenant
ownership, and contain the posting period. Every emitted role must resolve to one active chart
account of the expected type at the pinned revision. The supported cash account name starts with
`Cash`, matching the existing statement cash classification. Missing mappings, foreign ownership,
unsupported currency, and changed configuration block the loan transaction instead of publishing a
partial state/event/journal. Existing unconfigured deployments retain their period-selection contract;
this does not enable background lending workers or live-account access.

Statement reconciliation's retained population provider resolves owner-scoped position snapshots
from the authorized accounting book and retained tenancy. A missing owner partition stays missing;
it cannot fall back to the legacy unowned run partition. The command and workstation composition
paths supply the same ledger/tenancy authority to this reader.

`ContractualCashFlowPreviewService` resolves retained Security Master/direct-lending facts and pinned curves for the shared calculation engine. Swap leg conventions are decoded only at or above their declared terms version, preserving inert residue on earlier rows. Currency and convention lookup follow the shared resolver's source and alias ordering; malformed leg rows block calculation before raw and typed rows are paired. Invalid retained economic schedules produce a structured `ContractInputsUnavailable` blocker before calculation or run persistence; unrelated storage and runtime failures still propagate. `FileContractualCashFlowRunStore` publishes write-once, verifiable replay packets under the data root; replay uses the packet's normalized contract without rerunning current source mapping. Missing historical balance/notice evidence and assigned provider schedules block rather than falling back. See [contractual projection](../../docs/domain/contractual-cash-flow-projection.md).

`FinancialArrangementWorkbenchService.ExportEvidenceAsync` uses the same arrangement preview and
curve-resolution rules before returning a complete user-held calculation packet. `ReplayEvidence`
uses only retained dependencies and never contacts the installed curve store or calendar registry.
Cancellation is checked before resolution/calculation and after replay. The shared service creates
no security, loan, server draft, cash movement or journal. Complete fees remain in the arrangement
packet rather than being lost in an engine-only override. See
[financial arrangements](../../docs/domain/financial-arrangement-builder.md); HTTP/file/restart and
comparison coverage lives in `FinancialArrangementEvidenceEndpointTests`.

New Security calculation runs may carry a server-stamped W14 draft-check context when the separate
default-off draft feature is enabled. The store preserves that tenant/company/preparer/origin binding
and refuses a retry that would reassign it. Older packets omit the nullable context and remain
ineligible for preparer draft checks; no ledger, approval or posting authority is added.

`ProviderRuntimeCredentialService` owns explicit host defaults and ownership-checked migration
commands. Host composition supplies the current `ConfigStore` to `StoredProviderCredentialResolver`;
it revalidates one retained tenant/connection/account/environment under the configuration lease before
reading the scoped vault. Owned, ambiguous or dangling selections never fall back.
`ProviderCredentialOwnershipPolicy` requires explicit ownership in production and packaged/customer
workstation compositions, including posture declarations added after feature registration. Entirely
legacy families retain their prior policy only in unflagged development compositions. The generic background
OAuth helper also refuses activation without an explicit owned scope in these protected compositions;
its unassigned token vault is not a separate execution fallback. Host selection requires provider reconstruction; credential editing
does not hot-activate a running collector. See [credential operations](../../docs/operators/provider-credentials.md#explicit-connection-ownership-and-host-selection).
Legacy setup refuses a retained runtime binding even when its connection or ownership marker is
missing. `LegacyProviderRuntimeCredentialStore` guards runtimes that do not yet carry trusted
tenant/connection identity: every vault read and mutation requires readable configuration and an
entirely legacy provider family under the configuration lease. Production and distributed workstations
refuse these unowned execution paths even before a family has retained an owner. Owned families remain unavailable to
these runtimes until tenant-aware selection is implemented; the guard does not choose another owner.
The shared legacy-runtime DI key makes IB Flex remote retrieval opt in to this guard;
hosts without an authoritative configuration or credential-store service retain file import only.

`SecurityMasterOperationalReadinessService` consumes the asset-pack registry for all class-specific
readiness metadata. It publishes every catalog class and keeps catalog-derived fallback profiles
under review even when retained evidence is ready. Requests and scoped evidence share canonical
alias resolution, so securitized evidence cannot satisfy Bond or CustomAsset requirements.
Profile-based reclassification also reads registry mappings and refuses contradictory classification
metadata in both the envelope and nested profile fields.

The [instrument readiness check](../../docs/domain/security.md#bond-workflow-readiness) evaluates
an active fixed or floating rate bond on demand. It separates contractual income projection
from quoted valuation and returns a decision for each workflow using the same governing terms
and knowledge cutoff. The check uses the non-retaining projection path and the quoted model's
selection evaluator. It cannot issue a price or cash-flow receipt, authorize a posting or
turn a class coverage result into approval to use an instrument.

Security Master schema validation and canonical mapping consume the shared typed economic-schedule
parser. Invalid selected rows produce the same source-path diagnostics as cash-flow resolution and
PostgreSQL projections. Mapping preserves the original valid row order and carries selected common-term
schedules through create, read and amendment, including common-only schedule changes. Retained economic
replay keeps the original common and asset documents. See
[dated economic schedule validation](../../docs/domain/security.md#dated-economic-schedule-validation).

Production projections use `Meridian.Contracts.SecurityMaster.ScheduleSpecFactory`: that versioned
record reader follows the descriptor, requires monthly-or-longer coupon cadences or AtMaturity, and
resolves only the declaring block's calendars; it never substitutes a common or holiday calendar. The
former Application-side prototype factory (with a common-calendar fallback) was removed. See the
[contractual schedule rollout](../../docs/domain/contractual-schedule.md#future-expansion-notes)
for the declared engine and remaining 5b work.
Cash-flow service composition no longer accepts the retired whole-coupon bridge. Its remaining
constructors support calendar, policy and calculation-receipt composition.
The retired path is `StructuredCashFlowLedgerBridge` and the service's `BuildLedgerPostingsAsync`
facade. The separate `SecurityMasterAmortizationLedgerBridge` remains: the recurring Bond accrual
calculation uses it on a scratch ledger to prepare a governed draft, retaining ordinary approval
and posting controls rather than directly booking a projected schedule.

Freshness monitoring begins with live ingress or collector subscription attempts, not configured symbols in an idle workstation. An unused UI monitor does not publish empty snapshots over an active collector's process-wide metrics. Internal reconciliation retains observed `tradeFill.price` only for the single-currency share movement, never a commission leg or a price inferred from fee-inclusive net cash.


`StoredProviderCredentialResolver` marks retained records as authoritative and carries their
credential environment into provider construction. Missing scoped records retain the authorized
scope's environment and cannot select global, module, configuration or environment credentials.

Governance cash forecasts share retained bank statement revision and source-sequence authority with
account reconciliation. Corrected full statements contribute cash flows once; current balances remain
nullable when evidence is unavailable. Relevant competing statement batches raise
`BankStatementEvidenceUnavailableException`, surfaced as HTTP 409 by the cash-flow endpoint. Future
headers and statement evidence outside the requested value-date/currency window cannot block its flows.
For assigned securities, a coupon forecast takes its amount from the assignment's income estimate,
and a maturity forecast takes its amount from the assigned principal. The account's accrued interest
and pending settlement each contribute one account-level balance estimate when present and nonzero.
Assigning additional securities cannot multiply these balances into instrument payments.

`SecurityMasterPricingService.ClosePrices` builds independently reviewed immutable close-price
sets through the existing hierarchy and retained selection receipts. Exact account/book/UTC
valuation date, quote units, source observations, override support and blocker assessments are
frozen before review. Approval binds an independent reviewer and rationale to that snapshot;
later quotes cannot change it. Corrections append linked versions with unchanged security coverage.
Missing Security Master composition fails closed. Proof is in `SecurityMasterClosePriceServiceTests`
and `PostgresSecurityMasterClosePriceTests`; this extends `W10-MARK-001` without claiming its
live operator acceptance or adding dealer RFQ.
Unrepresentable comparison percentages preserve exact raw prices; close-price snapshots retain
an explicit dispersion blocker rather than losing the exception evidence.
Exact account/book/date history returns retained price versions and approvals after restart.
Concurrent identical approval retries return the canonical retained decision; conflicting reviews
remain immutable-write conflicts.
An explicit creation `RequestId` becomes the immutable snapshot identity. Retrying that same
normalized command after a lost response or restart returns its retained observations and review
before reading live prices. Changed commands conflict; concurrent identical captures converge on
the committed snapshot. Callers without an identity retain the existing new-command behavior.

Security Master resolver, query and live-position adjustment contracts belong to
`Meridian.Contracts.SecurityMaster`; Application owns their implementations and deprecated
compatibility bridges. Its former interface/result type identities are forwarded to Contracts,
which retains their legacy namespaces for compiled consumers. Storage composition exposes one aggregate query through the narrow identity,
trading-parameter and corporate-action interfaces and preserves host-supplied registrations.
Hosts composing these services directly can call `AddSecurityMasterContractAdapters()` after
registering their query service to expose its narrow query contracts.
Aliases retain the last unkeyed host registration's singleton, scoped or transient lifetime; scoped
host services are never captured by a singleton alias.
The retained-basis adjuster overload avoids rebuilding basis from rounded unit quotes;
a null `AdjustedTotalCostBasis` identifies a legacy result and remains absent from serialized output.

Security Master governed edits now validate and stage the overlay and draft in one PostgreSQL
transaction guarded by a durable per-security generation. Competing instances receive a conflict
and must reload before retrying; they cannot combine independently valid edits against a stale
overlay. Approval scans, generic-patch guards, submission, discard and final publish transitions
use the same mutation boundary. Overlay and revision stores must use the same database and schema.
Optional discard provenance and approval convergence use recoverable savepoints; a SQL error in
those steps cannot silently undo the revision rejection and overlay withdrawal.
See [the concurrency and rollout contract](../../docs/domain/security.md#governed-edit-concurrency).

PostgreSQL ledger composition resolves consolidation posting authority through a deferred factory.
The workstation supplies the authoritative ownership and policy provider, avoiding a dependency
cycle with the ledger reader; missing providers block consolidation posting.

Composition accepts host-owned runtime settings through `CompositionOptions.Configuration`.
An explicit configuration is authoritative for storage, governance and deployment posture, including
missing values, without writing environment defaults; omitted configuration preserves process-startup
resolution. Unified database URLs are resolved locally for explicit configurations.

Ledger composition registers the read-only `CanonicalLotAmortizationService` alongside existing governed candidate services. Its registration preserves workstation startup when amortization stores are absent; preview requires the authoritative ledger, Security Master, and book-position stores and rejects missing authority before any read. Amortization posting remains on the shared Asset Accounting Event Spine approval and atomic ledger path.
`CanonicalLotCorporateActionService` uses the same deferred authoritative stores to prepare the
single retained successor instruction and draft it through the event spine. Preview preserves
the chart path separately from the durable ledger account; posting requires independent approval.
The event spine also receives the complete Security Master store. Successor preparation and
drafting compare reviewed source/target projection hashes; an absent store blocks that path
without preventing other event-spine services from being composed.


PostgreSQL composition registers the canonical-symbol seeder and its security-ID lookup as one
singleton. Failed post-write reseeds retry with bounded backoff and coalesced requests until success
or service cancellation. Production reseeding reads durable membership without populating a lazy cache,
so reconnects can discover missed creations and incomplete cache warmup cannot withdraw valid names.
Startup seeds even when cache preloading and notifications
are disabled, and failed startup or periodic reseeds retry. Create, amend and deactivation install
their committed projection and request reseeding before optional snapshot work; request cancellation
after the projection commit cannot skip that coherence step. A later snapshot failure can still
fail the request after commit, so callers must reread durable state before retrying.
Post-write cache updates and identifier-conflict scans use effective durable state, because another
instance may already have persisted a newer projection. A failed cache readback retries; the prepared
older candidate is never installed as a fallback. Rebuilds likewise reread after version-guarded
batch persistence instead of publishing their prepared candidates.
The hosted lifecycle also reseeds at the next identifier validity boundary, including with lazy
cache loading, notifications disabled and no periodic projection refresh. A successful write seed
can move that deadline earlier. Canonical selection uses the sole primary identifier valid at the
seed timestamp, rather than the denormalized primary text. Zero or multiple eligible primaries
withdraw the Security Master canonical claim while retaining independently valid aliases, standard
identifiers and provider mappings. A hidden internal carrier preserves their SecurityId enrichment
without reserving an expired or future primary name. Primary boundaries remain scheduled during
gaps, including future-only startup. Minimal composition omits the seeder when symbol management and
an explicit canonical registry are both absent; full symbol management shares one seeder/lookup.
Hosts implementing only the base registry retain merge-only behavior and do not receive hidden
carrier definitions; withdrawal requires the source-aware reconciliation writer used in production.
Equity replay without retained flat terms refuses economic-only reconstruction: the old economic
family cannot distinguish common, preferred and convertible preferred shares reliably.

Security Master replay reads each stored event through `SecurityMasterMapping.FromEventEnvelope`,
which refuses payload types or versions newer than this build understands. Amend and deactivate
carry the stored economic terms that a flat rebuild cannot express (`retainedEconomicTerms`), so a
newer-to-older terms conversion keeps the data rather than silently dropping it.

A Security Master create or term amendment that a write guard, the Write-mode mapping or the F#
validator refuses, whether for the terms it submits or for the state of the stored record (a
round-trip or ahead-of-write guard it trips, or `security_inactive`), raises
`SecurityMasterWriteRefusedException`, an `InvalidOperationException` subtype whose message is
written for the caller (deactivation shares the guards and raises it too). Request errors raised as
`ArgumentException`, such as a term block of the wrong JSON kind or an unsupported identifier kind,
are not this type. A stored row this node cannot decode (amend and deactivate decode it before every
write guard except the unrecognized-class check), a missing security, an F# rejection
carrying `version_conflict`, `missing_state` or `security_id_mismatch` (even beside request errors)
and a store failure are not refusals and keep their existing exception types.

`SecurityMasterStructuredCreditReclassificationService` builds the ADR-022 reclassification report:
it maps every active record through the read-tolerant mapper, asks the F# domain for a
StructuredCredit proposal, and returns ready proposals (the exact stamped terms document the write
path would persist) ahead of blocked ones (the terms carried over plus the blockers). Records whose
stored terms cannot be mapped are counted as unreadable and logged, never guessed. The service
writes nothing; applying a proposal is a governed amendment.

`SecurityMasterClassificationDriftReportService` lists active securities whose latest retained
event recorded an asset class or family that the current F# `AssetClassRegistry` taxonomy now derives
differently, grouped by class and stored labels (`POST /api/security-master/classification-drift/report`,
`AdminMaintenance`). Classification is derived on read, so current projections already carry the
current labels; retained events are append-only and keep theirs. The report is the evidence of a
taxonomy revision and writes nothing. `SecurityClassificationTaxonomy` holds the comparison; the
workstation change history also uses it to label such a change "Taxonomy revision" rather than
"Classification".

`SecurityMasterProfilePromotionService` builds the CustomAsset promotion report for one
reclassifying profile. For each active `CustomAsset` pinned to it, it runs the main checks an
envelope amendment runs under the target class: the classification-metadata check, the target
decode, the target kind's invariants, asset-pack admission and, when a profile catalog is
registered, the profile catalog validation. It is not full write-path parity (it uses the
read-tolerant decode and skips the round-trip guards), so a Ready record can still be refused when
amended. It writes nothing. On the write path, a write without a terms patch (a common-terms-only
amendment, or a deactivation) keeps a stored `CustomAsset` class. Any write that carries the pinned
envelope promotes the record, including an approved workbench field edit and a term-block patch.

Security Master event replay that lacks retained flat terms flattens the economic-terms document onto
the record's asset class, so carried values land at that class's declared keys. The Postgres
composition registers `SecurityMasterProjectionChangeListener` (disable with
`MERIDIAN_SECURITY_MASTER_PROJECTION_NOTIFICATIONS=false`) to keep the projection cache coherent
across nodes; it re-synchronises on first subscription and after every reconnect. Failed durable
refreshes schedule a monotonic 30-second retry that incoming notifications cannot postpone; with
pre-warm disabled the retry rereads the failed securities directly, so a remote creation the lazy
cache never held is not lost. A local alias write whose post-commit cache reread fails retries that
reread in the background with backoff, since the node ignores its own notification. Canonical
reseeds are serialized and reconcile Security-Master-owned aliases and non-override provider mappings
for authoritative security IDs, including the ISIN/CUSIP/FIGI/SEDOL identifiers Security Master supplies;
operator/provider authority outside that ownership remains intact.
Historical identifier reads use `GetRecordedByIdentifierAsOfAsync`: the recorded cutoff
filters stored event and alias-revision timestamps, and the separate effective cutoff selects
identifier validity. Those timestamps can precede lock acquisition and commit; they do not establish
what was committed or visible at the cutoff. A transaction that becomes visible later can change
the result for the same cutoffs. This API supplies timestamp eligibility, without a retained
evaluation receipt or a historical transaction snapshot. Missing or ambiguous retained identity
returns no match. The compatibility identifier API
can use later alias corrections and stable-identity fallbacks. Alias baselines imported by migration
038 carry a migration availability timestamp; earlier alias history is unknown. That timestamp
also supplies an eligibility boundary rather than commit-visibility evidence.
Primary-host storage composition supplies deferred Security Master and book-position resolvers to
the PostgreSQL journal store. Deferred resolution preserves the shared singleton authorities while
avoiding the journal/position constructor cycle; absent durable authority fails closed at posting.

Governed statement reconciliation carries its resolved fund, primary ledger book, and exact period
through the retained population provider into journal queries. The journal source validates that
authority before reading, excludes journals from other periods, and denominates legacy cash legs
in the retained book currency. Scope-free legacy callers retain their existing account/window
behavior. Focused coverage lives in `LedgerJournalInternalTransactionSourceTests` and
`RetainedInternalReconciliationPopulationProviderTests`.

Derived lending runs commit their Asset Operations publication message in the same PostgreSQL
transaction as the run and its details. HTTP requests return the committed run without calling
the publisher. The outbox worker publishes retained state and retries failures; missing publisher
configuration for a Security Master-backed loan remains a failed delivery. Identified replays
retain one message per run. Integration tests cover concurrent retries and enqueue-failure rollback.

Loan portfolio summaries group principal, commitments, accruals, available capacity, and retained
collateral appraisals by their recorded currency in both in-memory and PostgreSQL readers.
Mixed-currency scalar totals are unavailable; no FX conversion is implied. PostgreSQL collateral
totals are rebuilt from servicing state, including revaluations and removals after reload.
Unspecified (`Other`) and undefined currency values leave monetary totals unavailable.


Direct-lending outbox deliveries with unsupported topics or missing journal source evidence
remain failed and retryable; they are never silently acknowledged as processed. Each failure doubles
the wait before the next attempt, from 30 seconds up to one hour. Due messages are claimed in due
order, so deliveries that can never succeed do not hold up newer ones. From the tenth failed attempt
the dispatcher logs each failure as an error, because the delivery then needs a person.

Direct-lending storage falls back to the Security Master connection string, so it can compose
without a ledger database. `LoanAccountingProjector` therefore resolves the ledger journal store
optionally and fails closed on every ledger-impacting event when none is composed; no substitute
ledger store is registered. Proof is in `StorageFeatureRegistrationTests`.

When the ledger database is configured, `StorageFeatureRegistration` registers the governed
`IGovernedLedgerPostingTarget` but does not bind `IAutomatedJournalPostingTarget`. Automated journal
drafts reach the ledger only through `AutomatedJournalIntakeRunner`, which queues manual journal
workbench drafts; the workbench lifecycle owns approval and posting, so no second automated posting
path is composed.

`LoanAccountingProjector` fails closed on amounts: a ledger-impacting loan event whose payload is
missing its required amount, carries a non-numeric amount member, or produces a negative amount
fails the command with a validation error instead of persisting the event with no journal. Zero
amounts and non-ledger events still produce no journal. `DirectLendingOutboxDispatcher` rejects a
journal draft that carries a negative amount or whose debits and credits differ.


Direct-lending projection and reconciliation endpoints preserve `X-Command-Id` through the
shared service into committed run identity handling. Repeating a command on the same loan
returns the retained run; reusing a projection command with a different explicit date returns
409. In-memory workflows follow the same retry rule. The two HTTP write routes require a non-empty UUID in `X-Command-Id` and return 400
before mutation when it is missing or invalid. Internal calls without an identity retain
legacy new-run behavior and must not be treated as safe automatic retries.


`DailyMarkToMarketService` uses the shared `ValuationFreshnessPolicy` for both impact previews and draft generation. Missing, future-dated, low-confidence, or over-age marks produce position-specific review reasons and prevent partial valuation batches from becoming approved support. `DailyMarkInstrumentSupport` also refuses the classes that quantity times price would misstate. Such a holding blocks the batch unless the schedule excludes it (`DailyValuationExclusionDto`: security, optional account, rationale, evidence, and an actor and time set by the server). An exclusion is refused for a holding the mark supports, so it cannot hide a missing or stale mark, and `ExcludedHoldings` names what was left out. The batch approval can confirm a value with evidence for each one (`DailyValuationHoldingConfirmationDto`); the close lane waits for all of them. A zero-quantity position releases the carrying value of a sold holding of any class; if it has no admissible price, or the schedule excludes it, it is reported as rejected without blocking held positions. Previewing returns affected position and valuation counts without retaining a draft.
The valuation request carries the posting entity into the carrying-value read and projection.
Retained mark evidence and draft identity preserve that entity through governed intake and posting.

## Credential source ownership

`ProviderConnectionService.GetConnectionsForTenantAsync` lists connections only when retained
tenant ownership matches the authorized tenant. Unassigned legacy connections require explicit
ownership establishment and are not implicitly claimed by discovery.
Duplicate connection IDs, including case variants, cannot establish credential ownership. Discovery
omits ambiguous records; scoped setup, scope resolution and connection mutations refuse them.
Connection upsert and deletion use `ConfigStore.LoadRequired` so missing, corrupt or JSON-null
configuration cannot be replaced by an empty default ownership model. Failed reads preserve the file.
Connection and binding upsert/deletion and preset application use `ConfigStore.UpdateRequiredAsync` to hold a shared sidecar file
lock across the required read, ownership validation and atomic write. Separate store instances cannot
lose each other's connection additions or deletions. Waiting operations honor cancellation and re-read
ownership after acquiring the lock. Every section-level configuration mutation (config, provider,
failover, symbol, subscription and provider-extended endpoints; the subscription services; provider
module setup) uses `ConfigStore.UpdateAsync`, which loads the document inside that lock, applies the
synchronous mutator and writes atomically, so concurrent writers editing different sections cannot drop
each other's change (PRD-002 "concurrent configuration writes"). An edit through `UpdateAsync` fails
closed on a corrupt or JSON-null file instead of replacing it with defaults. Read-only loads
(`ConfigStore.Load` / `LoadConfig`, and environment overlays applied by `ConfigurationPipeline` and
`ConfigurationService.LoadAndPrepareConfig`) also fail closed: a missing file yields defaults with a
logged warning for first-run hosts, but an existing file that is malformed, JSON-null or unreadable
throws `InvalidDataException` naming the path. Load diagnostics go through Serilog, not the console.
The write lock waits through `Core.IO.ExclusiveFileLock` with jittered backoff. `ConfigStore.SaveAsync`
remains whole-document replacement, last writer wins, reserved for callers that own the entire document:
the CLI `SaveConfigAsync` path and the setup wizard's generated output. Capability override writes take
the same lock, and so does the WPF shell: `ConfigServiceBase` runs every section-level mutation through a
locked read-modify-write whose lease the shell's `ConfigService` takes from `ConfigStore.AcquireWriteLeaseAsync`,
so the installed two-process workstation shares one lock across both clients. External editors do not honor
this lock.
Certification persistence re-reads configuration inside the transaction after the runner completes.
Deleted, ambiguous or changed connections and results naming another connection are refused without
writing certification state. Unrelated concurrent connection changes are retained. This compares the
current connection record with the checked record; it does not provide a durable revision fence for
changes that are subsequently reverted or certify the provenance of every runner implementation.
Provider setup performs this strict read before credential persistence and returns a fixed failure
without creating a vault when required configuration is unreadable. Legacy provider-wide setup also
refuses a provider family with retained tenant ownership, incomplete explicit ownership or ambiguous
connection identity before saving or reading vault state. The ownership check and both vault operations
hold the same configuration lease as connection writers. Callers must select an authorized retained
connection for scoped setup; this guard does not migrate legacy credentials or the default resolver.
Retained credential-environment metadata also blocks legacy setup when its tenant was lost or removed;
partial ownership cannot reactivate provider-wide credential writes or status reads.
Its later source/connection/binding
update rechecks ownership under the shared transaction and refuses a provider-wide reference if an
owner arrived after the vault phase. It preserves concurrent changes and assigns source IDs from
current state. Credential and configuration commits remain separate;
this does not resolve cross-store commit ambiguity or make legacy setup tenant-owned.

Tenant-aware route preview filters connections and bindings before ranking, health queries and
failover expansion. It reads fresh configuration and does not add tenant results to unscoped route
history or result telemetry. Unscoped latency/quality metrics are excluded with explicit neutral-score
reasons; default runtime routing and tenant-aware operational history remain separate work.
The routing snapshot excludes duplicate or case-variant connection IDs instead of failing every route,
and a binding that references one is skipped with an explicit ambiguity reason. Trust scoring treats a
connection with duplicate certification rows as uncertified. `ProviderSetupService.ConfigureForConnectionAsync`
compares canonical provider IDs, so a connection retained under an alias still accepts setup.
A tenant route only fails over to connections whose own scope matches the requested route; a fallback
scoped to another account or fund is skipped with an explicit reason instead of inheriting the primary's
scope match. A tenant fallback ranks by its own scope match, capped at its primary's rank. Tenant
routing, trust and provider selection read connection-scoped health. Runtime metrics lack ownership
provenance, so the default metrics source reports neutral unknown health for scoped connections even
when a connection ID matches a provider-family or runtime metric ID. An ownership-aware health source
is required to attribute runtime telemetry to a retained connection.

`ProviderConnectionService.UpsertForTenantAsync` retains a server-authorized tenant and credential
environment with the external account. Scope resolution uses that retained ownership, returns no scope
to another tenant, and refuses incomplete records. Owned connections cannot be reassigned or modified
through legacy mutation methods; legacy connections require an explicit ownership migration. An update
that names an existing connection with different casing keeps the retained connection ID, so credentials
stored under its case-sensitive scope key stay reachable. New connections retain the provider's canonical
credential environment (for example QuickBooks `live` is kept as `production`). Existing environments
remain exact ownership identities: an update that would change a retained alias is refused until an
explicit configuration-and-vault migration can preserve any OAuth tokens stored under that scope. Shared
configuration and API DTOs preserve the fields on reload. Explicit host defaults now propagate
ownership through the ConfigStore-bound resolver. Remaining whole-configuration snapshot callers
still require integration; external editors do not honor the sidecar transaction.

`StoredProviderCredentialResolver` uses the credential store as the complete authority for catalog-managed
providers; only entirely legacy provider families retain the store's permitted environment fallback. Missing records remain unconfigured;
partial or deliberately removed fields cannot be filled from legacy configuration or another credential
source. Unmanaged provider types retain their legacy resolver. Storage failures propagate to callers.

Symbol-management composition passes the selected credential resolver to both OpenFIGI clients.
Hosted mapping, discovery and search resolve that authority for each request, including credential
rotation and deletion, rather than retaining a configuration or environment key at construction.

The scope-bound `StoredProviderCredentialResolver` constructor accepts an `IScopedProviderCredentialStore`
and trusted `ProviderCredentialScope`. It resolves only that tenant, connection, external account and
environment, rejects unmanaged and non-catalog provider types, and never falls back to provider-wide
records or config.
The scoped store registration aliases the existing vault instance. Default host construction uses
the ConfigStore-bound resolver to propagate the explicitly selected retained scope. The legacy setup
mutation route is restricted to unowned provider families. An owned family without a valid host
binding blocks; supplying the scoped constructor alone does not create ownership or authorize a caller.

No host service refreshes vault-held OAuth tokens in the background. The WPF credential service, the
QuickBooks accounting provider and the brokerage connection handoff each refresh their own tokens.
The unused provider-wide `OAuthTokenRefreshService` was removed on 2026-12-23: no host resolved or
started it, and no provider was ever registered with it. ADR-023 requires a refresh-propagation
contract before a bound connection can use a refreshable token, so a replacement starts from that.

## Provider setup attribution

`ConfigureForConnectionAsync` configures credentials for an already-owned connection. It validates
the retained tenant, provider and environment before saving scoped secrets, preserves its external
account, and does not recreate routing or bindings. Its result reports the canonical provider ID and
the connection ID as separate identities, and it fails unless the resulting scoped status is usable
(Configured, Verified, or NotRequired for a provider without credentials). Credential verification
remains a separate step.
Scoped setup takes the shared configuration lease before strictly loading ownership and holds it
through the scoped vault write and status read. A concurrent connection removal waits for that
operation; setup waiting behind a removal rechecks the committed ownership and refuses before
touching the vault. Cancellation while waiting also leaves the vault untouched. The lock order is
configuration then vault; scoped vault operations must not reenter configuration persistence.

`ProviderFeatureRegistration` uses the shared `AddProviderServices` composition path. The
Infrastructure descriptor catalog supplies built-in factories for streaming, historical backfill,
symbol search, corporate actions, options, and brokerage. Registration and explicitly supplied
plugin module discovery complete before the container is built; the final configuration and
credential resolver are consumed when factories run. Stored credentials therefore participate
in optional provider selection without mutating the service collection after build. Bootstrap
configuration defers registry-backed self-healing until the provider graph exists.
The ProviderSdk `ProviderIdentity` map resolves configured aliases, including
`interactive-brokers` to `ibkr`, before family enablement and factory lookup. Discovered modules
cannot override descriptor-owned built-in families; plugin modules own their additional factories.
`ProviderCompositionTests` loads configured aliases through Configuration, Collector, and Provider
features, resolves every descriptor capability, and rejects template-only and mapper-only families.
`ProviderModuleCompositionTests` proves that explicit discovery invokes configured plugin factories
before build; `ProviderCatalogCompositionTests` checks the resulting canonical inventory and
preservation of entitlement metadata.

The shared provider capability matrix uses per-instrument streaming coverage independently of
historical and options coverage. Runtime Polygon factories retain the configured feed and resolved
API key; NYSE factories consume the registered options used by its compatibility data source, so
both supported configuration sections reach the same authentication path.
Normal host composition registers the NYSE compatibility source and its realtime/historical aliases
from that same configuration. Symbol-search coverage is projected independently, so synthetic
option-chain cells remain visible without advertising unavailable option-symbol searches.
The catalog also retains OpenFIGI's symbol-resolution contract; the matrix projects only families
with at least one of its six displayed capabilities, preserving the complete inventory without
adding empty reference-only rows.

Provider setup accepts the initiating actor from its HTTP boundary and retains it in credential
vault audit records. Operator endpoints reject missing identity; internal callers retain an explicit
service attribution when no operator initiated the call.

### Reviewed tenant maintenance and strict hosts

Core/browser and desktop hosts share `TenantGuardedLocalFundStructureService` and
`TenantGuardedLocalFundAccountService` for unpartitioned JSON-backed fallbacks. Strict enforcement
refuses every local read and mutation with explicit migration guidance, including account query
and management aliases. Files remain retained; selecting a current company does not attribute
historical snapshots. Explicit deployment-boundary compatibility keeps reviewed single-company
migration access available. Production composition still rejects these nonproduction services.
The migration-required refusal derives from `MeridianException`, preserving shared domain-error
classification while the HTTP boundary continues to report the specific migration guidance.

One-shot command dispatch uses the same Portfolio Records registration as runtime hosts. Configured
fund-account PostgreSQL persistence remains authoritative for command reconciliation reads, and
local command reads pass through the same migration gate. Account query, management, and fund-account
ports resolve to one shared service instance.
The local tenant guard forwards batched account reconciliation reads through the same gate, so
local and desktop hosts do not fall through to the unsupported default.
Command reconciliation resolves account authority when reading retained populations, keeping help
and configuration diagnostics available even when account tenant configuration requires repair.

The explicit `--fund-tenant-backfill --action preview|apply` command previews retained ownership
across the graph, ledger books and periods, close workflows, and configured fund accounts, then
applies only the reviewed fingerprint. `preview-resolution|resolve` separately reviews and releases
previously quarantined rows only when their current retained evidence derives one owner. Every
remaining exception stays in the retained queue and blocks strict startup. Audited legacy periods
remain unchanged and require a governed repair, preserving their existing audit evidence.
[The operator runbook](../../docs/operators/fund-structure-tenant-backfill.md) describes attribution,
quarantine, immutable receipts, and recovery. Core hosts default to strict tenant reads and check
migration readiness before serving retained data. `TenantScopeEnforcement` is the supported
configuration setting. Application settings accept only the exact `fail-closed` and
`deployment-boundary` values; legacy aliases are confined to the environment override documented
in the runbook. Explicit
`deployment-boundary` is a temporary migration posture. Core hosts register retained worker
authority; HTTP hosts replace only that fallback with their request accessor.
`TenantCutoverStartupPrerequisites` reuses the registered ledger, fund-account, and fund-structure
migration/import paths so WPF can finish preparation and tenant inspection before activating its
workspaces or shell. This preparation does not start unrelated background workers.
Direct-lending accrual/outbox workers are constructed and started only when the final
DI-resolved posture permits unattributed process work. Strict hosts log that these workers are
withheld, including when a host supplies a later instance/factory override. Strict operation still
requires per-loan tenant authority before those workers can be enabled.

Bond cash-flow context overloads resolve retained terms once, honor forward-curve recorded cutoffs, and retain content-addressed calculation receipts under `bonds/calculations`. The passive `GetProjectionBlockerAsync` capability read uses the same current calculation rules on selected terms and cutoffs, retains no receipt, and returns only a typed refusal. Replay reloads immutable inputs and checks calendar hashes rather than substituting current terms. Storage composition shares the durable bond-cutover policy with calculation and accounting orchestration; the ledger composition preserves independent approval and replay. See [bond expansion](../../docs/engineering/plans/bond-capability-expansion.md).

Provider routing previews accept a restricted, read-only proposed configuration: tenant-owned binding
priority/enabled changes or host backfill provider priority/enabled changes. The effective backfill
preview reads the active routing snapshot. A proposed preview constructs adapters with the prepared
credential resolver and disposes them after projecting the order. Daily symbol/date queries disclose that vendor coverage,
network health and current quota remain unverified; fabricated Synthetic selections and enabled but
unavailable vendors are explicit. Composite and quota-rotation ordering hold fabricated adapters behind
observed vendors regardless of numeric priority, retaining explicit Source stamps when real-vendor failure
requires a synthetic fallback. `BackfillRoutingLint` adds fabricated-fallback warnings to the unified
configuration pipeline after credential resolution. Focused invariant coverage is in `RoutingPreviewTests`.

The host builds backfill adapters at startup using the active credentials, pacing, and feed settings.
Provider enablement and priority apply to jobs that start after the operator saves the edit. Each running
job keeps its chosen route through retries. Scheduled jobs read their ordered provider preferences when
they begin. Set `Backfill.Jobs.Scheduling.Enabled` to enable the schedule worker on a collector or workstation host.

Workstation backfills and gap repair load the saved daily staleness tolerance when the job starts.
`HistoricalBackfillService` uses the shared provider profile resolver for both validation and
per-candidate daily fallback. Deployment-scheduled backfills use the profiles loaded at host startup.

## Purpose

Provider-integration REST composition uses `ProviderIntegrationHttpClientTransport.CreateHttpClient`
to validate DNS at connection time and connect only to the checked numeric addresses. It disables
automatic redirects and system proxy routing; the transport checks every redirect against the
approved HTTPS origin. See [the threat model](../../docs/security/threat-model-current-state.md)
for the boundary and remaining certification requirements.

`DirectLendingOutboxDispatcher` treats rejected projection and reconciliation command results as
failed deliveries. The durable message is marked failed for retry and is acknowledged only after
the command succeeds. `DirectLendingOutboxFailureTests` exercises failure followed by success for
both topics. Projection and reconciliation retries with a command ID reuse a deterministic run
identity; outbox replay can use its source-event causation ID when the command ID is absent.
After publication failure, the service reloads committed detail rows rather than rebuilding them.
Calls without either identity still create a new run and require separate API retry-policy work.

Meridian application layer contains use cases, orchestration services, commands, and workflow
coordination.

## Layer responsibility

Security Master swap mapping preserves per-leg economics accepted by the shared cash-flow reader,
including case-insensitive aliases and numeric/boolean strings. It rejects malformed supplied
terms instead of silently discarding them, while retaining compatibility with the original
four-field legs. Day-count aliases prefer `dayCountConvention`, then `dayCount`, then
`dayCountBasis`. This persistence change does not add opening principal exchanges or alter
cash-flow posting gates.

This module owns application workflows that coordinate providers, storage, execution, ledger,
reporting, and UI-facing services through contracts. Keep transport, persistence implementation,
and UI presentation concerns in their owning layers.

Runtime health, readiness, status, and Prometheus responses are served only through the ASP.NET
Core workstation host. Do not introduce a second listener or independent monitoring state.

## Key folders and files

- `Tenancy/` - the authoritative multi-tenant scope fan-out authority. `AuthoritativeScopeFanOutService`
  composes the registered `IScopeAssignmentProvider` authorities that answer "which accounting scopes
  does this security-level fact reach?"; `FundAccountHoldingScopeAssignmentProvider` is the first such
  authority, joining custodied holdings to the fund-profile tenancy registry. Composition is by
  unanimity rather than union: the result is authoritative only when every registered provider saw
  the whole of its own slice, and zero providers is an unanswerable question rather than an empty
  affected set. The provider enumerates accounts through `QueryAccountsAcrossTenantsAsync`, which
  deliberately bypasses the caller-tenant read predicate — a caller-scoped list would make a fact
  that also reaches other tenants look confined to one. A holding it can see but cannot attribute
  (an account with no fund, a fund with no bound tenant, or an account with no custodian statement
  for the effective date) makes the slice non-authoritative rather than silently shrinking the
  affected set. Nothing read across tenants is returned to a caller; consumers learn only whether
  the affected set is confined to their own scope.
- `Commands/` - CLI command handlers and operator workflow adapters. Runbook command flags adapt
  the Workflow-owned runbook store and executor instead of owning runbook state in Application. The schema
  compatibility command adapts the Data Integration-owned `SchemaValidationService` instead of
  owning stored market-event schema checks in Application.
- Provider credential setup, testing, and token-refresh orchestration consumes
  `Meridian.DataIntegration.Credentials`; Application no longer owns generic provider credential
  store contracts. OAuth refresh failures expose only numeric HTTP status or a fixed failure message;
  refresh-loop and token-persistence logs record the exception type without exception details.
  Malformed token JSON can include secrets in exception paths. Provider response bodies, reason phrases,
  and exception messages can contain secrets and must not enter failure events or returned errors.
  Transport failure retains the prior token; completed rotations commit replacements independently
  of lifecycle cancellation. The optional logger permits
  isolated verification of this boundary. OAuth tokens now persist through the Data Integration-owned
  encrypted vault. Await `InitializeAsync` before synchronous token inspection; asynchronous mutations
  initialize automatically and construction never blocks a desktop synchronization context. Initialization
  imports legacy JSON through Data Integration's cross-process migration lease without replacing retained tokens.
  Both encrypted generations retain the import before the source is renamed and erased; interrupted cleanup
  resumes without parsing erased bytes. Failed initialization can be retried on the same service instance,
  and a failed refresh-loop start can be stopped and restarted. Unreadable evidence fails closed. After an audit failure the cache
  reloads the committed token or evicts it if recovery is unavailable; that failure is now
  `ProviderCredentialAuditDeferredException` (an `IOException` whose `VaultCommitted` is true); a remote
  refresh whose only failure is that deferred audit is reported as `Success` with `AuditDeferred` set, so
  callers never retry a rotation the provider already honoured, and the
  owed audit record is journaled in the vault's `provider-credentials.audit.pending.jsonl` for replay by
  `ProviderCredentialAuditReplayHostedService` at startup or by the next vault mutation. Disposal never
  rewrites a cached token snapshot. Production postures fail closed off Windows (ADR-019 platform guard),
  so the non-Windows local key file is a scope-out rather than an open PRD-002 clause. Owned setup
  and runtime-binding API paths are implemented; browser/WPF ownership-management flows and installed
  end-to-end acceptance remain open PRD-002 requirements.
  Provider plugin assembly loading and `DataSourceRegistry` discovery now live in
  ProviderSdk; Application and WPF consume the loader instead of keeping reflection-based provider
  discovery in Application services. Default provider setup handlers are registered through one
  idempotent composition helper so layered workstation composition retains every catalog entry and
  alias exactly once, including entries that share a generic handler implementation type.
- ETL commands, composition, and orchestration services consume
  `Meridian.DataIntegration.Etl` contracts, normalization services, and job service/orchestrator.
  Application composes Data Integration-owned ETL behavior through `IEtlIngestionJobCoordinator`
  and `IEtlEventPipeline` adapters over the concrete `IngestionJobService` and `EventPipeline`
  implementations that still own runtime job lifecycle and publish-queue wiring here. The ETL
  export service now lives in `Meridian.DataIntegration.Etl`. The ETL job-definition store and
  SFTP publisher port contracts live in `Meridian.Contracts.Etl`, and the local JSON-backed
  job-definition store implementation lives in `Meridian.Storage.Etl`.
  SFTP transaction-file onboarding now includes non-mutating preview/list/test CLI modes,
  schema-aware CSV sampling for `bank.statement.csv.v1` and `bank.transactions.csv.v1`, explicit
  source post-processing options, and runtime SFTP capability checks so operators can validate
  connectivity, host-key pinning, and file shape before committing an import.
  ETL command execution now consumes the Data Integration-owned `VerifiedOperationOutcome` receipt:
  every admitted run returns `Succeeded`, `CompletedWithWarnings`, `Failed`, or `Blocked` with
  postconditions, evidence, artifacts, and recovery guidance. Required normalization, pipeline, and
  export stages cannot be collapsed into a successful CLI exit when a terminal write or export
  fails; blocked and failed receipts map to non-zero command results. Runbook commands use the same
  receipt contract and no longer treat a message-only handler response as execution evidence.
- `Integrations/` - provider integration template catalog, setup persistence, dry-run
  orchestration, and activation readiness. The catalog seeds the first no-code template pack for
  manual CSV upload, custodian positions, brokerage transactions, and fixed income security master.
  The setup service saves draft manifests and connection instances through the Storage-owned
  integration manifest store, preserving tenant partitioning and returning readiness blockers before
  dry runs or activation. Setup edits and activation publish new immutable manifest revisions with
  an expected-current-version guard; stale concurrent edits fail instead of replacing retained
  mappings or approvals. Manual CSV and REST runs bind their payloads and run summaries to the
  exact manifest version and digest selected for execution. The OpenAPI import service parses
  OpenAPI/Swagger JSON into tenant-scoped draft `OpenApiRest` manifests, imports endpoint definitions, response record paths, query
  parameters, and schema-backed mapping suggestions, and keeps trading actions blocked behind
  certified-adapter activation readiness. The manual CSV dry-run service consumes contract-owned manifests and the
  Storage-owned integration manifest store, parses operator-uploaded samples, applies configured
  field mappings and safe transforms, writes raw payload evidence, stages accepted records,
  quarantines rejected records, and saves sync-run summaries without promoting directly into
  Portfolio, Security Master, or Ledger stores. Staged record lineage prefers an explicit
  `sourceRecordId` when configured, then falls back to capability-specific canonical identifiers
  such as provider transaction id, provider account id, CUSIP/ISIN/security identifiers, and
  account-security-as-of composites before using row ordinals. The dry-run and quarantine-replay
  staging paths fail closed on duplicate dedupe keys inside the same run, quarantining later
  duplicate records instead of letting repeated provider identities enter reconciliation staging.
  They also quarantine mapped money values that have an amount without a currency, or an invalid
  three-letter currency code, so financial values cannot reach reconciliation staging with
  ambiguous denomination. Position and holding records that carry quantity, price, and market
  value are also checked before staging; if `quantity * price.amount` differs from
  `marketValue.amount` by more than one cent, the record stays in quarantine for operator review.
  Field coercion itself — decimal and date parsing, transform-parameter lookup, and the
  `negativeValues` sign flip — is owned by `ProviderIntegrationFieldTransforms`. The CSV dry-run,
  REST dry-run, and quarantine-replay paths all route through it rather than carrying their own
  copies, so a dry run and the replay it predicts coerce a value identically, and the
  operator-visible `transform.*` issue codes have one definition.
  Identity preview resolves all supplied security identifiers before selecting a match. Conflicting
  targets block reconciliation; retained operator choices bind the exact source and candidate
  evidence hash. A changed match or source invalidates the choice without rewriting source data.
  When a workstation endpoint supplies tenant context,
  setup, dry-run, readiness, activation, and monitoring services resolve a tenant-scoped
  provider-integration store before reading or writing manifests, connections, and retained
  evidence. The schema-drift service compares retained raw payloads against configured records
  paths, required response paths, and required mapping source paths, returning a pause
  recommendation when critical provider-shape drift would make the capability unsafe to sync. The
  sync-planning service reads the manifest schedule plus retained sync-run history and returns
  per-capability due, not-due, manual-only, unsupported, or activation-blocked planning state
  without starting provider calls. The sync-orchestration service composes that plan with the REST
  dry-run runtime, skips blocked/manual/not-due capabilities, and starts due read-only REST,
  OpenAPI REST, or hybrid capabilities while retaining raw payloads and writing only staging or
  quarantine evidence. For endpoint chains such as accounts before positions, orchestration can run
  or reuse the dependency endpoint, read the dependency output path from retained raw payload
  evidence, and fan out child endpoint calls with the resolved path parameter. The REST dry-run
  service executes a configured read-only endpoint through an injectable transport, resolves
  path/query parameters, follows cursor pagination, retains raw responses before mapping, and uses
  the same staging and quarantine boundary for accepted and rejected records. The default
  `HttpClient` transport supplies the concrete HTTP execution path while tests can still inject
  deterministic transports. The monitoring service composes
  connection-level monitor and sync-run history read models from durable sync-run summaries,
  integration staging counts, quarantine counts, and retained validation issues so workstation
  surfaces can show dry-run evidence without reading storage internals. The staging review service
  returns accepted records, reconciliation-ready counts, validation warning groups, and capability
  summaries from durable staging records without promoting them to canonical stores. The identity
  resolution preview service inspects those staged records, extracts provider account and security
  identifiers, resolves active Security Master matches when the query service is registered, and
  returns account/security review blockers before any canonical promotion. The promotion-readiness
  service composes that identity posture into a read-only reconciliation staging preview, labeling
  accepted rows as ready, review-required, or blocked without writing Portfolio, Security Master,
  Ledger, or Accounting records. The reconciliation handoff service rechecks that readiness,
  persists only operator-approved ready rows with approval evidence, actor, timestamp, and
  account/security identity, and still leaves Portfolio, Security Master, Ledger, and Accounting
  mutation to later reconciliation-owned promotion. Handoff requests are idempotent by staging
  record, so retrying a row that already has handoff evidence is blocked and surfaced as a
  retained-history review issue. The quarantine
  review service groups rejected records by operator-safe issue code and records durable review decisions
  without mutating the retained raw rejected records. The quarantine replay service distinguishes
  original-mapping replay from remediation with an explicitly selected newer revision. It verifies
  the retained version and digest, preserves source and execution provenance, writes a replay raw
  payload, stages accepted records, and re-quarantines records that still fail validation. Missing
  historical provenance blocks both replay modes rather than substituting the current mapping.
  Retained manual CSV rows reuse the ingestion mapper during replay, preserving case-insensitive
  literal column names and conditional transforms inside the retained `fields` wrapper. Repeated
  replay keeps that raw wrapper intact; REST records retain their JSON-path mapping semantics.
  The activation-readiness service evaluates
  those manifests before enablement, blocking unresolved required mappings, missing approval
  evidence, and order-preview/place/cancel capabilities unless they use a certified provider
  adapter with production-write activation policy. The activation service
  persists manifest and connection `Active` state only after readiness passes with retained
  approval evidence, leaving failed activation attempts in draft state for operator review.
- Canonicalization composition consumes `Meridian.DataIntegration.Canonicalization` contracts,
  provider condition-code mapping, venue normalization, parity metrics, the default
  `EventCanonicalizer`, and the Data Integration-owned `CanonicalizingPublisher` decorator.
  Application still owns the concrete event pipeline, dead-letter/quarantine implementation, and
  composition wiring that supplies the Domain-owned quarantine sink port.
- `EventPipeline` durability follows a fixed, resumable batch order — validate → reserve
  (memory-only dedup claim) → WAL append → WAL flush → sink append → sink flush → dedup
  commit/flush → WAL commit. Producer-channel acceptance (`TryPublish`/`PublishAsync`) is
  admission-only, not a durable acknowledgement. Dedup identities persist as versioned ledger
  entries: version 2 confirms sink durability and suppresses WAL replay, while legacy version-1
  entries only suppress live ingress and are replayed (then upgraded) during recovery, keeping
  crash semantics at-least-once — a replayed duplicate is possible, silent loss is not.
  A dedup-store or dead-letter failure before the WAL append retains the batch and resumes
  admission at the failing event rather than discarding it; a dead-letter failure is retried
  three times, after which only that rejected event is dropped. Disposal waits out the final
  flush timeout after a force-cancel before disposing the sink and WAL.
  `EventPipelineShutdownParticipant` drains the `DualPathEventPipeline` ring buffers into the
  slow path before completing it, and reports an incomplete drain as a failed shutdown step.
  Explicit flush waits for completed consumption, which already includes rejected events.
  Rejected batches cannot be counted twice to acknowledge a later valid event before its
  storage append finishes; gated regression cases cover that ordering across separate batches.
  Book snapshot keys (`book:v2:`) hash the instant, sequence, stream, venue, market state and every
  level, because the depth collector numbers an unsequenced feed itself and starts again at 1 after
  a restart or book reset. Integrity keys (`integrity:v2:`) also hash what the event says, so a
  resync request is not taken for the failure that caused it. Snapshot and integrity records left
  uncommitted in a WAL by an older build have no matching key and are stored again on recovery.
  Trade and quote dedup keys retain their existing SHA-256 identity and 128-bit lowercase
  digest suffix. Hashing uses the canonical `Sha256Digest` span overload with a reusable provider
  per thread, primed on each constructor thread. Key construction uses the runtime span-based hex
  encoder inside a single `string.Create` allocation; culture and Unicode/pooled-buffer regressions
  compare the complete key with the original identity format.
- Event pipeline queueing consumes `Meridian.Platform.Tracing.EventTraceContext` for trace
  propagation, platform-owned OpenTelemetry helpers for market-data activity/counter telemetry,
  the Platform `DefaultEventMetrics` implementation, and the Platform `TracedEventMetrics`
  decorator. The shared metrics contract, snapshot shape, monitoring webhook sink contract, and
  pipeline statistics DTO live in `Meridian.Contracts`; F# validation counters and market-data quality
  validators/analyzers, clock-skew estimation, spread monitoring, data-loss accounting, provider
  latency histograms, provider metrics snapshots, connection-health monitoring, and provider
  degradation scoring/config/calibration records live in
  `Meridian.DataIntegration.Monitoring`.
- `DirectLending/` - loan command/query orchestration, direct-lending ledger projection, and the
  daily accrual worker. Recurring accrual posting now checks ledger accounting-period state before
  calling the direct-lending command service; period-blocked originating accruals are routed to the
  Accounting operator inbox with `FundReconciliation` navigation instead of becoming log-only
  failures. Ledger-impacting commands project balanced `LedgerJournalEntryWrite` records before
  persistence and pass them to the direct-lending state store with the same generated loan event id
  as ledger source lineage. Loan terms that produce ledger postings must carry a
  `DirectLendingSecurityMasterReferenceDto`; the projector re-resolves that reference through the
  authoritative Security Master query service and then stamps server-derived Security Master id,
  symbol, approval, provenance, active status, and direct-lending ledger-mapping evidence on central
  ledger writes before the posting guard accepts direct-lending instrument lines. The outbox
  dispatcher bounds environment-driven batch size and poll interval values before polling the
  database-backed outbox, so an invalid override cannot disable the worker or turn it into a
  zero-delay retry loop.
- Financial Operations integration - application composition registers the
  `Meridian.FinancialOperations.OperationsContinuity` services that now own account-period
  continuity workflows, including the aggregate, command workflow service, status derivation,
  repositories, audit hashing, and Postgres workflow store. The Financial Operations workflow
  enforces shared close-checklist control
  approvals before the workflow can become ready for close or close against a report pack. Close
  commands also publish governed close-package metadata on the workflow, including signer,
  sign-off rationale, retained manifest id/route, evidence hash, report pack id, evidence links,
  and checklist approvals. Close readiness is scored server-side across Security Master, provider-data freshness, position, cash,
  ledger, pricing, reconciliation, report, and approval components. Readiness blockers use the
  shared Operations Continuity blocker-code matrix so browser and WPF routes do not need
  client-local close-readiness codes. The provider freshness component uses the same broker-sync
  stale posture signal that blocks the broker ingest gate, so controller close calendars do not
  treat stale provider data as merely a UI warning. Gate posture
  also accepts required and degraded provider capability gaps from the provider routing matrix:
  required balance, position, reconciliation, or account-scoped gaps block broker ingest, while
  quote-history, corporate-action, factor-schedule, or asset-class degradation moves broker ingest
  to review-required and reduces close readiness until an operator resolves or accepts the gap. The Financial Operations approval
  policy matrix service projects the
  same server-owned reviewer, permission, report-pack, checklist, and audit-event rules for
  configuration surfaces and accepts governed rule upserts with rationale, actor, correlation, and
  storage-root persistence under `governance/operations-approval-policy-rules.json`. The Financial
  Operations close calendar service consumes workflow reads through the module workflow service and
  projects each workflow's next due close task, owner, readiness score, component
  breakdown, blocker codes, next actions, and approval counts instead of
  client-local scheduling rules; governed owner/due-date overrides persist under
  `governance/operations-close-calendar-items.json` with actor, rationale, and correlation
  evidence. Payment approval and bank-side transaction records are also registered from
  `Meridian.FinancialOperations.Banking`; Application composition wires the module service but does
  not own the banking workflow state. Financial Operations ledger policy/projection services now
  own accounting-basis policy lookup and ledger write metadata stamping; application commands and
  composition consume those services. Direct-lending event projections also attach deterministic idempotency, typed source evidence, ledger-book scope from the resolved posting period, and an accounting posting command before handing loan journal impact to durable storage. Ledger posting commands also enforce line-level Security Master symbol, identity,
  explicit approval reference, provenance, and ledger-mapping evidence for every instrument-bearing
  journal line before the durable journal can be appended, including securities-style account lines
  that omit symbol metadata. Candidate and line-level provenance must reference the resolved
  Security Master id carried by the journal metadata or instrument line, line status must be
  re-read from the server-side Security Master and still be active, and instrument line symbols
  must match the journal-level Security Master symbol before posting. Ledger-mapping references must also identify the same resolved symbol or Security Master
  id instead of using a generic account mapping token. Direct-lending journal projection now stamps
  every generated ledger line with the resolved ledger book, borrower legal-entity/counterparty,
  Security Master instrument, and loan account dimensions before durable storage receives the
  posting candidate, so downstream trial balance, journal, close, and reporting filters do not have
  to infer direct-lending scope from journal-level tags.
  `DirectLendingServicerStatementService` owns the first servicer statement intake slice for
  Direct Lending operations: it previews CSV/manual JSON position and remittance statements, maps
  rows through existing loan and Security Master references, retains accepted imports through the
  existing servicer report batch command, and applies only operator-selected remittance rows through
  existing payment, fee, and penalty commands.
  Servicer rows can resolve through the Security Master ID on current loan terms. Unknown IDs,
  conflicting matches, malformed or repeated CSV identifier columns, and repeated identifier
  properties in raw JSON statement rows block batch import.

  `DirectLendingServicerStatementService` intersects loan, security and other facility
  references before classifying remittances. A verified source event has one owner across
  aliases and revisions. A correction suspends the previous ready row until an authorized
  decision. Review never posts. Apply claims each event separately, charges contractual
  penalties before principal changes, and blocks unresolved attempts across restarts.
  PostgreSQL stores the report and identity together. The single-writer file store reserves
  the report before dispatch. See the [operator procedure](../../docs/operators/reconciliation-operations.md).
- Operations Continuity workflow DTO projection also derives the shared accounting-record summary
  from server-owned workflow state. The summary covers retained source records, normalized
  activity, reconciliation history, ledger evidence, approvals, report-pack lineage, export
  evidence, and restatement lineage so browser and WPF clients do not calculate accounting-record
  audit readiness locally. It also attaches the shared audit-pack readiness posture with measured
  timing, a 60-second target, missing evidence category keys, and warnings. Report-pack readiness is
  complete only after close-package publication evidence exists, so a ready report-pack id alone
  does not imply retained export, document, manifest, or restatement provenance.
- Financial Operations reconciliation integration - application command handlers and composition
  invoke `Meridian.FinancialOperations.Reconciliation` services for statement intake, validation,
  matching, decision journals, and statement-run persistence. Reconciliation workflow state, match
  rules, break classification, repository implementations, and durable case materialization are
  owned by the Financial Operations design module rather than the application layer. Statement
  validation and import commands report missing, inaccessible, or unreadable local source files as
  structured CLI failures before connector parsing. The
  Security Master-enriched portfolio-vs-ledger reconciliation engine also lives in Financial
  Operations and consumes the contracts-owned Security Master query interface. Retained internal
  transaction population reads posted journals by accounting effective date and projects only the
  requested account's cash legs, so late postings remain visible without cross-account transfer
  amounts being netted into one another; provider-side account identifiers are excluded from
  degraded-path logs.
- `Automation/` - `AutomationBoard` collects schedules from the services that own them for the read-only
  Scheduled work list, and names each source it could not read. It has no clock and starts nothing.
- `Backfill/` - historical backfill request orchestration and execution coordination. Shared run
  results and per-symbol validation signals live in `Meridian.Contracts.Backfill`, while durable
  last-run status, checkpoints, and bar-count sidecars live in `Meridian.Storage.Backfill`.
  `WorkstationBackfillQueue` retains tenant-scoped, one-off submissions in execution history and
  uses the shared coordinator for due jobs. `BackfillQuotaPlanner` combines the partition plan,
  historical adapter diagnostics, and host policy. The submission estimate anchors the receipt's
  request and duration variance. The [operator workflow](../../docs/operators/provider-backfill-operations.md#workstation-quota-and-receipts)
  describes scheduling, policy configuration, and restart handling.
  A job stopped by a restart can queue its uncovered dates once: `GetInterruptionAsync` compares it with
  stored coverage and `ResubmitInterruptedAsync` uses the normal admission. `BackfillStorageChecker`
  adds free-space advice to previews.
  Automatic gap-analyzer remediation batches same-provider, same-window symbol gaps into one
  deterministic request and retained execution-history entry; data-quality and quality-alert
  remediation paths remain single-symbol signals. A remediation is retained as completed only after
  its backfill succeeds; cancellation and failure keep their terminal state and recovery evidence,
  and repeated request identities reuse the retained outcome instead of executing the same repair
  twice. Auto-remediation execution history also retains
  SLA tier, due-time, owner-assignment, downstream-workflow, and reason-code metadata, and exposes
  `EvaluateRemediationSla` snapshots for overdue, due-soon, failed, open, and completed remediation
  items so critical paper, reconciliation, accounting, and reporting gaps can be distinguished from
  standard gap repairs before a full provider-governance workflow owns escalation timers. `BackfillCostEstimator` exposes adaptive
  partition plans for intraday and multi-year daily ranges so preview and cost-estimate callers can
  size provider windows before execution, and `HistoricalBackfillService` executes bounded requests
  through the same plan before writing per-symbol validation signals and checkpoints. Cost previews
  and execution normalize multi-symbol requests by trimming, dropping blanks, and de-duplicating
  case-insensitively while preserving the first-seen order and spelling, so provider calls and
  evidence rows cannot be duplicated by casing or whitespace variants.
  `CrossSourceBackfillReconciliationService` compares bounded daily bars across a baseline provider
  and one or more comparison providers for one symbol or a de-duplicated multi-symbol batch. Batch
  reconciliation normalizes symbols to uppercase, preserves the first-seen request order, and
  returns per-symbol price/volume drift, missing-session, symbol-mismatch, provider-error,
  missing-evidence, closure-status, and ordered review-symbol evidence for data-confidence workflows
  without promoting it to full cross-provider SLA enforcement. Provider responses for the wrong
  symbol are retained as review-required contamination evidence and filtered out of the matching bar
  set so same-date fallback data cannot falsely close the requested symbol; zero symbol-scoped
  provider bars likewise block closure until retained evidence exists.
  Backfill storage placement now consumes the Storage-owned `AdaptivePartitionPlacementPlanner`.
  Request-scoped options use hourly symbol partitions for intraday runs, provider/source-aware
  partitions for composite provider evidence, and monthly date partitions for long-window archival
  backfills while preserving the caller's compression, retention, sink, quota, and manifest
  settings.
- `ProviderRouting/` - relationship-aware provider capability routing. Provider-ledger accounting
  workflows use these capability gates to block missing balance/position/reconciliation feeds and
  degrade corporate-action or factor-schedule support when the account's provider route cannot
  supply the required feed.
- `Config/Credentials/` - application-owned credential testing, OAuth refresh, legacy resolver
  compatibility, CLI validation adapters, and composition support. Shared
  configuration JSON options, JSON Schema generation, FluentValidation rules, validation pipeline
  stages, credential placeholder detection, default config-path resolution, environment overrides,
  template generation, and config file hot-reload watching live in Core under
  `Meridian.Core.Config`; conversion from shared `StorageConfig` into durable
  `StorageOptions` lives in `Meridian.Storage`. Provider credential descriptors, encrypted vault storage,
  verification metadata, expiration/status records, OAuth token records, and provider-environment normalization now live in
  `Meridian.DataIntegration.Credentials`. Plaid setup remains credential-only from the application
  orchestration perspective: it stores client credentials through the Data Integration vault seam
  and does not seed a market-data `DataSourceConfig` or provider-routing binding. QuickBooks Online
  is cataloged by the Data Integration credential catalog as a credential-backed accounting-system
  provider; token exchange and GL evidence reads stay in the Data Integration provider seam and
  shared UI projection seam. Credential-test status and backfill schedule replacements use
  `AtomicFileWriter`, preserving cancellation and preventing torn JSON from becoming the next
  restart authority. Backfill schedule mutations publish cloned in-memory state only after the
  durable write succeeds; deletion commits through an ignored, directory-synced tombstone, and
  canceled lock acquisition cannot release a semaphore the caller never acquired.
- `SecurityMaster/` - Security Master orchestration, aggregate rebuild helpers, instrument
  passport composition, and the ledger bridge that posts dividends, splits, distributions, and
  factor/principal paydowns into the Security Master ledger view for downstream reconciliation and
  valuation evidence. `SecurityMasterConflictService` replaces line and control delimiters in
  human-readable resolver logs with spaces while preserving the stored audit identity.
  The compatibility factor bridge delegates economics to Instruments, requires
  held face, and posts scaled monetary principal rather than a dimensionless factor delta. It remains
  an in-memory reconciliation bridge; governed production posting still uses the Financial
  Operations candidate, independent approval, and durable journal path. Asset-class mapping,
  instrument-kind mapping, the profile catalog contract,
  and seeded approved custom/private asset profile templates are owned by
  `Meridian.ReferenceData.SecurityMaster`; this folder consumes those reference-data contracts for
  validation, governance, readiness, projection rebuilds, and endpoint composition.
  `SecurityMaster/Otc/` holds `OtcExposureService` (refuses a default as-of date, reads a netting
  set, its agreement's balances and the netting sets that share the agreement, values each open
  contract through `IOtcContractValuationSource` at one knowledge time, the request's or else the
  computation instant, applies `OtcExposureRules.Compute` and appends the snapshot) and
  `PricingStoreOtcContractValuationSource`, the default source, which marks a
  contract from its instrument's percent-of-par golden-copy price as `sign(direction) × notional ×
  price / 100` and reports a missing, stale, differently quoted or differently denominated price
  as a named blocker; `StorageFeatureRegistration` registers it with `TryAddSingleton` so a host
  can supply another source first. Profile-backed
  validation rules still enforce approved profile-version pinning, typed no-code field values,
  profile approval metadata, and identifier coverage. The C# to F# identifier seam preserves
  optional provider/source metadata without changing standard-identifier identity; a
  `ProviderSymbol` kind remains the authoritative namespace and contradictory metadata fails
  validation. Security Master create/amend orchestration preserves pinned
  profile-backed `CustomAsset` and `OtherSecurity` payloads in projection and event evidence while
  reusing the existing generic-security domain backing model. The query service keeps ordinary text
  search delegated to the storage index and uses the projected Security Master universe only when
  custom profile id, version, field-key, or field-value filters are supplied. Identifier fallback
  applies the same provider authority as the durable store: provider-bound
  identifiers and aliases require the exact normalized provider, while providerless legacy primary
  fields remain eligible only when no matching authoritative identifier row exists. Validation
  warns with `SM_REGULATORY_IDENTIFIER_ASSET_CLASS_MISMATCH` when a UTI, UPI or Markit RED code sits
  on an asset class `SecurityAssetClassCatalog.MayCarryIdentifierKind` does not admit, refuses a
  shared-reference kind (UPI or RED) as primary with `SM_SHARED_IDENTIFIER_NOT_PRIMARY`, and treats
  `Uti` as a canonical duplicate kind. Profile
  definitions are governed by `SecurityAssetProfileGovernanceService`, which merges seeded starter
  definitions
  with storage-root persisted drafts, approvals, rollback-created versions, and audit lineage.
  Security Master validation messages use operator-review wording for override audit remediation so
  application-layer guidance does not expose legacy Governance workspace language. Corporate-action
  appends are routed through `SecurityMasterCorporateActionCommandService` so HTTP endpoints,
  imports, provider backfills, and future UI commands share the same validation, append, and
  structured audit path before the event store is touched. That shared validation is driven by
  the contract-owned `CorporateActionTypeDescriptorCatalog`: unknown event types are rejected
  with the accepted vocabulary, per-type required fields are enforced, and — when the security
  projection is available — asset-class validity is checked (fail-open on lookup faults, so a
  projection-store outage never blocks an otherwise valid append). Amendments and cancellations
  are superseding events validated by `CorporateActionValidation.ValidateSupersede` (chain-tip
  only, same event type, no lifecycle regression); an accepted supersede flows through
  `ICorporateActionRestatementTrigger` into the existing period-aware restatement resolver so a
  provider correction landing in a closed ledger period yields a governed restatement proposal
  on the append result rather than a silent mutation. Stored legacy event-type aliases stay
  readable through the projector's normalization; the one-time
  `--security-master-normalize-corporate-actions` CLI sweep (dry-run by default, `--apply` to
  rewrite) cleans the stored strings themselves.
  `SecurityMasterCashFlowService` now generates deterministic calculated bullet and sinker
  schedules from retained Security Master economic terms when provider-backed schedules are not
  selected, so downstream Asset Operations views can present expected coupon/principal dates with
  source-governed scenario posture instead of an empty calculated schedule. Retained contractual
  `principalSchedule` rows are authoritative for their exact dates and amounts; bullet and equal-
  sinker principal remain the fallback only when no contractual schedule is present.
  `SecurityMasterOperationalReadinessService` layers operational readiness on top of the shared
  asset-class catalog, validator registry, and governed profile catalog for equities, options,
  futures, FX, fixed income, direct loans, structured credit, private fund interests, private
  company equity, real estate holdings, commitment/guarantee exposures, governed `CustomAsset`,
  and `OtherSecurity` records. It declares required identifiers, economics, provider evidence, ledger classification,
  reconciliation signals, and close blockers while leaving missing live provider evidence as
  review-required/blocking evidence instead of fabricating completeness. It also projects the
  contract-owned `SecurityAssetPackRegistry` into the shared multi-asset coverage payload so
  browser and WPF clients see the same asset-pack schema, lifecycle, lifecycle-event automation
  coverage, valuation, accounting-rule, structured journal-template, registry-validation status,
  validation, taxonomy, admission-policy, and automation-depth metadata as the contract layer.
  Bond rows expose factor and corporate-action drill-through proof, including retained factor
  evidence blockers, while private-credit depth is represented on the canonical `DirectLoan` row
  with commitment, unfunded-commitment, paydown, covenant, obligation, and
  `Meridian.FSharp.DirectLending.Aggregates` rule-kernel evidence requirements. Alternative asset
  rows now declare class-specific retained evidence: structured credit needs trustee/servicer,
  factor, collateral-tape, valuation-source, and cash-remittance support; private fund interests
  need administrator/GP, capital-call, distribution, NAV, and capital-account support; private
  company equity needs cap-table, share-class, financing, valuation/409A, transaction, exit, and
  dividend support; real estate holdings need property-manager, rent-roll, lease, appraisal,
  debt-service, ownership, and SPV support; commitments and guarantees need agreements, draw/usage
  notices, fee/accrual schedules, collateral/covenants, and release/expiry support. Profile-backed
  `CustomAsset` records remain the compatibility fallback when old profile metadata cannot be
  upgraded to one of those first-class rows.
- Asset-specific instrument projection services for bonds, options, equity, futures, FX spot,
  crypto, deposits, certificates of deposit, commodities, swaps, money-market funds, and shared
  Asset Operations read/projection flows are owned by `Meridian.Instruments`. Money-market fund
  reference, liquidity, sweep-profile, family, and rebuild services are also owned there.
  Technical indicator calculation for live and historical market data also lives in
  `Meridian.Instruments.Indicators`, with Application no longer carrying the Skender indicator
  package dependency. Option-chain provider failover, discovery, quote/snapshot caching, and
  summary/status behavior live in `Meridian.Instruments.Options.OptionsChainService`.
  Application composition registers the Instruments services and storage-backed projection stores,
  but application orchestration no longer owns the instrument contract/reference lookup, asset
  operations projection, option-chain query behavior, or MMF reference/liquidity implementations.
- `FundStructure/` - organization, fund, portfolio, account, ledger-group, and cash-flow
  orchestration. The shared `IFundStructureService` contract lives in
  `Meridian.Contracts.Services`; the fund-account traversal query contract also lives there while
  Identity owns the cached traversal implementation for scoped-access and fund-account endpoint
  lineage. The governance shared-data access contract also lives in
  `Meridian.Contracts.Services`; Application keeps the current Security Master, price, and
  backfill accessibility implementation, in-memory/PostgreSQL service implementations, and
  composition wiring. Local JSON and in-memory fund-structure state
  stores live in `Meridian.Storage.FundStructure` instead of Application.
  `FundStructureCommandRules` shares legal-entity normalization, lifecycle-event ordering,
  node-kind resolution, and operating-parent updates between the two command services.
  `FundStructureProjectionContractTests` also exercises legal-entity command behavior against
  both services, using a store double for the PostgreSQL service.
  `FundStructureProjector` owns the pure organization graph, compatibility fund graph,
  advisory, fund operating, and accounting views for both implementations. Services capture
  copied structure collections before asynchronous reads, resolve visible accounts and shared
  metadata, and pass an explicit as-of time to the projector. PostgreSQL tenant scoping stays
  at the service boundary; projection never reads persistence or mutates command state.
  `FundStructureProjectionContractTests` exercises these views, effective windows, enrichment,
  and snapshot isolation across both implementations.
  Organization graph and accounting queries distinguish an omitted organization selector from
  an explicit organization that is unknown, inactive under `ActiveOnly`, or outside its effective
  window. An explicit empty organization/business intersection cannot repopulate descendants
  through account entity references; only accounts already connected to the selected structural
  scope contribute those entity references. Unscoped partial snapshots retain their existing
  behavior; status filtering cannot newly enable the missing-root fallback. Effective-date
  endpoints remain inclusive, including when `ActiveOnly` is false.
  Advisory and fund-operating views apply the same organization status rule: an inactive root
  produces no view under `ActiveOnly`, while historical status remains readable inside its
  effective window when `ActiveOnly` is false.
  Descendant- or ledger-filtered accounting reads return assignments for their selected accounts,
  applicable portfolios, and the account ancestry used by ledger-group precedence. Unrelated
  branch assignments cannot survive an empty selection. These narrowed reads include organization
  and business context only when explicitly selected, avoiding an arbitrary first tenant root.
  Organization/business-only and unscoped reads retain their existing context behavior.
  `LedgerReference` retains the existing portfolio list while narrowing account-linked assignments.
  `FundStructureScopeContractTests` applies the same expectations to both service implementations;
  its PostgreSQL runner uses a store double, separate from database persistence validation and
  the tenant-boundary regressions in `FundStructureTenantScopeTests`.
  `FundStructureScopePostgresTests` migrates real structure/account stores, seeds strict tenant
  ownership, and recreates services for each read. Its coverage includes persisted inactive roots,
  microsecond effective-window boundaries, empty intersections, inherited ledger assignments,
  valid-empty versus unresolved tenant authority, and foreign-owned accounts with visible parents.
  `FundStructureCashFlowReadService` owns shared governance cash-flow orchestration, scope
  resolution, ladders, variance, trend fallback, and optional Security Master projections.
  Both persistence services pass captured structure, authorized accounts, shared metadata, and
  an explicit as-of time; PostgreSQL no longer constructs an in-memory command service to read
  cash flows. Its existing tenant/account visibility filter applies before account history is
  read. Public contracts, currency handling, effective windows, and projection evidence remain
  shared. The reader preserves complete statement revision/sequence authority, admits feed rows
  by their own value date, refuses conflicting statement evidence, and retains unknown current
  cash as unavailable rather than zero. `FundStructureCashFlowContractTests` covers both service implementations alongside
  the existing cash-flow and schedule characterization tests.
  In-memory and PostgreSQL ownership-graph diagnostics share one iterative validator for
  self-links, dangling nodes, and exact cycle participants, avoiding recursion limits and
  implementation drift between persistence lanes.
  Ownership-link policy validation is owned by `Meridian.Entities.FundStructure` and prevents
  invalid setup graphs by blocking self-parenting, active cycles, incompatible relationship types,
  overlapping primary links, invalid percentage ownership, sibling percentage over-allocation, and
  invalid effective windows before create, amend, expire, or replacement graph mutations are
  persisted. Ledger mapping workbench projection also lives in
  `Meridian.Entities.FundStructure` and consumes `LedgerGroupingRules` for ledger-group assignment
  normalization and resolution before falling back to account ledger references.
- Identity integration - application composition wires the Identity-owned
  `FundStructureAccessScopeLineageProvider` against the shared fund-structure service contract.
  Scoped access assignments, auth role and permission contracts, user profiles, login sessions,
  auth-mode resolution, role-profile persistence, local JSON storage, and Postgres-backed scoped
  access persistence are owned by the Identity design module rather than the application layer.
- Environment Design integration - application composition registers the Workflow-owned
  `EnvironmentDesignerService` through `Meridian.Contracts.Services` interfaces. Lane defaults
  normalize legacy `Research`, `Data Operations`, and `Governance` workspace/page tags into the
  canonical operator roots (`Strategy`, `Data`, and `Accounting`) while validation accepts the full
  design-document root set: `Trading`, `Portfolio`, `Accounting`, `Reporting`, `Strategy`, `Data`,
  and `Settings`.
- `Scheduling/` - Application-owned backfill schedule managers and scheduled backfill execution
  coordination. The general operational scheduler implementation lives in
  `Meridian.Platform.Scheduling`, the US-market `TradingCalendar` implementation also lives in
  `Meridian.Platform.Scheduling`, and the scheduler/trading-calendar contracts live in
  `Meridian.Contracts.Services`.
- Portfolio Records integration - account query/management ports, internal account balance
  snapshots, statement intake, account readiness, provider-link history, reconciliation runs, and
  margin snapshots now live in `Meridian.PortfolioRecords`. Application composition registers those
  account-record services while orchestration consumers use the PortfolioRecords contracts.
- `Services/` - application use cases and orchestration services. Cross-domain trading-calendar
  status is provided by `Meridian.Platform.Scheduling.TradingCalendar` instead of an
  Application-owned service, and deployment/startup mode decisions use
  Platform-owned runtime helpers including `DeploymentContext` and
  `Meridian.Platform.Runtime.CliModeResolver` instead of Application-local runtime policy.
  Connectivity diagnostics and startup summaries use Platform runtime display helpers rather than
  Application-local display primitives. Runtime colocation profile activation is provided by
  `Meridian.Platform.Performance.CoLocationProfileActivator`. Application startup composition owns
  the host-side lifecycle state machine, readiness checks, shutdown stage coordination, supervisor
  named-pipe bridge, and participant ordering. Shared DTOs remain in Contracts and the installed
  process/database owner remains the Lifecycle Supervisor. Diagnostic bundle generation lives in
  `Meridian.Platform.Diagnostics`; Application composition and endpoints consume it with Core-owned
  redaction/masking helpers, Platform-owned error tracking, and friendly error formatting rather
  than Application-local utility services. Sample market-event
  generation is registered outside Production from
  `Meridian.DataIntegration.Testing.SampleDataGenerator`; packaged production composition omits the
  fixture generator entirely. Canonical
  symbol resolution is registered from `Meridian.Storage.Services.CanonicalSymbolRegistry`.
  API documentation model generation is registered from
  `Meridian.Platform.ApiDocumentation.ApiDocumentationService`.
  Historical market-data JSONL query and bar aggregation is registered from
  `Meridian.DataIntegration.Historical.HistoricalDataQueryService`.
  Reconciliation governance exception classification now lives in
  `Meridian.Strategies.Services.GovernanceExceptionService`. Report-pack generation and NAV
  attribution live in `Meridian.Reporting` rather than Application-local services.
- `Monitoring/` - application monitoring adapters and status server support. `PrometheusMetrics`
  also exports, on the scrape, pipeline backlog and consumer health (`mdc_pipeline_*`), backfill
  run outcomes (`mdc_backfill_*`; each run counts into its own `RunScopedEventMetrics`) and
  data-root disk space (`mdc_disk_*`); `ErrorLogRecorder` feeds `/api/errors` from Error/Fatal
  log events. `ServiceObjectiveMonitor` judges the service objectives from the same process metrics
  every 30 seconds and publishes alerts for `/api/health/events` and `/api/health/objectives`.
  `QualityMonitoringPublisher` also feeds the composition's `ProviderLatencyService`
  from one in sixteen timed trade/quote samples, on its consumer task rather than the publish
  path. The same samples fill `mdc_provider_receive_lag_seconds`, and samples it had to skip count in
  `mdc_quality_samples_dropped_total`. `CompositeDataQualityReadService` refreshes the stored-file
  report in the background and serves the previous one meanwhile; only the first caller waits. Without streaming failover, `CollectorModeRunner` feeds a `ConnectionHealthMonitor` from
  the client's transport diagnostics through `ConnectionDiagnosticsHealthFeed` (only for clients
  that report a real lifecycle) and, with or without failover, publishes the monitor through
  `ConnectionHealthRegistry`. Shared pipeline
  composition records live price/order-book ingress in `DataFreshnessSlaMonitor`, independent of
  storage acceptance and the bounded quality-sample queue. Configured enabled symbols start with
  one freshness threshold of grace; missing first events then violate the SLA. Subscription
  hot reload synchronizes the monitored scope, so removed symbols and late callbacks cannot
  recreate alerts. Its periodic snapshots update the Prometheus SLA instruments even when feeds
  stall; market closure suppresses active violations.
  The default
  static-backed implementation of the contracts-owned event metrics interface lives in
  `Meridian.Platform.Tracing`. Stored
  market-event schema compatibility checks, clock-skew estimation, spread monitoring, data-loss
  accounting, connection-health monitoring, connection-status notification, provider latency
  histograms, provider metrics status snapshots, provider degradation scoring/config/calibration records, market-data validators, and
  data-quality analyzers live in `Meridian.DataIntegration.Monitoring`. Runtime circuit-breaker
  status dashboards, pipeline backpressure alerting, alert dispatch, SLO
  definitions, and alert-runbook registries live in `Meridian.Platform.Monitoring`; shared alert and connection-health contracts live
  in `Meridian.Core.Monitoring`; runtime error ring-buffer diagnostics and system-health snapshots
  live in `Meridian.Platform.Diagnostics`.
  Named HTTP circuit breakers resolve their transition callback and policy from the owning
  service provider. Status tracking requires no post-build router initialization; independent
  hosts retain separate breaker state and dashboards, including when built from the same
  service registrations.
- `Http/` - core host-facing runtime services such as `ConfigStore` and status response
  generation. ASP.NET endpoint adapter extensions for packaging, archive maintenance, and
  data-quality monitoring live in `Meridian.Ui.Shared.Endpoints`. `BackfillCoordinator` lives
  in `Backfill/` alongside the rest of the backfill pipeline.
- `Composition/` - application feature registration and service wiring. `StartupRefusedException`
  is the shared contract for a guard that has decided a composition must not run at all, as distinct
  from a component that failed to start. Hosts routinely tolerate the latter -- a projection or
  outbox pump that cannot reach its database is a degraded feature, not a reason to take the
  application down -- so a governance refusal raised as a bare `InvalidOperationException` is
  indistinguishable from it and gets swallowed by the same tolerance. `ProductionRegistrationGuardService`
  and `ProductionServiceRegistrationPolicy` raise this type for every ADR-019 refusal, including the
  unconstructible-factory case found during final-graph validation and the platform fail-closed: a
  production composition, or a packaged/customer `LocalWorkstation` composition (the shipped
  topology), on a non-Windows host is refused by the descriptor-only half with a diagnostic
  naming the posture, the detected OS and architecture, and the platform-bound bindings (`dpapi-current-user`
  to `local-aes-gcm` vault protection, the lifecycle protected secret store) that would otherwise
  silently degrade. Architecture and Windows version are reported, not refused (PRD-014 certifies x64 and ARM64; the
  Windows 11 row is enforced by the installer lane, not this guard). Tests pin the platform through the
  internal `DeclareMeridianHostPlatform` declaration. It derives from
  `InvalidOperationException`, so existing catches and assertions naming that type keep matching; the
  added type only lets a host that wants to escalate do so. Hosts decide through
  `Meridian.Ui.Shared.Services.HostStartupEscalation.IsRefusal`.
  `IStartupRefusalGuard` marks the hosted services that can raise such a refusal cheaply, so a host
  with a UI can decide those refusals before it shows anything without also waiting on the ordinary
  hosted services registered beside them -- `IHost.StartAsync` returns only when all of them have
  started, and one reading a slow data root would otherwise gate the shell. Implementations must be
  safe to run twice, because such a host still starts them again as ordinary hosted services, and
  must answer without unbounded work, because they run with nothing on screen.
  `ProductionRegistrationGuardService` is deliberately **not** marked: in a production composition it
  resolves closed factory registrations across singleton, scoped and transient lifetimes and explicit
  service keys. The unlabeled local-workstation posture performs the same runtime check for durable
  store contracts; an explicitly pinned simulated/seeded provenance retains its labeled development
  behavior. Validation uses an asynchronous scope so scoped/transient resources are released on
  success, refusal and cancellation without disposing host-owned singletons. Wildcard keyed factories
  are refused because their possible runtime keys cannot be exhaustively checked; null factory results
  also refuse startup. Eager validation of that size belongs behind a visible shell, so it stays an ordinary hosted service
  running first in the chain. Its descriptor-only half is marked, as
  `StaticProductionRegistrationGuardService`, which `AddProductionRegistrationGuard` registers
  alongside it: `ProductionServiceRegistrationPolicy` performs no resolution at all, so that half
  satisfies the "answer without unbounded work" requirement, and leaving it behind the shell meant a
  statically prohibited production graph stayed interactive until hosted-service startup refused it.
  The two overlap on purpose, so a host that does not pre-run the guards is covered by the same rules. `Meridian.Ui.Shared.Services.StartupRefusalPreflight` runs the marked
  ones, and reports a guard that *fails* as a refusal as well: a guard that cannot determine whether
  the composition is safe has not said that it is, and the ordinary hosted-service tolerance would
  otherwise let the rejected posture serve.
  Headless collector, backfill, ETL, and utility profiles build and start a Generic Host so the
  final production-registration guard, database initialization, coordination, and other registered
  hosted services enter the normal start/stop lifecycle. The guard starts first, database
  initialization for Ledger, Security Master, Direct Lending, Asset Operations, Fund Accounts,
  Fund Structure, Banking, and Money Market follows before background workers start, and host
  disposal stops hosted services before flushing the event pipeline. Desktop child composition
  keeps the same final guard and child-local storage/symbol initialization, while delegating
  process-wide coordinator and accounting-worker ownership to its parent WebApplication to avoid
  duplicates. One-shot ETL hosts likewise retain guard and local initialization without activating
  unrelated polling, reconciliation, or daily-accrual workers.
  Backfill mode uses one backfill-profile host for both its pipeline and providers.
  `StorageFeatureRegistration` keeps production-safe governance composition explicit: production
  startup requires `MERIDIAN_DATABASE_URL` (or the per-domain
  `MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING` and `MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING`)
  so fund account and fund structure workflows use persistence-backed services.
  `MeridianDatabaseEnvironment.ApplyUnifiedDatabaseUrl` (in `Meridian.Storage`) propagates
  `MERIDIAN_DATABASE_URL` into every unset per-domain connection-string variable at composition
  time; `PersistenceConfigurationStatus.Evaluate` reports the resulting NONE/PARTIAL/CONFIGURED
  posture for status endpoints and readiness checks. Local/dev launcher flows may set
  `MERIDIAN_USE_INMEMORY_GOVERNANCE=true` only with a non-production environment. Placeholder
  projection-reconciliation jobs are also omitted from production composition until real domain
  reconcilers replace them; production startup does not report a no-op comparison as assurance.
  `ProviderFeatureRegistration` supplies a non-secret empty `IConfiguration` fallback before
  registering provider adapters, preserving host-provided configuration when present while keeping
  credential-gated data providers resolvable in composition slices.

## Important workflows

`Accounting/AccountOpening/AccountOpeningService` starts one account's books (`W15-BOOKS-001`). It compares an
accepted statement with a retained lot file, names every difference, and posts exactly the reviewed cash and lots
through `ILedgerAccountOpeningStore`. `PostedAccountOpeningReader` reads a posted opening back from its journals.

`Accounting/StatementTrades/StatementTradeService` posts the purchases and sales of accepted statements.
`StatementTradePlanner` decides in date order which trades can post, which lots a sale takes and why a trade waits.
`StatementTradeLedger` in `Meridian.FinancialOperations` owns the matching to posted journals and order fills, which
the period close reads too. Operators use [Purchases and sales](../../docs/operators/statement-trades.md).

`HistoricalBackfillService.ReconcilePolygonMinutesAsync` compares a bounded equity session to
unadjusted provider acquisition evidence and retains a digest-addressed report. It never promotes
a disagreement to approved financial data. The monitoring path uses effective decimal volume and
does not treat sparse sequences or exchange-local IDs as consecutive counters.

The ingestion pipeline stamps an unstamped streaming aggregate once before WAL admission.
`PersistentDedupLedger` reserves the window and content revision together, including the native
publication token when present. An old window-only key cannot certify new content. Recovery uses
the same key as first delivery. Historical receipts retain their established batch and row identity.

`DatabaseStartupPlan` is the shared, sequential migration plan consumed by executable hosts and
`UiServer`. Each existing `*Startup` owner declares its initializer and prerequisite in
`DatabaseStartupStep`; `AddDatabaseStartupPlan` registers the eight core participants without
opening a database. The final graph rejects duplicate identifiers, missing prerequisites and cycles
before any initializer runs. Failures and cancellation stop the plan before later participants.
The existing Ledger → Security Master → Direct Lending → Asset Operations → Fund Accounts →
Fund Structure → Banking → Money Market sequence remains intact. Headless hosts run the plan after
the production guard and before tenant cutover/background work; desktop children leave migration
ownership to their parent. Workstation reporting readiness remains a subsequent host-owned step.
`DatabaseStartupPlanTests`, `HostStartupLifecycleTests`, and
`SupportedPostureStartupIntegrationTests` cover the plan and both executable entry paths.

### Market-data feature composition

`ServiceCompositionRoot.AddMarketDataServices` uses one ordered feature plan pairing each
registration module with its `CompositionOptions` activation predicate. Add a feature in that
plan rather than maintaining a separate invocation list. Configuration, coordination, storage,
and ledger stay unconditional; provider routing shares the provider flag. Preserve prerequisite
ordering and keep canonicalization after pipeline registration. Custom flag combinations retain
their existing behavior; this plan does not infer or enable additional features. Production
registration validation and the final-graph startup guard still run after feature registration.

Use this module when changing command behavior, workflow orchestration, feature registration, or
application service contracts consumed by host and UI surfaces.

Quick setup and quickstart publish configuration through the synchronous `AtomicFileWriter`,
preserving their existing paths, JSON format, and backup behavior. Readers holding an open
snapshot continue to see the previous complete file during replacement.

Portfolio imports parse Alpaca's decimal strings using invariant culture and explicit sign/decimal
styles, and dispose HTTP responses on success and failure. Missing quantities still default to
zero, malformed quantities fail the import, and missing or malformed optional amounts remain null.
Caller cancellation propagates through imports, symbol discovery and webhook delivery rather than
being reported as a provider failure. Provider timeouts without caller cancellation retain their
ordinary failure/fallback behavior. A summary with no enabled webhooks reports failure and does
not raise the success event.

Symbol search and detail caches each retain at most 1,024 entries. They prune expired entries on
reads and writes, evict the oldest write at capacity, and measure absolute expiry with a monotonic
clock. A read does not extend the existing five-minute search or thirty-minute detail lifetime.

Subscription schedule mutations serialize candidate snapshots and publish them in memory only
after atomic persistence succeeds. Failed or cancelled saves propagate to callers and preserve
the prior published state. Execution admission is per schedule: overlapping timer/manual requests
share the running execution, while different schedules can run independently. Cancelling a joined
manual caller cancels its wait; the original request and service lifetime own the execution token.
Shutdown prevents further admission, cancels and joins all admitted executions, and waits for
an already-admitted persistence operation. These controls are local to one service instance;
they do not add cross-process execution leases or persist execution history across restarts.

`ApplicationLifecycleCoordinator` routes POSIX SIGTERM through the same cooperative stop-work,
drain, and flush lifecycle as external cancellation. This lets `dotnet watch` restart the host
without leaving its listener behind. The signal registration is disposed with the coordinator;
Windows retains the existing console-cancellation path. Signal callback coverage lives in
`tests/Meridian.Lifecycle.Tests/ApplicationLifecycleCoordinatorTests.cs`.

Shared host composition registers the Platform tracing provider only when `AppConfig.Tracing.Enabled`
or the legacy code option `CompositionOptions.EnableOpenTelemetry` explicitly opts in. Registration
is idempotent, and a desktop child graph reuses its parent host's ownership. `PipelineFeatureRegistration`
selects traced metrics for `EnableOpenTelemetry`; that compatibility option also registers one
host-owned `Meridian.Pipeline` meter provider with the explicitly selected console/OTLP exporters.
`Tracing.Enabled` alone does not add pipeline metrics instrumentation. The event pipeline preserves each producer context across
queueing and storage; mixed-producer batches link the other contexts while each event retains its own
parent. Each consumer reuses batch-link scratch collections to avoid steady-state link-construction
allocations. Processing and storage failures retain error/exception evidence on the affected spans.
See [Distributed Tracing Operations](../../docs/operators/distributed-tracing.md) for exporter setup
and stop/disposal semantics.

Host startup and mode runners preserve one owner for every started resource. Database
initialization is asynchronous and cancellation-aware; failed UI starts still stop and dispose the
created server, and an internally owned lifecycle coordinator is released for failures anywhere
after ownership begins, including service registration before `WebApplication.Build`; collector
failover setup disposes every partially created provider and initializes coordinator state from the
provider actually selected for startup; and backfill mode disposes either the composite provider or
each directly owned provider after the run. Normal Generic Host disposal attempts stop, pipeline
flush, and host disposal even when an earlier stage fails, then surfaces the original failure, a
truthful timeout, or an aggregate of multiple cleanup failures. Failed-start cleanup remains
best-effort so it cannot replace the original startup exception.
`DualPathEventPipeline` closes admission before shutdown, exposes an explicit bounded stop outcome,
serializes concurrent writers at each SPSC producer boundary, waits for admitted publishers, and
reports publication faults or unflushed events rather than silently treating a partial slow-path
batch as drained. When a bounded stop cannot quiesce, callers can explicitly await terminal cleanup
before disposing the caller-owned slow path.

Canonical symbol seed migrations use the additive atomic-migration capability exposed by Storage.
The application migration coordinator submits the complete batch and durable marker together and
fails closed when a registry does not provide that capability; it no longer publishes per-symbol
progress that could survive a later conflict or cancellation.

Application consumes coordination through the shared contract ports and module-owned
implementations. Lease, leadership, scheduled-work ownership, subscription ownership, lease-record,
and coordination snapshot contracts live in `Meridian.Contracts.Coordination`; lease renewal,
cluster coordinator election, split-brain detection, scheduled-work ownership, and subscription
ownership services live in `Meridian.Platform.Coordination`; shared-storage lease persistence lives
in `Meridian.Storage.Coordination`. Application should wire and orchestrate those services rather
than owning cluster coordination primitives.

Application command handlers adapt design-module services to CLI flags. For example, `--selftest`
invokes the Data Integration-owned depth-buffer self-test runner instead of owning provider stream
validation logic in Application.

The interactive configuration wizard presents historical analysis and backtesting as the canonical
`Strategy` use case while retaining the older `Research` enum member only as a compatibility alias.
Backtest Studio run orchestration records accepted and terminal runs through the shared
`StrategyRunEntry` lineage model: `StrategyId`, `StrategyName`, run id, engine, dataset/feed
references, parameter set, sweep id, and canonical sweep-definition hash stay with the run evidence.
Studio run request, handle, status, engine contracts, and preflight trust-gate implementation now
live in `Meridian.Backtesting`; the shared Security Master validation gate abstraction lives in
`Meridian.Contracts.Services` while Application continues to provide the concrete Security Master
gate implementation and snapshot persistence.
Keep W6-BTSTUDIO-001 acceptance criteria in roadmap exit criteria and verify this lane with
`BacktestStudioRunOrchestratorTests` when changing backtesting evidence behavior.

Security Master amend and deactivate are refused when re-serializing the record would silently
rewrite it: an asset class, equity classification, CustomAsset envelope, or declared discriminant
value this node cannot round-trip — including a discriminant the codec cannot see at all, whether
because it is stored as the wrong JSON kind or under a case-variant key (every read is ordinal, so
`ExerciseStyle` is not `exerciseStyle`; the variant is refused whether or not the canonical key sits
beside it, because a readable canonical value only means the record loads while the variant is
dropped without trace) — and, for bonds, coupon structure the canonical codec does
not read. `ToBondCouponStructure` reads the flat companions (`couponRate`, `floatingIndex`, `spreadBps`, cap/floor,
`stepSchedule`, the inflation triple, `dayCount`) ONE COUPON ARM AT A TIME, so a populated companion
is lost whenever the arm the record resolves to does not read it — a `floatingIndex` beside
`couponType: "Fixed"` as surely as one with no `couponType` at all — and so are legacy nested
`coupon` members whose flat counterpart is missing or undecodable. The same check runs against the
SUBMITTED document on an amendment, so a repair cannot drop the economics it was sent to preserve.
Reads stay tolerant throughout; only the write is refused, so such a record stays readable and
reportable. **The refusal has one exit, and operators need it:** an amendment whose
`AssetSpecificTermsPatch` settles the offending field itself — naming a declared value, or, for an
optional discriminant the codec CLEARS rather than substitutes (`exerciseStyle`, `classification`,
but never `couponType`, whose absent read is `Fixed`), an explicit `null`. The value it names must
also OWN any dependent blocks the document still carries: `preferredTerms` under a `classification`
of `Common` is read by nothing and re-emitted as null, so that repair would delete the block it was
sent to preserve. The patch replaces the
kind wholesale, so it must be a COMPLETE asset-terms document — every field it omits is dropped with
the misread. A deactivation cannot carry a patch, so a frozen record is repaired first and
deactivated second. Unlike an unrecognized asset class, an undeclared `couponType` names no other
node that could apply the change, so without that exit the row would be permanently unamendable.
Verify this lane with `SecurityMasterServiceSnapshotTests` and
`SecurityAssetTermsSchemaRoundTripTests`.

Terms a class reads but does not yet write (ADR-024, readable before writable) follow the mapping's
mode. `SecurityMasterMapping.ToSecurityKind` passes its mode to the terms-version guard: in Write
mode (every create, amend, import, term-block amend and approved field-edit merge) a payload stamped
above the class's write version is refused with a reason naming the class, the stamp and the versions
this node reads and writes, and one populating a term introduced above it with a reason naming the
term, the class, the term's version and the write version; in Read mode such a term is decoded once the payload's
own stamp reaches its version, and a profile envelope decodes none. The mapping, the schema-terms
validator and the cash-flow engine decide this through one predicate,
`SecurityVersionedTerms.Decoding`. The mapping and the engine also read the block through one
shared reader; the validator reads none of its members and checks the container only as a schema
field, by its JSON type. The
`callSchedule` and `putSchedule` readers are tolerant: they keep stored order, drop an entry that is
not an object or lacks a parseable date (`callDate`, `putDate`), and read any other member that does
not parse as unset. Deactivate and
patch-less amend re-serialize a row stamped above the write version only when the re-serialized terms
reproduce its versioned content up to the row's own stamp (`SecurityAssetTermsSchema.NormalizedTermsAbove`);
otherwise they are refused before anything is appended, so any content those readers drop blocks the
write instead of vanishing (an array element with no non-null content, such as a `null` or an
all-null entry, is compacted away). A term introduced above the row's stamp is an undeclared key of
that row, which the decode and validator gates already ignore, and is dropped as a node that reads
no further would drop it. The workbench refuses a field or profile-field edit at
submission when the record's or the edited terms are readable but not writable, including a root edit
of a profile envelope stamped above the write version, so it does not stage a draft the merge would
refuse for that reason, and the schema-terms validator checks a versioned field only when the payload's stamp reaches it.
Element conventions are enforced on write only for array terms the class writes (`WritableFields`),
and never on an array introduced above version 1 inside a profile envelope.

The file-based Security Master bulk ingest (`--security-master-ingest <file.csv|file.json>`) is
fail-closed on caller identity: the import runs only when a registered
`ISecurityMasterCliImportAuthority` resolves a validated operator or workload actor for the
`importedBy` stamp, and otherwise refuses with `AuthenticationFailed` before the file is read.
Command-line text and the ambient OS username are not authentication evidence — the former
`--imported-by`/OS-username/`"meridian-cli"` fallback chain no longer exists — and no default
authority implementation is registered, so in stock compositions the CLI file path is disabled and
bulk imports go through the authenticated workstation/API import instead. The
provider ingests dispatch before this guard. `--provider edgar` needs the same authority for any run that
writes. `--provider polygon` and `--provider nasdaq-trader` need it only under the Institutional governance
profile and otherwise keep their provider attribution, as `--provider corporate-actions` does. Verify this
lane with `SecurityMasterCommandsEdgarTests` and `GovernedIngestCreationTests`.

Identity-only CSV imports require `Ticker`, `Name`, `AssetClass`, and an explicit instrument
`Currency` on every data row. Producers that omitted the currency must supply it before retrying.
For example, a JPY-denominated equity needs `JPY` even when the reporting book uses USD. Existing
security revisions retain their recorded currency. Use the normal correction workflow when
source evidence establishes that a historical record needs review.

Plan the file with `POST /api/security-master/import/plan`. Use `sourceRowKind` and each
`sourceRowNumber` to locate the original physical CSV line or JSON array item, counting from one.
The existing `rowIndex` numbers classified rows from zero. `parseRefusals` locates rejected rows,
and `parseErrors` retains the text diagnostics. With `stageDrafts=true`, eligible create rows can
become governed drafts. A row missing its currency cannot reach that stage.

For a completed direct import, processed rows equal imported plus skipped plus failed. Blank CSV
lines and the header contribute no rows. A file-level refusal, such as unreadable JSON, has
`fileError` and zero counted rows. A valid empty JSON array completes with zero rows.
A partially successful import may already have created securities. Review the failed source rows
and available identity matches before resubmitting. Cancellation is not a completed batch receipt.

Security Master canonical writes run under `ISecurityMasterCanonicalWriteScope`. With the
PostgreSQL scope registered, create, amend and deactivate append the event, upsert the projection
and record canonical field attribution in one transaction; a failed attribution rolls back the
event, the projection and the identifier revisions the projection appended (migration 062). Storage
composition registers `ISecurityIdentifierHistoryStore` for recorded identifier-history reads. Workbench restorations mark `RestoresPriorDecision`, the only override
decision exempt from independent review. `FaceValueLotExtensions.ToLedgerTaxLot` emits `FaceValue`
lots with multiplier 100. Writes reject non-canonical values for typed term conventions
(day count, settlement method, option right).

`SecurityMasterCashFlowService` projects floating legs from an `ISecurityForwardCurveProvider` when
one is registered: each future reset reads the index curve at its accrual start, the period already
reset keeps the retained fixing, and each leg schedule records its `RateSource`. Without a curve,
legs stay flat forward. The registered provider is `SecurityMaster/Curves/StoredSecurityForwardCurveProvider`,
which reads the one stored Forward definition for the index (trimmed, ignoring case) at its latest
version dated on or before the projection date and carries the curve key, version and hash prefix
into `RateSource`; several definitions for one index are logged and leave the leg flat forward.
`GetProjectionAsOfAsync` projects as of a requested date and reads curves as of that date;
`GetProjectionAsync` is that method at `UtcNow`, so existing callers are unchanged.
A stored leg or reset schedule that cannot be read returns a blocked projection with code
`InvalidEconomicSchedule` and the failing path, including when only an earlier term period is malformed.
With an explicit knowledge cutoff, the security valuation dispatcher selects the governing
ADR-034 revision at the economic instant and includes its stream version and recording time
in the result. Multiple governing periods block historical DCF because its projection uses one
snapshot. See [historical instrument terms](../../docs/domain/market-curve.md#historical-instrument-terms-in-security-valuation).

`SecurityMaster/Valuation/` holds the valuation seam: `SecurityValuationService` loads the security
and dispatches to the registered `ISecurityValuationModel` whose kind the request names or the
catalog's `DefaultValuationModel` declares; `QuotedPriceValuationModel` composes the golden-copy
as-of read (retaining a selection receipt, as that read does), reports its staleness verdict as a
diagnostic and picks the market-value function by the price's quote unit, scaling a percent-of-par
quote by the same opening outstanding principal used by calculated cash flows. Dirty quotations
block with `PriceBasisRequiresNormalization` until settlement-aware clean/dirty normalization is
reviewed. Option and warrant quantities are scaled by their contract multiplier; a missing multiplier,
a daily-margined future and a stated quote currency other than the security's are typed blockers
(`GBX` on a GBP security converts at 100 to 1). Dated factors include only payments through their evidence date; later contractual payments completed before
the valuation date reduce the balance. Without an applicable factor, all completed in-window
contractual principal payments reduce it; an undated scalar is assumed current and is not reduced
twice. Payments on the valuation date remain payable, and a future-dated scalar does not apply yet.
Quotations retain decimal factor precision until holding valuation; calculated schedules keep their
existing four-place cash rounding.
`DiscountedCashFlowValuationModel` discounts
the base-scenario projection as of the valuation date on a stored Discount curve (pinned on the
request by id and optionally by version id, or the one definition in the security's currency),
refuses to extrapolate past the curve, quotes face-value lots per 100 of the outstanding face the
projection repays from the valuation date, reports the oldest of the discount and forward curves'
as-of dates as `ObservedAsOf`, reports a stale or undated cash-flow source and a pinned version
dated after the valuation date or recorded after the knowledge cutoff as diagnostics, and names the
curve version, hash, forward provenance and terms version in its inputs. For a schedule generated
from declared conventions it also names the kernel and declared-mapping versions and each calendar
with its content hash (`ScheduleKernel`, `DeclaredScheduleMapping`, `BusinessDayCalendar`), and
reports each coverage gap as a `CalendarCoverageGap` diagnostic. Market values use the F#
`SecurityCalculations` functions, with the paydown factor applied once.
`SecurityMasterService.AmendTermBlockAsync` replaces one registry-declared nested term
block (preferred terms, step and principal schedules, swap legs) through the normal amend path and
records `TermBlockAmended`. A block the class only reads (`scheduleConventions`, `callSchedule`,
`putSchedule`) is refused with the not-yet-writable reason.

`SecurityMasterCashFlowService` follows a record's declared `scheduleConventions` block (ADR-025).
After the unsupported-class and missing-maturity checks, and before the legacy issue-date fallback,
it resolves `Meridian.Contracts.SecurityMaster.ScheduleSpecFactory.Resolve` with the node's
`IBusinessDayCalendarSource`. The exact legacy six-argument constructor remains available to compiled
hosts; the calendar-aware overload requires the source first, avoiding ambiguity in legacy positional
null calls. Dependency injection selects that seven-argument overload when a source is registered.
A refusal blocks the projection with its reason. A record that
declares nothing takes every legacy step unchanged, except that a Bond, CertificateOfDeposit,
StructuredCredit or Swap row stamped outside 1 to its class's `ReadsTermsThrough` is refused with
the read guard's reason whether or not it carries a block. A declaring record branches before the
legacy coupon walk into `BuildDeclaredProjection`
(`SecurityMasterCashFlowService.DeclaredConventions.cs`): the kernel's periods dated on their
payment dates (those paying before the projection's as-of date dropped), interest over adjusted
accrual dates through `ScheduleDayCount`, the declared coupon unit and cash basis, the legacy
bullet, sinker and asserted-bullet principal rules, a block for contractual principal schedules, and
`ScheduleEvidence`. Coverage gaps are logged at Debug and never block.
`StructuredCashFlowLedgerGate` refuses any projection that carries `ScheduleEvidence`, after its own
`BlockedReason`. No write path can store a declaring block before increment 5b-2, so this branch is
dormant in production. Verify
this lane with the declared-conventions partial of `SecurityMasterCashFlowServiceTests`,
`ScheduleSpecFactoryTests` and `SecurityMasterCashFlowProjectionShapeTests`.

Rate units (review D10, slice 4, 2026-11-04): `SecurityMasterCashFlowService` (legacy coupon walk,
legacy leg walk, declared projection and declared floating bond leg) and
`ContractualCashFlowPreviewService` read every coupon, fixed-leg rate, fixing, cap, floor and step
rate through `Meridian.Contracts.SecurityMaster.RateUnitNormalizer`. The retired heuristic read a
value at or below 1 as a fraction and divided anything larger by 100. A rate with no declared unit
(no `couponRateUnit` and no field default in `SecurityRateFieldUnits`) now blocks: the projection
carries a `BlockedReason` quoting the raw value, and the preview returns a `RateUnitUndeclared`
blocker (`RateOutsideDeclaredRange` for a declared value outside the field's range or sign policy).
Zero needs no unit, forward-curve rates stay fractions, and `*Bps` spreads stay basis points. The
undeclared-legacy policy is decided (D3, 2026-11-05: undeclared non-zero rates block); swap legs
cannot declare a per-leg unit yet, so their non-zero rates block too. Verify with
`DeclaredRateUnitParityTests`, `RateUnitNormalizerTests` and the cash-flow suites.

`AddSecurityMasterTermsCapability(services, dataRoot)` (in `Meridian.Application.Composition`)
registers `FileBusinessDayCalendarSource` over `<dataRoot>/calendars` with `TryAddSingleton` and
the internal `SecurityMasterTermsCapabilityHostedService`. `StorageFeatureRegistration` calls it
over `StorageOptions.RootPath`; the WPF desktop calls it from its own composition root. At host
start the hosted service loads the calendars and logs one Information line, "Security Master terms
capability: declared mapping {DeclaredMappingVersion}, schedule kernel {KernelVersion}, terms
versions {TermsVersions}, business-day calendars {CalendarCount}: {Calendars}", so every node's
build and calendar set are visible without a projection request (the rollout inventory in
`docs/operators/security-master-terms-contract-rollout.md`). A `HostStartup` graph logs through
Serilog, whose file sink writes `<dataRoot>/_logs/meridian-<yyyyMMdd>.log`. `UiServer` keeps its
default providers' Warning minimum, unless a configured `Logging` level lowers it (the container
deployments set `Logging__LogLevel__Default`, and the default console provider then repeats these
lines beside Serilog's console sink), and sends only the hosted service's and the calendar source's
categories (`UiServer.StartupInventoryLogCategories`) to that Serilog logger, from Information, so a
workstation-mode host writes these lines to the same file. Verify it with
`SecurityMasterTermsCapabilityStartupTests`, `BusinessDayCalendarSourceCompositionTests` and
`UiServerLoggingTests`.

`SecurityMasterTermsCapabilityVerifier` throws `SecurityMasterTermsCapabilityRefusedException`, a
`StartupRefusedException`, at each of its refusal sites, with its fail-closed semantics unchanged:
startup refuses as before, and a refused request answers 503 through the shared API exception
handler. Besides canonical creates, amendments and deactivations, the verifier gates
`SecurityMasterRebuildOrchestrator` before the warm persist, each replayed batch and the upserts
of a scoped asset-class rebuild (built by `UflProjectionRebuilder`), the direct-lending Asset Operations publication in
`PostgresDirectLendingCommandService`, whose refusal fails the outbox delivery so it retries, and,
through `LedgerFeatureRegistration`, new amortization batches in Financial Operations. An omitted
rebuild verifier falls back to the options-built one, as `SecurityMasterService` does; the
direct-lending and amortization gates are ungated when no verifier is registered. Verify it with
`SecurityMasterRebuildCapabilityFloorTests`, the `CapabilityFloor` partial of
`PostgresDirectLendingCommandServiceTests` and `LedgerFeatureRegistrationCapabilityFloorTests`
(`docs/operators/security-master-terms-contract-rollout.md`).

## API contract notes

- Instruments-owned options-chain provider IDs are normalized with trim plus invariant lowercase
  before deduplication, health lookup, fallback detection, logging, and metrics.
- `ExecutionSimulationOrchestrator` backs the `--simulate-execution` CLI path and now emits
  inferred queue diagnostics, confidence grade, warnings, fill-rate, average-slippage placeholder,
  and `isInferred` labels in simulation artifacts. This is a baseline L3-style inference path, not
  exchange-grade per-order L3 replay.

## Audit hardening (2026-11)

- **Backfill cancellation.** `HistoricalBackfillService` and `CrossSourceBackfillReconciliationService` rethrow `OperationCanceledException` only for caller cancellation. A provider timeout is recorded as a per-symbol or per-provider failure.
- **Help text.** `HelpCommand` cites only repository paths that exist, which `HelpCommandTests.HelpText_CitedRepositoryPaths_AllExist` enforces.
- **Daily accruals (in-memory service).** Interest and commitment fee are rounded to cents, half away from zero, and the fee runs on the undrawn commitment, exactly as the F# servicing aggregate (Postgres path) posts them. Previously the in-memory lane kept unrounded amounts. `DirectLendingAccrualParityTests` pins both lanes together across day counts and a leap-year boundary.
  A retry with the same command identity and accrual date returns the retained accrual entry; a
  different request using that identity is rejected without another accrual.
- **Manual payment breakdowns (in-memory service).** `DirectLendingServiceSupport.ResolveMixedPayment` applies the same owed-balance cap as the F# servicing aggregate, so both service implementations allocate identically. Excess is reported as `UnappliedAmount` (see `PRD-115` for term-driven handling).
- **Direct lending missing resources.** Nullable terms, servicing, lifecycle, and journal-posting
  service methods return `null` when the requested loan or journal is absent in either backend;
  validation and conflict errors still throw. The durable command service retains its structured
  `NotFound` result. Reconciliation retains its exception-based missing-loan contract.
- **Loan amendment dates.** An amendment request has no business effective date, so new amendment
  events retain a null effective date and their actual recorded timestamp in both backends. Previously
  recorded events are not rewritten; the origination date is not inferred as an amendment date.
- **Loan principal allocation.** Local servicing and event rebuilds use the same earliest-drawdown-first
  lot reduction; the durable aggregate also orders drawdown lots by drawdown date.
- **Loan payment retries.** Drawdown, principal-payment, and mixed-payment command retries match
  their retained request before applying effects again. Mixed-payment events now retain the requested
  breakdown and external reference. Unapplied-cash application events retain the requested breakdown
  separately from the resulting allocation; older events without this request evidence fail closed
  on retry. The durable command API reports a detected retry conflict in its structured result;
  the combined service facade raises `DirectLendingCommandException` for that conflict.
- **Loan contract retries.** Activation and terms-amendment retries with the same command identity
  and retained request return current contract state; a different request under that identity conflicts.
- **Rate-reset retries.** New events retain the requested spread separately from the resolved spread;
  older events without the requested value cannot prove retry identity and fail closed.
- **Daily loan accrual.** Both backends use the F# servicing aggregate, including effective-rate
  floors and caps, PIK and prepaid-interest consumption. Local history rebuild uses the same event
  rebuilder as PostgreSQL.

## Security Master governance controls (2026-11)

- **Governance profile and the requirements seam.** `SecurityMasterWorkbench:GovernanceProfile` is `Standard` (default) or `Institutional`. The effective profile is Institutional when the option says so or the host is a production composition (`ProductionServiceRegistrationPolicy.IsProductionComposition`). Under it, governed term amendments, independent field-edit review and independent profile approval are all in force and cannot be turned off. Under Standard each follows its own setting, and all three code defaults stay false: the supported local workstation is single-operator, and one actor could never approve a governed edit.
  - `ISecurityMasterGovernanceRequirements` (`SecurityMasterGovernanceRequirements`) decides the effective values. `Current` reports the profile, why it applies, and for each requirement whether it is in force by its setting or by the profile. `GovernedTermAmendmentPolicy`, `SecurityMasterWorkbenchCommandService`, `SecurityAssetProfileGovernanceService`, the HTTP routes and the WPF host all read it rather than the raw options. `AddSecurityMasterGovernanceRequirements` registers it.
  - Contradictory configuration fails closed. With the Institutional profile in force, a configuration key that sets one of the three to false (or, on a production composition, sets `GovernanceProfile` to `Standard`) makes `SecurityMasterGovernanceProfileGuard` refuse host start, naming the key. A hot reload to such a value is ignored and logged as a warning; the requirement stays in force.
  - The Institutional profile latches: a restart is required to leave it. A reload that sets `GovernanceProfile` to `Institutional` takes effect at the next read. Once a running host has been Institutional, a reload that sets it back to `Standard` or removes the key is ignored and logged as a warning; the snapshot reports the profile source as `Latched` with `SecurityMasterWorkbench:GovernanceProfile` contradicted.
  - Limit: the profile adds no recheck of records that carry no maker. Revisions submitted before the drafter check, and profile drafts without `DraftedBy`, are handled as described below.
- **Governed term amendments.** `IGovernedTermAmendmentPolicy` (`GovernedTermAmendmentPolicy`) is the single source of the governed-amendment refusal. It refuses when `SecurityMasterWorkbench:RequireGovernedTermAmendments` is on or the Institutional profile is in force. `SecurityMasterService` enforces it itself, so every in-process caller is covered: while it refuses, `ISecurityMasterService.AmendTermsAsync` and the preferred, convertible and term-block amendments throw `GovernedTermAmendmentRequiredException`. Two other typed paths are not blocked by it:
  - `ISecurityMasterAmender` is the system-ingest path, used by Polygon trading-parameter backfill, EDGAR ingest and ticker changes. It refuses operator source systems (`SecurityMasterWriteAuthority`).
  - `IGovernedPublicationAmender` is the publication path, used only by the published-revision handlers `ApprovedFieldEditCanonicalMergeHandler` and `ApprovedHistoricalIdentifierWindowHandler`. It requires `SourceRecordId` to name a revision the revision store holds as Approved or Published for the same security. With no revision store composed, it refuses while governance is on.

  The setting still defaults to off; a production composition refuses direct amendments regardless.
- **Stale field proposals.** A staged `assetSpecificTerms.*` edit records its canonical base: the version plus a `SecurityAssetTermsFieldSnapshot` of the keys the merge overwrites (migration `060`). At publish, `ApprovedFieldEditCanonicalMergeHandler` refuses a proposal whose field changed since the draft by throwing `StaleFieldProposalException`; the revision stays Approved and must be re-staged. Changes to other fields still merge, a field already holding the value converges, and revisions without a base publish as before. The publish result's `CanonicalMerge` reports whether the golden record changed.
- **Independent field-edit review.** With `SecurityMasterWorkbench:RequireIndependentReviewer` on, or under the Institutional profile, a governed field-edit revision cannot be submitted naming its drafter as reviewer, and cannot be approved by its submitter. The effective value is read at each call. The code default is false; the sample configuration turns it on.
- **Governed historical identifier windows (review F1).** `SecurityMasterImportService` still restamps every imported identifier's `ValidFrom` with the ingest time, so a file cannot backdate history. `ISecurityMasterWorkbenchCommandService.ProposeHistoricalIdentifierWindowAsync` stages an identifier window (kind, value, provider, `ValidFrom`, `ValidTo`) with an Evidence Vault reference and a justification as a Draft revision on the reserved path `identifiers.historicalWindow` (`SecurityMasterHistoricalIdentifierWindow`, whose public `Validate` is the single rule set clients pre-check with). It stages no overlay value; the field-edit route refuses the reserved path, and discarding the proposal only rejects the revision. Submission and approval always require an independent reviewer for these revisions, whatever `RequireIndependentReviewer` says, and the proposer recorded in the window can neither review nor approve it. On publish, `ApprovedHistoricalIdentifierWindowHandler` (order 6) adds the identifier as non-primary through `IGovernedPublicationAmender`, keeping the proposed `ValidFrom`/`ValidTo`; the amendment itself is effective at publish time, and a retried publish finds the window already present (`AlreadyCanonical`). `HistoricalIdentifierWindowGovernanceTests` covers the path from import to as-of resolution.
- **Governed identifier changes (review Priority 2 step 2).** `ISecurityMasterWorkbenchCommandService.ProposeIdentifierChangeAsync` stages a rename of an identifier in force (kind, old and new value, optional provider, `EffectiveAt`) as a Draft revision on the reserved path `identifiers.change` (`SecurityMasterIdentifierChange`, whose public `Validate` is the rule set clients pre-check with). It requires a justification and either an Evidence Vault reference or a corporate-action id, refuses an old value not in force at `EffectiveAt` or one that already ends later (only the open-ended identifier can be renamed), stages no overlay value, and always requires an independent reviewer; the field-edit route refuses the reserved path. On publish, `ApprovedIdentifierChangeHandler` (order 7) closes the old identifier and opens the new one at `EffectiveAt` with the same primacy through `IGovernedPublicationAmender`, a primary rotation that keeps the `SecurityId`; the amendment reason names the corporate action or evidence, and a retried publish is `AlreadyCanonical` only when the whole rotation is present (old value closed at `EffectiveAt`, new value open from it with the old primacy); a new value already carried some other way is refused at proposal, by the router, and on publish. With an impact receipt, `SecurityMasterImpactPreviewService.ValidateAsync` expects the change's own merged version (+1 and this revision's workbench provenance) even though the terms are unchanged. `CorporateActionIdentifierChangeRouter` opens these proposals for accepted `SymbolChange`/`NameChange` corporate actions that announce a successor symbol, CUSIP or ISIN on the same security, with the acceptor as proposer; it is idempotent and reports, rather than throws, a proposal it cannot open. `IdentifierChangeGovernanceTests` covers both paths.
- **Governed onboarding (review Priority 3, PR A).** `SecurityMasterService.DryRunCreateAsync` runs every refusal a create would (the shared `PrepareCreateAsync`: canonical class, classification text, profile override, F# invariants, profile catalog, pack admission) and writes nothing; `SecurityMasterCreateValidator` adds the record rule set (`ISecurityValidationService.ValidateRecord`) and splits `[code] message` refusals into Error issues. `SecurityMasterImportPlanner` uses it: a create row that would be refused is `Refused` with its issues, a row repeating an earlier row's primary identifier is `Duplicate`, and with a `stageDraft` callback each valid create row is staged as a creation draft (`PendingRevisionId`). `ProposeSecurityCreationAsync` stages a new security as a Draft revision on the reserved path `security.create` (`SecurityMasterSecurityCreation`) after the same validation, refusing an existing id or an already-staged revision; the field-edit route refuses the path, discard only rejects it, and creation drafts need no impact receipt (there is no canonical record to preview). On publish `ApprovedSecurityCreationHandler` (order 4) creates the security through `IGovernedPublicationAmender.CreateApprovedRevisionAsync`, which accepts only an Approved or Published revision of that id; a retried publish is `AlreadyCanonical`. `SecurityCreationGovernanceTests` and `SecurityMasterImportPlannerValidationTests` cover it.
- **Creation gate for in-process callers.** `ISecurityMasterCreationGate` is where the file import (`SecurityMasterImportService`), the Polygon and Nasdaq Trader CLI feeds and the WPF create form learn whether a new security needs a second person. Under Standard it creates directly. Under Institutional it stages a draft through `ProposeSecurityCreationAsync`, resolved from a scope because the workbench service is scoped, or reports `GovernedCreationRequired` when the host composes no workbench. A run reads the profile once and indexes every open creation draft by identifier, so a rerun finds its own draft although feeds and files mint new security ids. `SecurityMasterService.CreateAsync` and `CreateWithConflictsAsync` throw `GovernedCreationRequiredException` under Institutional, so a caller that skips the gate cannot create either; `CreateApprovedRevisionAsync` stays the only way in. EDGAR keeps its own staging, keyed by a security id derived from the filer and ticker. The utility host the Polygon command starts binds no workbench options, so `DeclareSecurityMasterGovernanceProfile` gives it the configured profile. `GovernedIngestCreationTests` covers each source in both profiles.
- **Independent profile approval.** `SecurityAssetProfileGovernanceService` refuses an asset-profile approval by any actor who drafted that version when `SecurityMasterWorkbench:RequireIndependentProfileApprover` is on or the Institutional profile is in force. A drafter is identified by the recorded `DraftedBy`, by the drafted audit events for that version, or, for a legacy draft without `DraftedBy`, by its recorded author. The setting defaults to off and the effective value is read at approval time.
- **Classification labels.** `SecurityEconomicDefinitionAdapter` stores asset-class, family and sub-type labels from the F# domain's explicit name functions rather than union `ToString()`, which would emit payload syntax such as `OtherFamily "x"` or `Some(...)`. Labels retained before that change are decoded at read time by `Meridian.Contracts.SecurityMaster.ClassificationLabelReader` (preferred-equity replay guard, workbench DTO mapping, accounting sub-type and certified-report rows). Each label is decoded once, where a stored record becomes a DTO or row; downstream consumers such as the WPF display, the passport summaries and the CSV/XLSX export use that decoded value; retained events are not rewritten. Create and terms amendment refuse an `OtherSecurity` `subType`/`category` that would read back differently (`None`, `Some(Equity)`, a quoted literal or a union payload) with `SecurityMasterWriteRefusedException` (`SecurityMasterService.ClassificationText.cs`).
- **Removed prototype.** The unused Application-side `SecurityMaster/CashFlow/ScheduleSpecFactory` prototype was deleted; production uses `Meridian.Contracts.SecurityMaster.ScheduleSpecFactory`.
- **Derived term-key spellings.** `SecurityMasterConflictDetection.ProfileFieldComparisonExclusions` and the data-quality maturity reads (`MA001`, `VC002`, `SecurityMasterDataQualityService.MaturitySpellings`) take their spelling pairs (`maturity`/`maturityDate`, `dayCount`/`dayCountConvention`, factor `factor`/`currentFactor`) from `SecurityAssetTermsSchema` aliases instead of restated lists. `SecurityMasterTermSpellingDerivationTests` pins each derived set to the one it replaced; the conditional quality rules are unchanged.
- **Terms-format retirement gate (ADR-024 decision 5, remediation slice 9).** The data-quality scan raises `TX003` for each active record whose asset-specific terms declare no `termsFormat` (naming the family the shape rule infers), and the report's `UntaggedTermsPayloadCount` gauges every stored row, inactive included, through the store's single aggregate (`ISecurityMasterStore.CountUntaggedAssetSpecificTermsAsync`) — never a projection load — with `SecurityMasterPostgresRoundTripTests` pinning the SQL to the `SecurityTermsEnvelope.GetDeclaredFormat` verdict row by row. No stored payload is rewritten — the tag drains through stamped writes — and the shape rule retires only when the gauge reads zero on every governed deployment.

See the [Security Master extensibility review](../../docs/architecture/security-master-extensibility-review.md) (D5–D9, slice 6 disposition) for status and open decisions.

**Provider credential read-ahead.** Provider construction is synchronous, so asynchronous callers
await `IProviderCredentialResolver.PrepareAsync` and construct inside the prepared scope, where
`StoredProviderCredentialResolver.CreateContext` does no storage I/O. The collector and backfill
mode runners, `BackfillCoordinator`'s asynchronous operations and the routing engine's streaming
resolver follow this order. A synchronous resolution outside a prepared scope still performs one
blocking read on the thread pool. See
[provider management](../../docs/architecture/provider-management.md).

**Pipeline.** `EventPipeline` counts events the channel evicts in DropOldest/DropNewest mode as
dropped. `PersistentDedupLedger` offers a synchronous `Initialize` for dependency-injection
factories, and `AutoResubscribePolicy` awaits `SubscriptionOrchestrator.ApplyAsync` for
configuration-driven resubscription.

**Depth recovery.** The collector runner hooks `MarketDepthCollector.IntegrityDetected` into an
`AutoResubscribePolicy` (except under `--simulate-feed`, which resets its own stale book). Depth
events go through `SubscriptionOrchestrator.ResubscribeDepthAsync`, which cancels the symbol's depth
request, resets its book and re-requests depth with the last applied configuration; an
unchanged-config `ApplyAsync` would keep the stale request. The policy's per-symbol cooldown,
minimum interval and circuit breakers bound retries, a symbol this process does not hold is skipped
without counting as a failure, and the runner keeps at most one recovery in flight per symbol.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## CertificateOfDeposit accrual context and retained terms (2026-11-25)

`SecurityMasterCashFlowService` captures a declared version-6 CertificateOfDeposit under the
`bond-cash-flow-context-v6` model with its accrual-policy input; undeclared CDs and every
Bond/StructuredCredit capture keep the version-5 context and bytes. A declared profile that fails the
strict terms contract is refused instead of using the normalized legacy walk.

`RetainedSecurityTermsReadBoundary` classifies pre-format terms only in an explicit frozen
calculation view after its retained packet is verified. Original receipt documents, digests and
outputs stay unchanged. Malformed, duplicate or unsupported format declarations refuse; live Security
Master reads and new captures keep the strict declared-format contract. This boundary does not turn
historical residue into a new accrual-profile declaration. An unreadable live input can retain a
typed blocked audit receipt with empty resolved terms and no cash events. It records unavailable
calculation evidence, never an inferred format or zero-flow economic result. See
[recurring journals](../../docs/domain/recurring-journal.md#declared-certificateofdeposit-accrual-profile).

## Vanilla interest-rate swap preview (2026-11-25)

`ContractualCashFlowPreviewService` routes a security preview that names
`calculationProfile = vanilla-irs-v1` through `SecurityVanillaSwapProfile`; it refuses contract
overrides and loan subjects for that profile and reports unsupported shapes as
`VanillaIrsProfileUnsupported`. Asset-pack admission requires a swap that declares leg conventions
to satisfy the complete profile before it persists. The ordinary cash-flow capability check points a
blocked swap with declared leg conventions at the preview route. The route is analytical and never
posts. See [contractual projections](../../docs/domain/contractual-cash-flow-projection.md).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-APP -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W2-PROMO-001` | Paper promotion evidence and operator acceptance |
| `W3-CONT-001` | Research to paper continuity |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W10-MARK-001` | Fail-closed stale-mark policy and mark-age surfacing |
| `W12-ICAGREE-001` | Intercompany accounting profiles and legacy attribution |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
| `W12-ICPAIR-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
| `W12-ICINCOME-001` | Policy-governed intercompany revenue and expense elimination |
<!-- source-roadmap-traceability:end -->

## Review queues and actor flags (2026-11-25)

- `SecurityMasterWorkbenchCommandService.TryReadConflictCandidate` is public and static. It reads the
  conflict id and candidate source from a revision justification, and both the pending-revision route
  and `ApprovedFieldEditCanonicalMergeHandler` use it, so the inbox and the publish-time conflict
  resolution agree on which conflict a draft came from.
- `Integrations/ProviderIntegrationActorFlagService.ScanAsync` scans the tenant's integration store and
  appends a flag for each actor value the classifier does not accept as a person, recording the
  authenticated operator who ran the scan. Re-running it appends nothing new.

## Security Master architecture-review backlog (2026-11-25)

The 2026-11-24 Security Master review backlog (PR #3736) added these Application services under
`SecurityMaster/`. Each refuses rather than guesses.

- **Canonical resolution (P1).** `SecurityResolver` answers a provider-less request through
  `ResolveCanonicalAsync` and returns `Resolved`, `Ambiguous`, `NotFound` or `Inactive`. With the
  redirect store composed, an inactive merged-away security resolves to its survivor.
- **Source admission (P2).** `SecurityMasterService` holds a whole amendment when a field's value
  comes from a source the conflict-authority policy ranks above the amending source
  (`SourcePrecedenceAdmissionPolicy`, ranked per source). The held amendment is stored and surfaced
  as a refusal with a 409 status; approved workbench publications are not held.
- **Conflict decisions and "Use B" (A5, D3).** Conflict resolution records the policy winner, rule and
  whether the operator deviated from it; a dismissal records no winner. Adopting a conflict candidate
  stages a pending governed draft. When that draft is published, the canonical-merge handler resolves
  the conflict.
- **Change record (P4, A6).** Publishing a workbench revision writes a durable restatement decision.
  A revision with no ledger-book scope routes to every book holding the security. Corporate-action
  normalization sets the database switch that the append-only guard checks.
- **Review inbox and staging guard (P5, D1).** Pending revisions list by state. Staging a field
  already held by another open revision raises `FieldAlreadyStagedException`.
- **Merge (C1).** `SecurityMasterMergeService` retires a duplicate into a survivor through a redirect.
- **Import dry run (C4).** `SecurityMasterImportPlanner` reports what an import would create, amend or
  refuse, without writing anything.
- **Valid time (E1).** Create, amend and deactivate stamp `validFrom` metadata.
  `SecurityMasterValidTimeQuery` reads "terms valid at V, as known at T"
  ([ADR-034](../../docs/adr/034-bitemporal-security-master-terms.md)).
- **Exception queue (D2).** `SecurityMasterExceptionCaseSync` opens and closes global cases for
  conflicts, identifier ambiguity and data quality.
- **Factor observations (C3).** `SecurityFactorObservationService` appends pool-factor observations.
  It compares the committed observation to the preceding retained row for the same security and
  effective date. A changed factor requires one `FactorRestatement` case. `InspectAsync` locates gaps
  and `RecoverAsync` replays an immutable observation without refreshing or reopening existing cases.
  The two-day deadline runs from recording. See the [recovery procedure](../../docs/domain/security.md#pool-factor-review-and-recovery).
- **Factor observations in calculations (review Priority 5, B1).** `SecurityMasterCashFlowService` applies
  the observations known at the calculation's knowledge cutoff (or at capture) over the terms'
  contractual `factorScheduleEntries` (`StructuredCashFlowTermsFactorObservations.Apply`); an observation
  replaces the schedule's factor for its date. The receipt keeps the applied observations
  (`FactorObservations`) and a `FactorObservations` manifest input, and replay applies the retained list,
  never the live store. Receipts without observations keep their bytes and digest.
- **Economics (P3).** The cash-flow service raises `HistoricalFixingMissingException` when a
  historical fixing is absent, instead of projecting a zero. The new cash-flow engine is
  shadow-compared against the existing one (`CashFlowEngineShadowComparer`) and does not replace it.

To keep each file under the 2,000-line ratchet, the bond coupon round-trip guards live in
`SecurityMasterService.BondCouponRoundTrip.cs` and the principal-schedule checks live in
`SecurityMasterWorkbenchCommandService.PrincipalSchedule.cs`; both are partial-class splits with no
behavior change.

## TODO checklist

<!-- source-todos:begin module=SRC-APP -->
| TODO | Title | Status | Priority |
| --- | --- | --- | --- |
| `TODO-SRC-APP-001` | Complete W6 backtesting evidence loop linkage to strategy lineage | done | medium |
<!-- source-todos:end -->

### Intercompany journal drafts, counterpart picking and confirmation close policy

`AddIntercompanyEntityServices` registers `PostgresManualJournalEntryDraftStore` (ledger migration 077) and
`PostgresIntercompanyConfirmationClosePolicyStore` (ledger migration 078) when `MERIDIAN_LEDGER_CONNECTION_STRING`
is configured, and the file close-policy store otherwise; hosts without a ledger database keep the workstation's
file draft store. It also registers `IntercompanyConfirmationClosePolicyService` and `IIntercompanyConfirmationCloseGate`.
The gate is composed whenever the policy store exists, so an active policy fails closed on a host that cannot read
confirmation status. See [ADR-032](../../docs/adr/032-intercompany-confirmation-close-policy.md).

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ServiceCompositionRootTests|FullyQualifiedName~PipelineFeatureRegistrationTests|FullyQualifiedName~ProcessWideHostedServiceRegistrationTests|FullyQualifiedName~ProductionServiceRegistrationPolicyTests|FullyQualifiedName~ProductionRegistrationGuardServiceTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PortfolioImportReliabilityTests|FullyQualifiedName~QuickSetupAtomicSaveTests|FullyQualifiedName~SymbolSearchCancellationTests|FullyQualifiedName~BoundedSearchCacheTests|FullyQualifiedName~DailySummaryWebhookDeliveryTests|FullyQualifiedName~SchedulingServiceReliabilityTests"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~SecurityMasterContractOwnershipTests|FullyQualifiedName~SecurityMasterContractAdapterTests|FullyQualifiedName~StorageFeatureRegistrationTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~TracingIntegrationTests|FullyQualifiedName~EventPipelineTracePropagationTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ProviderCompositionTests|FullyQualifiedName~ProviderCatalogCompositionTests|FullyQualifiedName~ProviderModuleCompositionTests" --logger "console;verbosity=normal"
```

## Change rules

Keep orchestration here. Do not leak transport/UI concerns into this layer or add direct
infrastructure details when an abstraction already exists.

## Related docs

- `docs/architecture/module-map.md`
- `docs/start/README.md`
- `docs/source/generated/source-module-index.md`

### Cash-flow and price readiness

Security Master calculated cash flows resolve class-specific canonical rates and repo dates,
distinguish contractual zero from missing terms, and propagate economic blockers to both ledger
bridges. Without actual principal/notional, per-100 analytical schedules remain explicitly
nonpostable. Unresolved leg fixings, step coupons and inflation terms require supported economics
or an authoritative provider schedule. Provider-only asset classes do not advertise default
calculated capability.

Golden-copy pricing consults retained source hierarchy and observation history at the supplied
economic and knowledge cutoffs. It never invents par, straight-line accretion, or stable NAV from
an asset-class name. Explicit quote units accompany every selected price and comparison.

Each successful golden-copy evaluation persists an immutable selection receipt before returning it.
Receipt replay returns its exact selected quote, comparisons, hierarchy and cutoff metadata under
the original security/account scope, without consulting live prices. Timestamp-only re-evaluation
can legitimately change after an earlier-started transaction commits; timestamps are eligibility
filters, while `SelectionReceiptId` is the durable replay identity.


Canonical Security Master create/amend validates supplied field shapes before decoding and the
canonical resultant record before persistence through the asset-pack admission gate. Array items
are checked recursively against registered schemas, while retained reads preserve versioned-container
and profile authority. The canonical gate also checks schedule semantics on patch-less amendments;
retained declarations must satisfy the current write rules before an amendment re-emits them.
Caller-correctable admission failures retain the typed HTTP refusal contract. See
[asset-pack admission](../../docs/domain/security-asset-pack-admission.md).
Direct-lending projections use the shared kernel for legacy date stepping, and daily PIK, cash-interest
and commitment-fee accrual use one-day kernel periods. Formula-version-one amounts and projection stamps
remain unchanged. Automatic capitalization/reset policy and formula-version rollout remain separate
work because payment cadence does not establish capitalization or reset dates; manual resets retain
the requested effective date.

## Valid-time consumers and entity-master adopters (PR #3757)

ADR-034 and ADR-033 consumers added by PR #3757.

- **Valid-time reader:** `SecurityMasterValidTimeQuery` implements `ISecurityTermsValidTimeReader`
  (`GetValidAtAsync`, `GetTimelineAsync`). `StorageFeatureRegistration` registers it on the PostgreSQL
  composition only, so other hosts keep latest-recorded reads.
- **Applied terms and universe:** `SecurityMasterQueryService` also implements `ISecurityAppliedTermsReader`
  (terms valid on a date in the detail shape, for replays and past-dated bond pages) and
  `ISecurityUniverseReader` (securities active on one date as known on another, from recorded states).
- **Cash flows:** `SecurityMasterCashFlowService.ValidTime.cs` composes a calculated schedule from the
  valid-time periods; each row takes the terms valid at its accrual start. A blocked period, or a leg
  set that differs between periods, blocks the projection with `ValidTimeCompositionUnsupported`.
- **Restatement routing:** `PeriodAwareRestatementResolver` bounds a term change by the next later
  valid-from and reports `GovernedFrom` and `GovernedUntil`. The workbench persists both on the
  change-outbox decision.
- **EDGAR ingest:** `EdgarIngestOrchestrator` matches securities by ticker. A CIK matches only a
  CIK-only record with a single claimant. Issuers are found or registered by CIK in the entity master
  and linked with a valid-dated issuer link.
- **Issuer concentration:** `EntityMaster/IssuerConcentrationService` groups gross exposure by linked
  issuer as of the report date and reports unlinked exposure separately.

Settlement-aware bond position explanations extend `AssetPositionMarketValuationService` through the existing contractual schedule/accrual kernels and retained account pricing receipts. The accounting companion reads original scoped posted lines and proves current-period accrued compatibility with canonical acquisition and native coupon receipts; unknown balances remain null and no journal is created. See [bond position valuation](../../docs/operators/bond-position-valuation.md).
