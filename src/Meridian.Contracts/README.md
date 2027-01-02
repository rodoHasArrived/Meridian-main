---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-CONTRACTS
path: src/Meridian.Contracts
status: active
owner_lane: Contract Compatibility
last_reviewed: 2026-12-14
---

# src/Meridian.Contracts

`RequiresProductionCapabilityAttribute` lets a service require a stronger contract
in production. The [run history contract](../../docs/architecture/modularity-persistence.md)
also describes when to retain `SourceFirstObservedAt` on a reconciliation break.

[Bond calculation inputs and scoped decision evidence](../../docs/architecture/modularity-economics.md)
are documented with their replay and compatibility rules.

The pricing contract adds a read-only preview. An adapter without preview support returns no price. The reconciliation summary can now explain why optional queue data is unavailable. See the [workspace reader guide](../../docs/architecture/modularity-workspace.md).

The extensibility catalog can include a `capabilities` list. Each record describes a
host registration, its owning module, state, reason code and missing prerequisites.
Older payloads read as an empty list. Discovery grants no permission or live readiness.
See the [registration guide](../../docs/architecture/modularity-registration.md).

`Workstation/MarginStressDtos.cs` optionally carries `SourceRunId` on run requests, retained runs
and summaries; null is omitted so legacy JSON stays compatible. A source ID selects complete
server-retained observations, never caller-supplied balances. `MarginStressComparisonDtos.cs`
pairs explicit reference/candidate scenarios and carries compatibility reasons plus nullable
candidate-minus-reference account deltas. Both full result sides preserve coverage and assumptions;
native currency totals remain separate. No scenario contract grants transaction authority. See
[retained scenario semantics](../../docs/engineering/plans/retained-margin-scenario-exploration.md).

The scoped retention API binds symbols, desktop policy categories, relative file names,
byte lengths and SHA-256 digests to a single local storage root. Clients must handle an absent preview token, a stale selection
and a warning following partial execution. A preview alone grants no storage permission.

`Api/StatusModels.cs` reads the historical service's inclusive dates, skipped symbols,
validation signals and batch receipts in `BackfillResultDto`. `BarsWritten` is a 64-bit
run total. A symbol signal can include earlier retained rows. Consumers need a matching
request and per-symbol evidence before they can advance a recovery checkpoint.

`Workstation/StrategyRunPortfolioStudyDtos.cs` adds an optional empirical interval-tail result
without changing the original positional study constructor. A missing result is not zero; a null
percentile is unavailable. Counts, sample reading and interval lengths accompany its binary64
fraction; currency-excluded intervals are counted separately. It is an unadjusted descriptive
value change, not a VaR or accounting valuation.

The broker cash review in `Reconciliation/BrokerStatementCashDtos.cs` keeps signed decimal
amounts as strings on the wire. Each row retains nullable statement and broker legs, independent
dates and a nullable broker-minus-statement difference. Claiming a row preserves its classification.

`Reconciliation/StatementHoldingPromotionDtos.cs` does the same for a statement offered as an account
balance: an amount the statement does not establish is null, never zero, and refusals say why.
`Reconciliation/ObservedBalanceReviewDtos.cs` does it for one read-only observation.
`FundStructure/StatementBalanceSource.cs` names balances taken from an accepted statement, and
`FundStructure/ObservedBalanceSource.cs` those accepted from a read-only connection.
`FundStructure/StatementTieOut.cs` names the retained checks of a statement comparison, whose outcome always
comes from the two values; `Reconciliation/StatementTieOutDtos.cs` is its exact-decimal view.
`PrivateCapital/PrivateAssetValuationDtos.cs` holds private asset valuations and the declared age of 100 days.

In `Workstation/FinancingCostDtos.cs`, optional account and currency evidence carries
signed decimal strings for the three full-period totals and each retained event. Absent
amounts indicate no observation on that basis. Summary-only JSON omits `Evidence`.

`FixedIncome/BondPortfolioWorkflowDtos.cs` adds opt-in combined rate/spread stress and optional
native-currency comparison/attribution evidence. `IncludeCombinedRateSpread=false` is omitted
from JSON, and absent `ScenarioAnalysis`/`RateSpreadAttribution` remain absent for old snapshots.
Known baseline and shocked totals share the same covered population; unsupported source holdings
are identified separately. These are hypothetical analytical contracts with no transaction authority.
See [bond stress methodology](../../docs/operators/bond-workflows.md#compare-simultaneous-rate-and-spread-stress)
and `W10-STRESS-001` in the roadmap registry.

Account asset-liability requests can carry a versioned hypothetical arrangement definition as an
alternative to a manual profile. Derived evidence retains the definition hash, projection
dependencies and full projected profile. Arrangement previews and comparisons account for signed
interest, including coupon reversals. See [the methodology](../../docs/domain/financial-arrangement-builder.md).

The strategy run diff carries retained observations for each side of a position change, the
field names that changed and unresolved matches. A missing observation on an added or removed
position indicates absence from that snapshot. Observation decimals are written to JSON as
strings to preserve precision. Existing numeric quantity and total P&L fields remain available
to earlier clients.

`Ledger/PostedBalanceExplanationDtos.cs` adds a selected-account explanation to the existing
posted-period comparison. Exact decimal operands, recorded driver labels, journal/line identity,
retained source references, canonical `SecurityId`, source fingerprints and unresolved counts
remain separate from independent evidence verification. Nullable unavailable operands never
become zero. Existing comparison/journal constructors remain compatible through additive
properties. See [posted balance explanation](../../docs/domain/posted-balance-explanation.md).

Option quotes and chains optionally carry `OptionObservationMetadata` and
`OptionChainObservationMetadata`, reusing `ProviderProvenanceSource`. They retain receipt time,
independent source timestamps/feed timeframes, response posture, pagination counts and the selected
underlying observation even after strike filtering. Nanosecond values serialize as exact strings;
missing legacy metadata is omitted. The options API DTOs forward this evidence without changing
existing constructor signatures or legacy JSON when metadata is absent.
Alpaca additionally retains exact RFC3339 source strings, distinct component feed identities,
contract receipt time, native contract/underlying IDs, verified simple-share deliverables and the
date-only open-interest observation. Indicative quotes and delayed trades remain distinct.
Chain DTE uses acquisition date when observation metadata exists, so an old source quote does not
extend the contract's time to expiration. API rows expose the verified multiplier, currency and
instrument classification; absent legacy fields remain omitted.


`UiApiRoutes.WorkstationResearchProjects` and its child routes address
[scoped Strategy Builder projects](../../docs/engineering/plans/research-execution-modernization.md#workstation-operations).
`StrategyBuilderJsonContext` owns their records and error codes. Regenerate dashboard contracts
after editing these literals. A research attempt uses a separate ID from its published run.

`UiApiRoutes.QualityGapAnalysis` identifies the read-only symbol/day gap analysis route. Query parameters carry the symbol and UTC start date, including symbols that contain a slash.

`UiApiRoutes.ReportingGovernedRunReview` reads the current version-bound comparison for a governed
report run; `ReportingGovernedRetainedRunReview` reads the exact approval-bound comparison by its
review identity. Workstation clients must not substitute a current comparison for retained approval
evidence.

Workstation consumers use `WorkstationFinancialValueDto` to distinguish exact monetary amounts,
units, coverage and observation times from legacy labels. Complete coverage alone does not
establish valuation freshness. Missing positions or unavailable balances cannot establish zero.

`QualityGapRemediationResponse` carries the optional dashboard version and the exact gap start
and end times. The provider's backfill dates can span more than one gap. Consumers should retain
the gap identity and distinguish request acceptance from completion and verified recovery.

`Operations/MarketDataInputEvidence.cs` retains observation-time provider, dataset/checkpoint,
repair and range-bound quality facts through fills and journal tags. Versioned tags use
source-generated JSON; missing or invalid assertions remain unassessed. Run warnings count logical
fills, including acquisition inputs, without inventing a monetary P&L attribution. Optional
`BackfillBatchReceipt.InputEvidence` travels with the existing sealed receipt and content hash.
A backtest close retains every input its position has used as a `MarketDataInputEvidenceSnapshot`,
which builds the tag text each time the tag is read. Read that tag once and keep the result; to
look for other tags, filter on `Tags.Keys` before reading values.

Strategy position reconciliation carries signed native quantity, unit/multiplier, retained monetary
basis, functional currency and canonical security identity separately. Incompatible comparisons
remain unavailable. `FundReconciliationItem` and `ReconciliationSummary` expose nullable
`ComparableBreakAmountTotal`, `BreakAmountCurrency` and `BreakAmountUnavailableReason`; consumers
must use this evidence instead of formatting the legacy scalar as money. Quantity residuals never
become currency totals, and an unavailable monetary dimension cannot be discarded to produce a
partial subtotal. Direct-lending reconciliation retains its as-of date, servicing revision,
journal identities, currency and single-use payment-allocation evidence. Missing legacy evidence
does not imply a zero balance or a match.

External-GL export packages optionally pin `MappingContentHash` alongside the mapping version.
The field is omitted when absent to preserve historical manifest preimages.

`HistoricalPriceBasis` declares Raw, SplitAdjusted, DividendAdjusted, FullyAdjusted or Unknown
for a complete historical OHLC set. `HistoricalBar.PriceBasis` survives JSON as a readable enum;
its default is omitted so retained legacy payloads remain unknown without rewriting their bytes.
`HistoricalBar.ExactVolume` holds the reported volume when the whole-share `Volume` dropped a
fraction, for example Tiingo's split-adjusted volume. It is omitted when null, and row hashes include
it only when present, so evidence retained for whole volumes stays valid.
`IsAdjusted` remains a compatibility flag and cannot establish precise basis by itself.
`AdjustedHistoricalBar` declares primary and optional adjusted sets independently. Raw and exact-basis
requests reject unavailable sets; partial adjusted OHLC never borrows primary components. See
[historical provider price bases](../../docs/development/provider-implementation.md#historical-price-bases).

`SecurityRateRepairDtos` describe paged rate-unit repair discovery (candidates, blockers, scan
issues and continuation), the frozen batch request with its accounting scope and evidence cohort,
versioned batch commands and per-item outcomes. Action flags describe what the server currently
permits; they never grant authority beyond the server's own checks. The four fields in
`SecurityRateRepairSummaryDto` label a picker option and grant no command authority.

`SecurityMasterImpactPreviewReceipt` and its companions describe retained edit-impact evidence:
tenant/company scope, exact revision and canonical version, previous and proposed terms, book
coverage with an explicit `Complete`/`Partial`/`Unavailable` completeness, periods, report impact,
optional before/after calculation receipts and typed issues. Approve and publish requests accept an
optional `ImpactReceiptId`; omitted requests keep their previous JSON shape.
`SecurityCashFlowReceiptDiffCalculator.Compare` derives date-level changes from retained bond and
structured-credit calculations. Compare only `Available` results. `Timing` carries the instrument
currency, UTC economic date, signed timing differences, knowledge cutoffs and changed observations.
`Paid` is a legacy date flag without settlement evidence. Prefer the two accrual lists over the legacy
summary bounds. A refusal provides a reason and no timing evidence,
so no zero delta is implied.
Each changed payment date can carry `InterestChanges` by exact retained accrual window.
Window amounts, earning principal, unrounded interest and fractional factors serialize as
decimal strings to preserve precision. Missing sides denote absent windows. A changed date
can have zero net cash change when interest allocation or segment evidence differs. No
segment evidence means the earning basis is unknown. Older responses omit the list.
`ISecurityMasterCashFlowService.EvaluateProjectionAsync` evaluates selected terms against one frozen
source without retaining calculation evidence. These contracts add no posting authority.

`SecurityAssetClassModules` composes the 32 built-in `SecurityAssetClassModule` contributions under
`SecurityMaster/AssetModules/`. Each class module owns its descriptor (including its terms-upgrade,
term-role and accounting declarations), its root and nested term schema, its rate-field
declarations, and its codec and economic-flattening bindings. `SecurityAssetClassCatalog`,
`SecurityAssetTermsSchema`, `SecurityRateFieldUnits`, `SecurityAssetTermsCodecBindings` and the
economic-terms upcaster keep their public members and enumeration order as facades over the
modules; they hold no per-class table of their own. The 31 flat-codec classes keep their
generation inputs, and CustomAsset declares its opaque approved-profile codec. Composition refuses
a duplicate class, schema order or nested element path, a rate or codec row naming another class,
and a module without its codec rows, at type initialization. The F# `AssetClassRegistry` remains
the source of per-class classification facts; `SecurityAssetClassFactParityTests` still holds the
C# declarations to it. A module declaration confers no posting or pack-activation authority.
`SecurityAssetClassModuleTests` covers the composition contract. To add a class, follow
[Adding a Security Master asset class](../../docs/engineering/security-master-adding-an-asset-class.md).

`AccountingSystemReconciliationRowDto` and `AccountingSystemReconciliationSummaryDto` retain their
numeric fields and add read-only invariant `*Exact` string companions for debit, credit, variance
and summary totals. Browser consumers can preserve all retained decimal digits without parsing
localized labels or passing the source amounts through JavaScript numbers. Companions derive from
the authoritative decimal fields; supplied companion text cannot alter the deserialized values.
Rows also carry separate `ExternalCurrency` and `MeridianCurrency` metadata. These fields explicitly
serialize null for an unknown or absent side, so consumers do not infer a currency from the legacy
combined `Currency` field when source metadata is unavailable.

`CorporateActionDto.SourceEvidence` optionally retains the provider event type, wire schema,
original JSON text and its exact SHA-256 digest outside economic terms. The existing source-proposal
JSON storage preserves this companion without a schema migration; absent evidence is omitted from
historical serialization. Economic fingerprints exclude source evidence, while replay comparison
refuses changed or removed evidence under an existing source version.

The corporate-action catalog distinguishes stock dividends, composite unit splits, source-declared
security redemptions, worthless removals, partial calls, reorganizations and capital-gain
distributions. Their source terms can be retained without adding automatic price adjustments or
ledger postings. Multi-security allocation legs and separate capital-gain components remain
distinct. `SecurityRedemption` does not change the legacy `Redemption` alias for bond maturity.

`SecurityInstrumentTermsDto` provides version/fingerprint-bound canonical term blocks as exact JSON
text and recursive schema-guided field records. It distinguishes presence, missing, null, invalid
and ambiguous state, carries explicit unit paths, and retains undeclared/read-ahead content.
The shared exact schedule decimal reader also validates decimal field shape without rounding.

`AssetPositionMarketValuationDto` echoes the retained security/position/book/account/date/state
identity and transports decimal operands/results as strings. Metric-specific blockers preserve
partial market-value results without inventing P/L; basis, model, input/receipt provenance and
freshness remain part of the response. The comparison is an unposted mark to carrying amount.

`AssetOperations/BookReceiptDtos.cs` shares exact tenant/company/book scope, accepted expectation
versions, canonical receipt allocations, distinct posted evidence, coverage and immutable daily runs
across workstation consumers. Monetary values and quantities serialize as decimal strings. Stable
obligation identity survives supported schedule amendments; missing evidence never implies zero cash.
See [book receipt operations](../../docs/operators/book-receipt-queue.md).

`Api/ProviderRateLimits.cs` retains the existing counters and adds their explicit `quotaUnit`,
daily usage/cap and vendor reset policy. Compatibility request-named counters can contain credits;
clients display their unit rather than assume each HTTP request costs one. Missing daily evidence
remains unavailable, while an explicit null daily cap means this runtime models no daily cap.

Native intercompany agreement terms add an optional null-omitted `StructuredTerms` companion for
declared rates, schedules, allocations and guarantee disclosure. New decimals serialize as exact
strings; omitted companions preserve retained legal command/review hashes. Separate external-review
attestations retain reviewer and operator identities, while obligation-monitor DTOs carry advisory
source/freshness evidence outside blocking close contributors. See
[the native legal contract](../../docs/domain/intercompany-agreements.md).

`IntercompanyAgreementWorkQueueDtos` separates current lifecycle findings from durable operator
cases, version/hash-bound actions and case history. Guarantee disclosure retains exact decimal caps
and nullable unavailable measured exposure. The obligation finding's optional typed due date
identifies its legal boundary without parsing display text. See
[agreement lifecycle casework](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#agreement-lifecycle-work-queue).

Fixed management-fee terms add a null-omitted `FixedFeeBasis` (per period or per annum).
`IntercompanyFeeAccrualDtos` and `IntercompanyFeeAccrualEvidenceDtos` define rule `intercompany-fee-v1`, its
retained evidence and `IntercompanyFeeAccrualEvidenceGuard`, which the accrual guard dispatches to for fee
evidence. See [governed fixed management fees](../../docs/domain/intercompany-agreements.md#governed-fixed-management-fees).

Floating loan terms add a null-omitted `FixingLagBusinessDays`. `IntercompanyRateFixingDtos` define
the reviewed fixing record, its propose and decide requests and `IIntercompanyRateFixingStore`; accrual
slices gain a null-omitted `Fixing` pin, and `IntercompanyAccrualRules` adds `intercompany-accrual-v2`.
See [floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

`IntercompanyAccrualRules` adds rule `intercompany-accrual-v3` for periodic compounding: slices carry a
null-omitted `CompoundedInterest`, and accrual evidence retains `IntercompanyAccrualCompoundingEvidenceDto`.
See [periodic compounding](../../docs/domain/intercompany-agreements.md#periodic-compounding).

`IntercompanyAccrualScheduleDtos` define opt-in, reviewed accrual schedules, their run results and
`IIntercompanyAccrualScheduleStore`. See [opt-in accrual schedules](../../docs/domain/intercompany-agreements.md#opt-in-accrual-schedules).

Governed loan-interest accrual contracts (ADR-028) carry the computation input, slices and preview
under rule `intercompany-accrual-v1`, plus the retained `IntercompanyAccrualEvidenceDto` and its
guard. `ManualJournalEntryDraftDto` gains null-omitted `IntercompanyAccrualEvidenceJson` and digest
fields, so historical drafts serialize unchanged. `LoanInterest` is appended to the accounting
template kinds; `Loan` keeps its principal-only meaning.

Optional legacy-attribution revocation records a reviewed exact-pin successor, preserving native
legal hashes. Exact decimal strings are a transport convention of the new obligation-monitor
endpoint; canonical balance-schedule serialization and evidence hashes remain unchanged.

Backfill provider metadata includes vendor-tier presets and the selected tier ID without credentials.
Shared settings responses expose saved-change impacts independently of active runtime confirmation.
`ConfigurationChangeStatus.LastApply` (additive) carries per-path `ConfigurationApplyEntry` outcomes
(`AppliedLive`, `ProviderReconfigured`, `NoRuntimeEffect`, `Deferred`) reported by the host; details
name settings or provider IDs only, never values.
Nested backfill, provider, source and symbol-mapping DTO extension data retains host-owned validation
profiles, audit histories, failover rules/timing and other unmodeled fields during settings roundtrips.


`Ledger/CanonicalAmortizationPreparationDtos.cs` defines browser preparation and governed draft
handoff over the existing canonical lot engine. Requests supply retained lot/evidence identities,
book/period/version, accounts, explicit supported policy choices and a bounded schedule horizon.
Responses retain the canonical instruction, exact calculated occurrence bases, journal projection,
scope and preparation fingerprint. Draft commands carry the reviewed request and opaque fingerprint;
displayed financial amounts never become client-authored posting instructions.
Visualization contracts retain server-calculated loan maturity buckets as exact decimal strings,
bond contractual maturity and governing yield-scenario identities, and audit-source availability.
`PrivateCapital` describes holder-side source observations and import receipts, separately from
issuer-side `Ledger.PrivateCapitalLifecycleDtos`. `Options` screening and broker-assessment
contracts distinguish neutral contract criteria from an exact basket/account assessment as of its
source time. Typed corporate-action deadline evidence carries precision, original source text and
correction identity outside economic payload fingerprints. Additive read fields preserve older
payload compatibility; missing observations are not reported zeros or inferred approvals.

`BondMarketDataContracts` distinguishes retained fixings, inflation levels, principal factors,
agency ratings and categorized clean/dirty quotes with settlement basis and provider yields.
Source revisions retain economic/publication/knowledge dates and content identities; importing a
quote does not select a golden copy. `SecurityCurveRatePolicy.SignedRates` is an explicit immutable
curve-definition opt-in; omitted policy retains legacy nonnegative admission and receipt JSON.

`BondWorkflow*`, `BondPerformance*`, `BondIncome*` and coupon-recognition contracts keep signed
analytical cash, observed transactions, accounting-income instructions and posting receipts distinct.
Workflow v2 pins active accrual separately from deferred earned coupons; literal v1 replay keeps
its original fields and arithmetic. The nullable `bond-income-accrual-v2` subpolicy is explicitly
captured at acquisition, preserving old policy bytes when absent. Purchased opening interest,
raw earning targets and native obligation-boundary rounding remain separate, including signed sides.
See the [operator workflow and source schemas](../../docs/operators/bond-workflows.md).

Terminal principal retains exact earned-coupon receipts or an actual acquisition-opening authority
for separately purchased interest. Later signed cash clears those frozen rights without accruing
on a closed lot. Accounting yield certificates distinguish the declared period recurrence from
market cash-flow yields; the purchased-coupon tail admits only the evidenced nonaccreting par case.
New optional proof fields omit null values so legacy contract bytes remain unchanged.

Workflow v3 replaces the natural balloon once in final-payment exercise scenarios while retaining
coupons and explicit installments. Retained workflow v1/v2 keep their original replay arithmetic;
adopted accrual-v2 accounting remains explicitly pinned to workflow v2.

Run ledger accounting-package downloads use the shared `RunsLedgerExport` route, mirrored by the
maintained TypeScript route generator. The existing summary, trial-balance and journal routes
accept an optional inclusive `asOf` economic timestamp.

Analytical read contracts add explicit election-cutoff evidence, exact order/source-coverage status, retained sweep parameter coordinates and server-authored bond redemption/YTW scenario identities. Election timestamps retain their supplied offsets; only maturity and eligible issuer calls determine callable yield to worst, with holder puts separately identified. Additive browser visualization metadata does not change legacy numerical analytics or posting authority.

The exact top-level `electionCalendar` companion is operational source evidence, excluded from
economic payload fingerprints and compared separately for immutable source replay. A companion-only
envelope uses the absent economic-payload representation; legacy payloads without that companion,
including explicit empty objects and JSON null, retain their existing hashes. Original retained
payloads and fingerprints are not rewritten to attach or correct deadlines.

Intercompany accounting profiles link to the canonical legal registry through exact approved
GUID/version/payload-hash pins. Legal terms and independent legal approval remain in that registry;
profiles own operational templates, party-book/account mappings and bounded validity only. Native
legal line dimensions and accounting-profile dimensions remain separate through storage, review,
source evidence and both workstations. See [the implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

Intercompany contracts retain immutable agreement terms, lifecycle timelines, source proposal facts,
stable account-role bindings, approved FX sets and exact legacy-attribution digests. New optional
ledger dimensions omit null fields to preserve legacy evidence hashes. Consolidation evidence pins
participating policy versions; shared browser/WPF contracts carry translation and rounding separately.
See [intercompany domain guidance](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md).

`IntercompanyBalanceConfirmationDtos` define the advisory reciprocal confirmation record (both pinned
sides, net, balance digest and append-only events), its propose/action requests, summary findings and
`IIntercompanyBalanceConfirmationStore`. See [reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

`SecurityMasterLedgerSymbol` resolves a dated, unambiguous active ticker that the existing native
lineage grammar can represent. It supplies server-owned instrument context for new non-lot
corporate-action candidates; it grants no approval and accepts no caller authority.

`SecurityMaster/CorporateActionCashDividendAttestationContracts.cs` defines the bounded W14
economic class separately from ordinary approval and from non-posting evidence tasks. The policy
fixes regular mandatory USD dividend declaration, a USD 10,000 complete-event gross limit, and a
USD 100,000 book limit per source-ex-date calendar month. A retained full-book entitlement digest,
an exact book-scoped declaration revision and a durable native reservation bind each preparer
receipt. The posting contract names `AttestationId` and contains no ordinary `ApprovalId`.
`CorporateActionCaseStates.PreparerAttested` is a downstream, content-frozen state; the ordinary
`Approved` state retains its independent-actor guard. Unknown classes and incomplete entitlement
remain ineligible. Runtime activation, business grants and posting authority are separate controls.

`PreparerAttestationEvidenceDtos` adds a separate, optional evidence-task disclosure to packet
and graph reads. Counts are preparer receipts, never financial assertions or Verified Coverage;
unavailable history keeps counts null. Each entry retains the original declaration, assertion and
any later revocation alongside a dated exact/stale/unavailable source assessment. Frozen evidence
exports retain the same disclosure independently of later declaration changes.

`Workstation/SinglePrincipalAttestationDtos.cs` defines versioned preparer assertions separately
from approval receipts. The scope binds tenant, company and optional book; declarations carry a
revision and policy identity; receipts retain the exact subject and source hashes, preparer,
attesting human, origin, confirmation and evidence checks. `SubjectSnapshotJson` preserves the
server-evaluated document operands, with their digest, independently of later review metadata.
Declaration history and revocation records preserve the original receipt rather than rewriting it.
The first HTTP adapter resolves tenant/company scope only; the optional book contract does not
register a book-scoped evidence provider.
`SinglePrincipalAttestationPolicy.Disclosure` supplies the shared label,
"Attested by preparer — not independently reviewed". Neither this decision classification nor
the evidence acknowledgment supplies accounting approval, posting authority or verified coverage.
`ATTEST-DRAFT-CHECK` supports only an exact newly server-bound, retained, non-postable Security
contractual-cash-flow run owned by its original human preparer. Explicit v2 declaration
reaffirmation and the separate default-off host gate are required; legacy/unbound runs and Loan
calculations remain unsupported. The receipt records a preparer check without advancing a
controlled workflow or granting approval/posting authority. This B assertion remains distinct
from the separate native C cash-dividend lane. See the [development disposition](../../docs/product/history/single-principal-attestation-policy-proposal-2026-11-02.md#12-development-disposition--2026-11-12)
for the bounded default-off scope and outstanding W14 acceptance.

Intercompany agreement contracts retain bilateral party roles, descriptive terms, proposal state,
immutable approved versions, evidence hashes and shared capabilities. Authenticated call context
supplies tenant and actor separately from command bodies. Optional ledger agreement ID/version
properties travel together; their conditional signature suffix preserves legacy hashes when absent.
`FundStructureContractsJsonContext` registers the shared registry wire types. See
[intercompany agreements](../../docs/domain/intercompany-agreements.md).

The catalog's explicit `SupportsRecurringFixedIncomeAccrual` capability admits Bond and
StructuredCredit; coupon structure, lot units and valuation treatment do not imply recurring
admission or bypass missing-rate-unit and schedule-posting gates. `FaceValueAccrualHolding` retains
a lot's acquisition facts, daily open share and interest-before-paydown factor. Schedule row
contract 2 retains measured interest segments, their actual reference principal, and unrounded
interest under cash-flow calculation context v5. Older contexts keep their frozen row contracts,
JSON shapes and arithmetic. Shared lot validation certifies the twelve-decimal quote derived from
a governed unit successor's exact allocated basis. Disposal instructions compare selections by
retained ordinal while keeping every field exact.

`SecurityAssetTermsCodecBindings` declares the flat key/member bindings used to generate the
Security Master C# decode and F# writer arms; schema requiredness remains in
`SecurityAssetTermsSchema`. Regenerate both arms together rather than editing generated codecs.

Typed rate-observation contracts retain source text, declared units, observation/vintage dates,
retrieval and construction evidence. `SecurityRateIngestionRules` requires an explicit reviewed
construction; observed fixings, forward assumptions and Treasury par yields are distinct inputs.
Optional quotation evidence declares clean/dirty basis, per-100 convention, quote status and
settlement facts. Bond calculations and settlement consideration can pin a hash-bound immutable
price-selection receipt instead of copying a quote; absent optional fields preserve legacy bytes.

Provider integration identity decisions retain the operator's selected security, matching-evidence
hash, reason and review metadata without rewriting staged source records. Fixed-income capability
rows separate adapter support from tenant-scoped connection, entitlement, freshness and verification
evidence; broad provider coverage does not establish that a particular input is available.

`BondCalculationContext.ObservedFixingReceiptIds` explicitly pins immutable observed-reset evidence
for floating v3 analytics. Its null omission preserves legacy context serialization and hashes.
`BondObservedFixingReceipt` retains the scoped security/version, exact contractual reset, annual
fraction, original typed provider observation, recording actor/time, review justification and hash.
Observed reset evidence is distinct from a forward curve or forecast assumption.

`PriorPeriodAdjustmentSourceDto` binds a newly prepared correction to its retained source journal,
closed period, original effective date, explicitly selected open target period, operator reason,
intent identity and expected inverse lines. Workbench saves retain this server-produced authority;
it does not reopen or modify the source period or grant approval/posting authority.
Its optional `Correction` identifies the immediate posted adjustment being reversed or rebooked,
preserving the original closed-period source as the root across later corrections.

Strategy execution, portfolio and comparison reads expose `FinancingCoverageStatus` and nullable
`RunAttributedMarginInterest`. An unavailable total remains explicit JSON null and carries
coverage warnings into continuity reads. Existing decimal totals remain compatibility fields;
financing comparisons require complete run-allocation evidence. Legacy coverage stays unassessed.

`StructuredCashFlowScheduleEntry` carries an explicit stored row version and serialized measured
interest dates; record equality covers all stored members. Receipt writers retain a frozen legacy
row schema for historical receipts. The catalog declares StructuredNote valuation as fair value
through profit or loss, independently of eligibility for coupon-accrual accounting.

`SecurityRecordRateUnit` reads the optional governed `rateUnit` declaration on scalar-rate
classes that lack schedule anchors. Fraction, Percent and BasisPoints are explicit stored units;
absence adds no default, and older stamped rows keep stray declarations inert. The `rateConvention`
economic module preserves the declaration on replay. An invalid retained declaration refuses
normalization instead of reviving a field default. New unit versions keep calculation-only
companions and swap leg conventions read-only through the schema's authoring flag.

`LedgerCurrencyRounding.RoundCurrency(amount, currency)` rounds to the currency's minor units via `CurrencyMinorUnits` (including 0 for JPY, 3 for KWD/BHD, 4 for CLF/UYW, and 2 for ordinary currencies).

`BondAnalyticsCashFlow.FloatingCoupon` carries v3-only reset evidence: reset date, observed/forecast
status, named index, index and effective coupon annual fractions, spread in basis points, and source.
The optional field and `BondAnalyticsResult.SpreadDv01` are omitted from fixed/zero v1/v2 JSON.
These are calculation display contracts; they do not introduce discount margin or posting authority.

`BondContractualEconomics` owns declared per-100 coupon cash, reference-period stub fractions, accrued interest and discounting time. `BondExerciseEconomics` shares fixed-price whole-redemption dates and cash across analytics and cash forecasts. `BondExerciseNoticeWatch` reads the same scenarios' notice bounds into dated notice windows for the workstation notice watch, refusing every structure fixed analytics refuses; `EvaluateToMaturity` is the same read without the horizon, used by the asset-operations obligation timeline. `BondFloatingRateEvidence` freezes each observed or forecast reset with explicit units, source, spread, cap/floor, principal and accrual fraction. New declared lot previews use `canonical-lot-amortization-v5`; v1–v3 retain their original arithmetic and dispatch. The interim v4 declared model was removed before any instruction was produced and is refused as an unsupported version.

`PrivateCapitalLifecycleDtos` binds approved commitment revisions, frozen per-investor call plans,
funding receipt identities, and notice summaries to explicit tenant/company/entity/fund/book/currency
scope. Posted amounts are observations; caller-supplied totals and generic entity assignments do
not establish commitment authority. Historical journals retain their original contracts and keys.

`PrivateCapitalBankObservationSourceDto` describes a reviewed settled incoming bank observation.
Import commands select an exact Evidence Vault document; they do not accept caller-supplied money
or create a payment. The retained source hash and document identity explain the imported bank row.

`SecurityInterestSupport` supplies the typed `NegativeInterestUnsupported` capability blocker for
unsigned cash-flow, obligation and ledger readers. This is separate from a rate field's validity:
negative fixings and spreads can still produce a supported positive coupon after contractual floors.

`StructuredCashFlowScheduleEntry` equality compares persisted row state, including `RowVersion`
and the measured accrual interval on current rows. A reflection regression enumerates writable
members so adding persisted state without matching equality fails verification.

Economic replay has explicit module homes for commodity quantity units, digital-asset networks,
underlying exposure and exact leverage, settlement methods, raw classification labels, fund-share
behavior and operational pricing/fixing sources. These homes recover class-owned flat fields without
converting their labels or units; operational source names grant no calculation authority.

`Workstation/OperatorTriageDtos.cs` defines personal acknowledgement/snooze, shared assignment,
per-item bulk outcomes and the metadata persistence seam; these commands do not resolve underlying
financial work. `OperatorTriageBulkCommand` carries Assign (with `AssigneeId`), Acknowledge, or Snooze
(with optional trailing `SnoozedUntil`); Unsnooze stays single-item. `Ledger/PostedPeriodComparisonDtos.cs` carries explicit fiscal comparison ranges,
accounting basis/policy/currency, exact decimal changes and posted-journal population identities;
`PostedComparisonMeasureDto` selects Movements (each period's postings, the default) or ClosingBalances
(cumulative postings from the book's earlier periods through each period end).
`WorkstationMetricCard` may carry an optional `History` (`WorkstationMetricHistoryPointDto`: date and
nullable value, oldest first) with a `HistoryBasis`; a null value is a day the source cannot establish.
`LedgerJournalEntryDto.Execution` (`LedgerJournalExecutionLineageDto`) carries the order, fill and
strategy run a posting recorded; absent for entries not posted from an execution. The execution
journal-entries route returns the same DTO for a book's postings from a given fill or order.
`LedgerMonthClosePeriodDto.Version` binds the [month inspector](../../docs/reference/api-reference.md#locked-month-evidence)
to a lock without numeric conversion. `LedgerMonthCloseEvidenceDto` separates journals assigned to the period
from the other journals retained through cutoff. It carries exact decimal text, optional currency evidence
and the identity of the complete snapshot on every page.
`Ledger/FiscalYearClosePlanDtos.cs` carries the read-only fiscal-year close plan: named blockers,
per-period snapshot evidence, pre/post-closing trial balances, posted and proposed closing transfers,
next-year openings and the plan hash (see `docs/domain/fiscal-year-close.md`).

`AutomatedPostingGrantReferenceDto` binds deterministic synthetic fill posting to an operator's
retained tenant/account/book/period/policy/mapping delegation. `AuthorizedSystem` is distinct
from human and assistant origins; the nullable command reference is omitted on legacy commands
to preserve historical fingerprints. Activation and revocation are explicit admin commands,
and neither a grant reference nor a synthetic mark substitutes for durable authority validation.

`BondContractualEconomics` owns declared per-100 coupon cash, reference-period stub fractions, accrued interest and discounting time. `BondExerciseEconomics` shares fixed-price whole-redemption dates and cash across analytics and cash forecasts. `BondFloatingRateEvidence` freezes each observed or forecast reset with explicit units, source, spread, cap/floor, principal and accrual fraction. New declared lot previews use `canonical-lot-amortization-v5`; v1–v3 retain their original arithmetic and dispatch. The interim v4 declared model was removed before any instruction was produced and is refused as an unsupported version.

`CashFlows/` owns the versioned calculation-only cash-flow contracts, exercise/notice resolution, standard make-whole formulas, structured coupon/principal walks, deterministic CPR/SMM/PSA prepayments, and replay verification. The `cashFlowContract` companion reads ahead of existing write ceilings; undeclared terms and existing call/put element shapes remain unchanged. See [contractual projection](../../docs/domain/contractual-cash-flow-projection.md).

`CashFlows/Arrangements/FinancialArrangementEvidence` exports complete hypothetical arrangement
packets and reproduces them with retained calendars and immutable curve snapshots. The packet binds
fees, component totals, capabilities and assumptions in addition to the engine output. Decimal
strings preserve exact operands; strict schema/version/shape/dependency checks refuse incomplete or
altered evidence. Reproduction establishes consistency, not source authenticity, approval or posting
authority. No new economic calculator or server store is introduced. See
[financial arrangements](../../docs/domain/financial-arrangement-builder.md) and the independent
fixtures in `Meridian.Contracts.UnitTests/FinancialArrangementEvidenceTests`.

Canonical amortization v3 is an explicit opt-in for remaining-face treatment and automatic
yield-to-worst comparison. Durable quantities retain booked face: v3 applies current/booked factor
exactly once in addition to partial-disposal quantity scaling. Original acquisition FX remains
fixed. `OpenLotYieldToWorst` prices maturity and complete fixed-price European whole call/put
entries on the regular coupon grid. The minimum maturity/issuer-call yield owns the schedule;
holder put yields remain separately visible alternatives. Selection, all alternatives and the
calculation version are retained and recomputed before posting. Make-whole, exercise windows,
notice/cadence rules, irregular coupon dates and structured cash-flow schedules still refuse.
Historical v1/v2 payloads omit these new fields and retain their original arithmetic and gates.
Short direction is retained on the Expected/Projected accounting event before drafting, and the
lot instruction must match it. Historical Long events omit that field and preserve their bytes.

Provider ownership command DTOs carry a connection request/environment, explicit host provider
selection, or a migration identity/expected generation. Tenant and actor are absent by design and
come from authenticated server context. Credential migration receipts live with the vault contract;
none of these commands expose secret values.

`SecurityEconomicScheduleParser` owns typed factor, principal and coupon-step parsing for cash-flow
resolution, schema/field-edit validation, canonical mapping and PostgreSQL projection. Its result
distinguishes absence, explicit empty ownership and invalid input with original source/row diagnostics.
Calculation entries are sorted and same-date principal payments aggregated; source entries retain
their valid original order for codec replay. No malformed rows or duplicate factor/step dates are
silently discarded. See [dated economic schedules](../../docs/domain/security.md#dated-economic-schedule-validation)
for aliases, precedence, ranges and the shared regression corpus.

`SecurityAssetPackRegistry` owns operational readiness specifications, depth targets, registered
profile-to-class mappings and profile classification keywords. Every catalog class receives a
readiness row; classes without a specialized profile carry a persistent operational-profile review
requirement. Canonical aliases live in `SecurityAssetClassCatalog`; broad legacy vocabulary such as
Debt and SPV is scoped to readiness so it cannot classify imports or accounting records. Securitized
aliases resolve exclusively to StructuredCredit, and BankLoan resolves to DirectLoan.

`SecurityAssetClassNames` holds one constant per Security Master asset class, and the catalog's
descriptors use them. Contracts cannot reference the F# domain, so the constants and the
`InstrumentTypeDescriptorCatalog` family and sub-type labels are copies of the F#
`AssetClassRegistry` table; `SecurityAssetClassFactParityTests` holds them equal to it.
`SecurityClassificationDriftReportDto` and `ISecurityMasterClassificationDriftReportService` describe
the read-only report of active securities whose retained classification differs from the current
taxonomy (ADR-022 amendment 2026-11-18).
`SecurityAssetPackReadinessMappingTests` pins the readiness-only alias table (each alias must name a
canonical class and stay reachable past catalog labels) and requires every catalog class to name
readiness projectors or appear in a reasoned fallback list. The pack registry's policy text
(`AdmissionPolicy`, `LedgerExtensionPolicy`, lifecycle `CapturePolicy`) is informational and gates
nothing: it is read for display and by `ValidateAll`'s own self-checks only.

`SecurityAssetTermsSchema.DeclaredSpellings(key)` returns a top-level term's key followed by every
alias a class declares for it (element fields excluded). Readers that accept "either spelling" of a
term derive the list from it rather than restating it.

`SecurityIdentifierNormalizer` is the single identifier normalization and check-digit authority:
the F# `SecurityIdentifier.normalizeIdentifierValue`, `validateIsin`, `validateCusip` and
`validateLei` delegate to it.

`ReportLedgerAmountBindingDtos` retains generated trial-balance amounts with exact accounting scope
and journal/line identities. Generated amount source evidence additionally carries its original
`SourceScope` and `SourceSubjectId`, so historical opening-balance support preserves its own posted
period while the shared proof drawer and guarded source route remain bound to the selected report.

The source-lineage contract separates optional `IdentityScopeId` (business identity) from
`ComparisonScopeId` (executed comparison policy). Presence preserves an occurrence across policy
changes; absence clears only its current comparison policy. Verified legacy receipts preserve
original lineage IDs, reject changed replays, and refuse ambiguous historical forks. Optional fields
are omitted from legacy JSON. Source clearing never resolves governed casework.

Statement case evidence identifies the originating run, the immutable match artifact, and the
executed tolerance policy with its version and statement date. The matched operands carry separate
record IDs and evidence references. Amounts, quantities, prices, and residuals are invariant decimal
text so clients can retain the precision supplied to the matcher. Split and merge observations carry
the completed match group and the affected prior case IDs. Reviewed bulk execution names a retained
dry run through `PreviewBulkActionId`. Its results carry the reviewed case versions and a reviewed
successor version when supersession affects a separate case.

`Meridian.Contracts.SecurityMaster` owns `ISecurityResolver`, the identity, trading-parameter and
corporate-action query interfaces, and `ILivePositionCorporateActionAdjuster` with its result record.
Execution and Backtesting consume these contracts without referencing Application. The aggregate
`ISecurityMasterQueryService` inherits the three query interfaces, so existing query implementations
continue to serve callers that need the full surface. The former Application query interface remains
removed. Query signatures, retained-history semantics, and serialized payloads are unchanged.

Configured and unconfigured Application hosts expose their aggregate query through the narrow
interfaces while preserving caller-supplied registrations. Deprecated Application resolver and
position-adjuster contracts bridge older hosts and custom implementations to these canonical types;
new consumers should import `Meridian.Contracts.SecurityMaster`.

`LoanPortfolioSummaryDto.CurrencyTotals` carries separately denominated lending and collateral
balances. `TotalCurrency` identifies a single-currency scalar summary; mixed-currency legacy
scalar totals are `null`. These amounts do not imply an FX conversion. Loan currency and status
enums follow the host JSON options; browser wire normalization accepts their numeric values.
Amounts for `Other` or undefined currency values are unavailable, including within currency groups,
because those values do not establish a comparable denomination.

The class-aware economic replay bridge refuses Equity fallback when the legacy flat payload is
missing. The old economic family cannot reliably distinguish common, preferred and convertible
preferred shares or recover their complete terms. Retained flat payloads remain authoritative and replay unchanged;
historical incomplete events require authoritative terms recovery.

`GetRecordedByIdentifierAsOfAsync` separates the recording cutoff from identifier validity and
resolves only retained event identifiers and alias revisions. It returns no match for missing or
ambiguous historical identity and never substitutes current projections. Compatibility lookups can
use later alias corrections. Backfilled pre-038 aliases have an explicit history-availability
boundary; omission before that boundary is missing evidence, not proof that the alias never existed.
These timestamps supply eligibility among rows read now, not historical commit visibility or a
transaction snapshot. A later commit can change a repeated query with the same cutoffs.

`SecurityTermsEnvelope` stamps asset-specific terms with `termsFormat` (flat, economic or custom
profile) and a per-asset-class `assetClassTermsVersion` taken from `SecurityAssetClassCatalog`.
Each class writes up to its `TermsVersion`; S2 document stamps start at `GetStampFloor` and rise only
for populated versioned terms. It reads through `ReadsTermsThrough`, which an expand step
raises with `ReadableTermsVersion` (ADR-024, readable before writable). Terms stamped above the read
ceiling fail loudly; terms stamped above the write version, or populating a term introduced above
it, are read but refused on write (`EnsureWritableAsAssetSpecificTerms`, `TryGetWriteRefusal`; a
write that declares a non-flat `termsFormat` is refused with what to submit), and profile envelopes
are checked by stamp only. `TryGetReadRefusal` returns the read guard's refusal,
with its exact text, without throwing. `SecurityVersionedTerms` names the versioned containers
(`ScheduleConventionsKey`, `CallScheduleKey`, `PutScheduleKey`) and holds the one predicate that
decides which of them a payload decodes (`Decoding`, `SecurityVersionedTermDecoding.Decodes`): a
read decodes a container at or below the row's own stamp, a write at or below the class's write
version, and a profile envelope none. It also holds the one block reader and the tri-state declared
reads (`None`, `Declared`, `Unreadable`), so the mapping and the cash-flow engine agree on what a
row declares (the schema validator only gates the container); `ScheduleConventionTerms` mirrors
the F# record. Economic modules a flat conversion cannot
express travel under the reserved `retainedEconomicTerms` key and fold back on the next economic
rebuild. Reserved envelope keys are rejected as user-editable term fields.
`SecurityMasterEventEnvelope` carries `PayloadType`/`PayloadVersion`;
`SecurityMasterEventPayloads.EnsureReplayable` refuses unknown or newer payloads.

`SecurityMasterCanonicalWithdrawn` records when independently retained registry evidence keeps an
internal canonical key after Security Master withdraws its input authority. That spelling no longer
resolves as a canonical input; independent identifiers and provider mappings remain available.
The Security Master reconciliation writer also uses this state when no unique current primary
exists, retaining current mappings through a hidden internal carrier. Ordinary registration ignores
caller-supplied Security Master ownership and withdrawal flags.

`SecurityMasterClosePrices` describes immutable account/book/UTC valuation-date close-price
sets, retained selection observations and quote units, supported overrides, visible blockers,
linked correction versions and independent reviewer approvals bound to a snapshot digest.
`AccountCashForecastDtos` retains account/book-scoped settled balances, expected/observed flow
versions, separate economic/settlement/receipt dates and declared dated FX direction. Forecast
certification conveys cash evidence reconciliation and never payment authority. These shared
contracts use dedicated source-generated JSON contexts. See
[account oversight evidence](../../docs/domain/account-oversight-evidence.md).
Close-price evidence validation retains a dispersion blocker when its derived percentage exceeds
the decimal range, so immutable retention and approval checks agree on unsupported calculations.
An optional close-price creation `RequestId` binds the snapshot identity to a normalized command.
`CreationCommandDigest` and `RequestedKnowledgeAsOf` let durable validation reproduce that command,
including whether its knowledge cutoff was explicit or chosen at capture. Absent metadata is
omitted from canonical JSON, preserving legacy snapshot and approval digests.

`LotQuantityBasisRules.Permits` states which quantity basis an acquisition of a Security Master
class may use: `Face` only for classes whose catalog `LotUnit` is `FaceValue`, `Units` for every
class. The ledger acquisition reference authority enforces it against the locked security.

Canonical acquisition facts and lot instructions retain an explicit `OpenLotDirection` while
quantities remain non-negative. Historical `Long` is the omitted zero value, preserving existing
JSON and receipt fingerprints; `Short` is serialized explicitly. The contract can describe a short
lot for calculation and shadow comparison, but current posting instructions, amortization,
capital returns and successor transformations refuse short accounting until their direction-aware
authority is implemented and reviewed.

`AssetAcquisitionTermsCompletionDto` is an optional supplement on
`PostPostingRuleJournalCandidateRequestDto`. It supplies only the missing amortization method and
yield of an immutable legacy face-acquisition draft. A supplied supplement must explicitly select
a method; omission is rejected. Its typed review subject is produced by
`ApprovalSubjectId()` from the exact draft fingerprint, lot ID and selected terms. Omission keeps
the old request wire shape; historical spine snapshots and approval subjects are unchanged.
Completion does not grant posting authority without the original draft, independent approval,
current period/position checks and atomic journal/lot commit.

`Ledger/LedgerAccountOpeningDtos.cs` defines the review and posting of one account's opening balances and lots.
While blocked, draft costs may cover only the resolved lots. The attestation describes a preview until
`Status` is `Posted`. The posted receipt identifies the cash journal or the first lot journal for a cashless opening.
The optional `JournalEntryId` on a posted lot identifies its acquisition in the same period.
Posted positions carry `LotQuantity` from the journals. Their `StatementQuantity` is null and
`Matches` denotes acceptance at posting time. A same-date repeat returns the original receipt
with an explanatory entry in `Notes`.
`LotFileListIncomplete` signals that the recent file list could omit a retained file.

`Ledger/LedgerStatementTradesDtos.cs` defines the review and posting of purchases and sales from accepted statements.

`Ledger/LedgerYearTaxRecordDtos.cs` defines one book's tax record for a calendar year. Amounts are plain decimal text.

`Ledger/LedgerDisposalTaxDtos.cs` defines shared, server-derived disposal and parcel tax results for
the journal tax-results read route. It separates economic/recognized gain and deferred loss, exposes
effective holding starts and exact retained policy revisions, and distinguishes settled, provisional,
and missing-evidence states. Nullable amounts represent unavailable evidence rather than zero;
`EvaluatedAt` is read time and `ReEvaluationRequired` does not claim tax finalization occurred.
Tax-result amounts and parcel quantities use invariant decimal strings on the wire, preserving
large values and fractional precision; absent evidence remains `null`.

`Ledger/ConsolidationDtos.cs` defines the two-entity same-currency request, retained source/version
evidence and shared gross/proposed/posted/consolidated read model. Manual journal drafts retain
server-owned consolidation evidence, digest and required-evidence marker across the existing review
lifecycle. Proposed balances and unmatched amounts are distinct from posted accounting truth.

`Workstation/OnboardingDtos.cs` defines bounded onboarding scope, owner criteria, exact source
snapshots, consecutive comparisons, difference assignments, independent review decisions and frozen
readiness packets. Account populations use financial account GUIDs; financial comparisons use
decimal amounts, explicit currencies and nullable missing values. Scope is immutable, mutations
carry expected versions, and approvals refer to a particular data revision. These contracts convey
read-only support evidence and never grant accounting or external posting authority.

`Workstation/OnboardingShadowDtos.cs` adds shadow-mode onboarding (W11-SHADOW-001): shadow-book
designation, incumbent opening-balance import requests and the opening reconciliation report,
classified difference explanations, per-period agreement summaries, the hashed parallel-run
certificate, the promotion decision and a hash-chained shadow audit entry. `IBookOfRecordGuard`
answers whether a ledger book may act as the book of record; a shadow or withdrawn-trial book may
not. `InitiatePaymentRequest.LedgerBookId` binds a payment intent to a book (the server-bound tenant and
company are JSON-ignored), and `PendingPaymentDto` carries `TenantId`, `CompanyId` and `LedgerBookId` so
approval can consult the guard. `InitiatePaymentRequest.Direction` and `ExternalBankAccountId` are
supplied together or not at all and are retained unchanged on `PendingPaymentDto`; a bank transfer
is refused for an approved payment that lacks them or differs from them. `StatementRunCreateDto.ResolvedAccountingScope` is likewise server-only. New fields on `OnboardingDtos.cs` are omitted from JSON when unset so retained hashes still verify.
`OnboardingComparisonDto.OpeningKinds` scopes an opening import to the kinds it supplies, and the opening
report carries per-source summaries (`OnboardingOpeningSourceSummaryDto`), each line's source, and the
required kinds still uncovered.

`Ledger/AccountingClosePreparationDtos.cs` describes immutable close template versions, explicit
calendar deadline rules, owner mappings, authoritative target previews, and retained creation history.
Create requests identify a retained preview and idempotency key rather than asserting dates or book
policy. `ClosePeriodPlanConfigurationDto.Preparation` preserves server-owned template lineage and
authoritative period bounds; public configuration JSON cannot supply that lineage. Explicit empty
task dependencies remain empty through `CloseTaskConfigurationDto.HasExplicitDependencies`.

`AccountingReportPackageRequestDto` carries the package's financial inputs (`BeginningCapital`,
`Contributions`, `Distributions`, `RealizedGainLoss`, `Nav`) as nullable decimals and `Currency` as a
nullable code, with no defaults. An omitted or null input means "not supplied", never 0 or USD; an
explicit 0 is a supplied value. The builder rejects a request that leaves any of them out.

`TradingBrokerageRecoveryDtos` extends shared Trading readiness with nullable broker balances,
currency, observation/attempt/success timestamps, completeness and blocking reasons, plus affected
account-scoped strategy runs. Existing execution-reconciliation DTOs remain the discrepancy source.
Recovery requests carry only the local account ID; provider and external identity are server-resolved.

`WorkstationTradingPayload.ManualOrderEntry` (`WorkstationManualOrderEntry`) tells the order ticket
whether manual orders can route on the active path and, if not, why (live manual orders need a
reviewed manual-intent authority contract). `WorkstationTradingOrderRow.Origin` names who originated
each working order (the OMS `OrderCommandOrigin`, by name). Both are optional and default to absent.

Canonical amortization adds an optional `Amortization` input to lot instructions and basis adjustments, omitted when absent to preserve retained fingerprints. `OpenLotAmortization` binds reviewed canonical lot and versioned Security Master evidence, delegates shared straight-line/constant-yield kernels, and retains annual decimal yield and acquisition FX. V1/v2 unsupported structures and missing terms fail closed, including any populated or malformed `callSchedule` or `putSchedule` (an empty list declares none) and any populated `scheduleConventions` value, a malformed string, number, boolean or populated array included (null, `{}`, `[]` and an object or array with no populated member declare nothing). These declared schedule terms are checked in every source the cash-flow resolver reads and under every casing, so an unset spelling in one source never hides a declared one in another. Optional reversal inputs retain the original batch, journal and pre-posting lot snapshot; absent reversal fields preserve earlier wire fingerprints. Contract validation binds complete approved correction lineage and rejects disposal prices before drafting.

For a retained amortization reversal, current hash-bound reference evidence proves identity and
currency while the original before/after snapshots determine the inverse. A known Inactive status
or changed effective window does not recalculate or prevent that inverse. Unknown status, missing
identity, changed currency and stale evidence still refuse. Ordinary amortization and rebooks
require Active reference terms and evidence effective on the calculation date.
Later reference observations retain their actual evidence dates through correction projection,
drafting and posting. Only the exact reversal's reviewed Security Master evidence receives that
exception; acquisition, event and approval evidence keep their existing date requirements.
Constant yield counts contractual calendar coupons for monthly, quarterly, semiannual and annual
schedules, including month ends and leap dates. Day-count fractions interpolate within the current
coupon period; they do not determine the number of coupons. Calculation model v2 refuses odd
schedules and schedules exceeding 1200 periods, and retained yield must reconcile to the acquisition
price even at maturity. The public `FaceValueLot.ConstantYieldAmortizedBasisAsOf` kernel additionally
supports an odd (short) first period for mid-period acquisitions: coupons are generated backward from
maturity, the stub is discounted with its day-count period fraction, the clean acquisition price
excludes purchased accrued interest (`coupon × (1 − f)`), and a retained yield must reconcile through
the same odd-period pricing. Its 30E/360 ISDA fractions use contractual maturity for both the stub
and reference-period endpoints, preserving the final-February termination exception while leaving
intermediate February coupons under ordinary month-end rules. Odd last periods are not modelled. Posting odd-first schedules requires a
new governed calculation version.
New instructions identify calculation model v2. Retained JSON without a calculation version keeps
the original v1 calculation and serialized shape for receipt replay; unposted legacy instructions
require a fresh preview. Unknown calculation versions are refused.

`Etl/IEtlStagingStore.cs` lets source adapters retain imported streams through an injected
persistence port without referencing the Storage implementation.

`Workstation/CrossScreenCountsDtos.cs` carries the counts more than one screen shows (open orders,
provider health and open breaks) with the definition each was counted with. A count the caller may
not read, or whose source is not registered, is null, so clients show "—" rather than a substitute.

`Workstation/KpiDefinitionDtos.cs` carries the headline-figure catalog: each figure's id, label,
population and comparison basis (null when the figure carries no change), so the browser and WPF
state a figure with the same name over the same population.

`Workstation/PeriodComparisonDtos.cs` carries prior-period comparisons for NAV, run attribution
and the cash ladder (`PeriodComparisonDto`: status, the two windows, lines and notes on what the
figures include) and `PeriodChange`, the one variance rule every comparison uses: change is current
minus prior, percent divides by the absolute prior, and a zero prior has no percent. The posted
ledger comparison uses it too. `AssetOperations/PortfolioCashLadderDtos.cs` adds the optional
`IPortfolioCashBalanceHistoryProvider` for opening cash at an earlier date.
`IAssetOperationsQueryService.GetOperationsAsOfAsync` projects operations at a
`BondCalculationContext` cutoff; its default falls back to the current projection, and
`SupportsTermsAsOf` says which one a service gives.
`Workstation/FundNavTrendDtos.cs` carries ledger NAV at recent month-ends (`FundNavTrendDto`), with
long, short, gross and net securities exposure on each point.

`Workstation/OperatorScopePreferenceDtos.cs` carries the signed-in operator's default operating
scope (symbol, fund account, run, provider and date dimensions, plus the optional legal entity and
fund dimensions `EntityId`/`FundId`, appended last), which browser and WPF apply when a session opens
with no scope in its link or local storage.

`Workstation/OperatorPreferencesDtos.cs` carries the signed-in operator's presentation preferences
(`/api/workstation/operator/preferences`): appearance, density, display time zone, the
page-descriptions setting, browser shortcut overrides keyed by binding id, and WPF desktop shortcut
overrides (`DesktopKeyBindings`, `OperatorDesktopShortcutDto` with WPF key and modifier names) keyed
by desktop action id. Every value is optional; null means nothing is stored and the client keeps its
own value. The desktop owns `DesktopKeyBindings`: a save that leaves it null keeps the stored set,
and an empty set means every desktop shortcut is on its default. `Notifications`
(`OperatorNotificationPreferencesDto`) holds the pop-up switch, five notification types and quiet
hours as `HH:mm` times in the display time zone; unset values keep the client default. The values
are display-only. `OperatorPreferenceVocabulary` holds the shared appearance (`system`, `light`, `dark`)
and density (`compact`, `default`, `spacious`) values that the host store validates against and both
clients map to their own types.

`Workstation/WorkstationScopeOptionsDtos.cs` carries the entities, funds and fund accounts the
calling operator may scope to (`GET /api/workstation/scope-options`), with each fund's visible
entities and each account's fund and entity. Field names match the summaries in
`OrganizationStructureGraphDto`, so one client parser reads both. A relationship that would name a
fund or entity the caller may not see is null, and every list may be empty. On an account,
`FundWithheld`/`EntityWithheld` (appended last, default false) are true when that null hides a
fund or entity that exists but is not visible to the caller; they never carry its id or name. Its source-generated
`WorkstationScopeOptionsJsonContext` is registered in the Ui.Shared endpoint JSON options.

`Workstation/PerformanceReturnDtos.cs` defines `PerformanceReturnFigureDto`, the single labeled
return figure (W10-PERF-001): convention, status (`Reported`, `ProForma`, `ReviewRequired`),
period, currency, source and reasons, with a null `Value` whenever no single number may be shown.
`BrokeragePortfolioPerformanceDto` carries `ReturnFigures` alongside cash-adjusted change. Both
require comparable amounts within one currency. `BrokerageCashFlowSummaryDto.CurrencyTotals`
carries signed components and decimal-string amounts by currency. `BrokerageValueBridgeDto` explains
the change between two recorded balances; its opening value plus its lines equals its closing value,
and no amount is given when an input is missing. Read the nullable legacy
totals only when present. `FundAccountBrokerageBalanceSnapshotDto` distinguishes absent cash,
equity and buying power from zero. See [brokerage sync](../../docs/operators/brokerage-account-sync.md)
for link, discovery and activity coverage semantics.

`BrokerageActivityCoverageReportDto` describes observed reads with half-open UTC intervals.
`Covered` applies to a bounded interval only. Other states distinguish incomplete and unsupported
reads, missing evidence, explicit gaps and open-ended requests. Per-account
`HasDuplicateLink` applies to the authorized household returned by that request. Browser
clients must respect withheld currency totals even when narrowing the visible rows.

`Workstation/RecurringJournalDtos.cs` publishes one exact-scope occurrence projection for browser
and WPF Accounting queues. It carries retained schedule/template versions, source evidence
references, authoritative draft approval status, blockers, lock owner and governed reopen path.
`ManualJournalEntryDraftDto` additionally retains recurring provenance JSON, digest and a required
evidence marker; these server-owned fields persist through the existing human approval lifecycle.

Provider connection API and configuration DTOs retain optional `TenantId` and `CredentialEnvironment`
alongside connection and external-account identity. These additive fields preserve server-owned
credential scope across both workstation lanes. They are not accepted as tenant authority in the
connection creation request; absent fields remain unassigned legacy ownership.

External GL import summaries optionally retain `TrialBalanceBasis`: the provider's
income-statement year start, income account codes and retained-earnings identity.
It is distinct from the requested journal period. Reconciliation rows optionally
retain gross `PeriodDebit`/`PeriodCredit` for export review, independently of report
balances. These additive fields are omitted when absent to preserve legacy payloads.

Bank-statement lines retain optional source `LineSequence`, header `StatementRevision`, and
`StatementAsOfDate`; absent historical metadata stays omitted from JSON. Ingestion requests
declare a positive statement revision (default 1), and corrected statements use a new batch identity
and higher revision. These fields preserve financial authority independently of arrival time and UUIDs.
`StatementDate` exposes the retained header date, with the legacy value-date fallback. Banking and
governance forecast current/closing cash balances are nullable when independent evidence is unavailable;
aggregate forecast balances remain unavailable if any account lacks a supported current balance.

Reconciliation queue items optionally retain `Lineage`: a stable source identity, occurrence identity,
first/last observation and successful-run clearing evidence. This metadata is omitted when absent
so legacy integrity-checked snapshots keep their serialized shape. Source clearing is distinct from
governed disposition, sign-off and close readiness.

Three-way reconciliation snapshots optionally retain `Fills` (`ThreeWayFillDto`, exact-string
decimals, with broker activity/order, client order and journal entry ids) and `FillCoverageComplete`.
Checks optionally retain a `Classification` and `EvidenceIds`. Absent values deserialize as empty or
null, so receipts retained before fill matching keep their meaning. `CorporateActions`
(`ThreeWayCorporateActionDto`) is omitted when null, so earlier source files keep their content hash;
null means no evidence was captured, not that there were no corporate actions.

Ledger commands add optional `AccountingPostingCommandDto.Actor` and
`CreateLedgerPeriodRequest.CreatedBy`. Public command boundaries stamp authenticated identities;
callers cannot use these fields to replace that identity. Absent values stay explicitly unattributed
and are omitted from JSON, preserving the serialized shape of legacy posting fingerprints.

Lifecycle route contracts distinguish sanitized unauthenticated readiness/liveness probes from
authenticated comprehensive health and status payloads. The ASP.NET Core workstation host is the
single monitoring transport owner.

`Api/ProviderCatalog.cs` exposes six provider-factory inventory flags: `SupportsStreaming`,
`SupportsBackfill`, `SupportsSymbolSearch`, `SupportsCorporateActions`, `SupportsOptionsChain`,
and `SupportsBrokerage`. Backfill, symbol search, and on-demand corporate actions are additive
fields; the application projects them from the same descriptor slots that register built-in
factories. Provider IDs in the application catalog are canonical (`ibkr`, `nasdaq`), while
ProviderSdk resolves accepted configuration aliases before the projection. Contracts keeps its
static fallback independent of concrete adapters. Factory inventory alone supplies no readiness
or entitlement proof: `MarketDataCapabilities` retains the provider's feed, pacing, entitlement,
timestamp, and quality declarations. Historical dividend/split evidence does not imply an
on-demand corporate-action factory. `ProviderCatalogCompositionTests` validates these fields and
metadata through the actual public application registration path.

`Api/IProviderCatalog.cs` exposes host-owned provider metadata to endpoint, routing, and backfill
services. `RuntimeProviderCatalog` retains its owning registry callbacks; the built-in fallback
reads only fixed metadata and never consults another host's legacy process-wide callback binding.

Operations Continuity journal candidates carry a typed `Provenance` origin mark into the posting
command. Omitted marks remain `Real`; seeded or simulated evidence must be explicitly marked,
and the governed ledger boundary rejects mismatches.

The unified `OpenLotSuccessors` contract also admits one whole-unit same-security forward/reverse
split successor and one stock-merger unit successor. Those one-target transfers carry original and
current bases exactly; exchange/refunding retain their independent currency allocations and final
residuals. New successor acquisition facts retain immutable `CorporateActionLineage`, including
projected event and stable source-action identities, action date, predecessor identity/version,
allocation, role and reporting tags, even after relief. Immutable predecessor receipts certify the
full ancestor chain, so re-reviewing the same source action under another case/version cannot apply
it again after an intervening action. Historical absent source-ID or lineage fields retain their
wire shape; source-event evidence resolves stable identity for ancestry certification without
rewriting retained instructions or fingerprints.
Historical origin compatibility requires the retained projection to omit its stable source-ID
field. An explicit source identity requires complete successor origin; new writes stay strict.
The reviewed instruction remains unchanged for replay. An optional amortization `Continuation`
binds the immutable birth exchange and immediately preceding ordinary v2 amortization receipt.
It admits a one-for-one face-lot Reg S/144A exchange only when the retained successor reference
still matches and both securities' economic terms are identical. The original acquisition schedule,
annual yield and FX remain authoritative; this does not establish a new yield or maturity schedule.
The separately versioned continuation is omitted from historical JSON when absent. Other successor
types, chains, changed references and predecessors without that retained amortization remain blocked.

## Shared close and lot convergence

`OpenLotSuccessorInstructionDto` retains the reviewed corporate-action projection, exact
predecessor snapshot, and create-only successor snapshots with Security Master hashes/versions and
book-position versions. `OpenLotSuccessors` supports a cashless Reg S/144A exchange into one lot
and advance refunding into refunded/unrefunded face lots. It allocates original acquisition and
current carrying basis separately in transaction and functional currency, assigns the final
residual exactly, and preserves acquisition FX, holding dates, face terms and source evidence.
The same atomic contract accepts the registered non-taxable spin-off allocation: a unit parent
closes into a new lot in its original security/position with unchanged open quantity, plus one or
more separately identified child lots. Every target carries an approved positive allocation,
original/current transaction and functional basis, acquisition FX and holding period. Independent
currency residuals go to the final target. Dividend/purchase recipes, linked cash cases and new
holding periods cannot use this carried-basis path; taxable spin-offs remain outside it.
`OpenLotValidation` reconciles a retained functional basis to transaction basis times acquisition
FX within one minor unit of the functional currency and never less than 0.01, so a basis rounded
to whole yen or won is accepted while a two-decimal currency keeps the one-cent bound.
Only the refunded successor receives `ScheduleD`; unsupported action or allocation shapes fail
validation. Optional instruction fields are omitted when absent to preserve earlier payloads.
Successor lot labels must already be trimmed before fingerprinting or drafting, remain distinct,
and cannot reuse the predecessor label. Persistence must retain the exact reviewed label rather
than changing it after approval. Sibling lots, securities and book positions must be distinct; the retained
spin-off parent and same-security split may reuse the predecessor's security/position, with a new
durable lot identity and label. Reg S/144A exchange requires the `Successor` role.
Every successor must receive positive functional
carrying basis before journal drafting, including the final residual. Currency-specific allocations
share `Ledger/CurrencyMinorUnits` with the corporate-action projector, including four decimals for
CLF and UYW; original acquisition and current carrying bases retain independent currency rounding.

`OpenLotCapitalReturnInstructionDto` retains the reviewed return-of-capital projection, exact
canonical lot and source reference version/hash. It binds the approved carrying reduction to
functional basis and the independently reviewed `BasisAmount` to acquisition-currency basis;
neither value is a tax-basis determination or a new FX translation. The transition preserves
quantity, acquisition facts and holding date and refuses reductions beyond either remaining basis.
Optional capital-return fields on the event spine, posting command and basis adjustment are
omitted from historical JSON when absent.

`OpenLotFactorPaydownInstructionDto` (`Accounting/Lots/OpenLotFactorPaydown.cs`) retains a reviewed
MBS/ABS factor paydown over every lot open in one security/position scope: the canonical
`AssetAccounting.CorporateAction` event whose identity is the projector's deterministic
`FactorPaydownProjectionIdentity.EventId`, its lineage, the versioned scope, the prior and new
factor, the position principal and the per-lot allocation (`OpenLotFactorPaydownLotDto`: expected
lot, expected current factor, principal, both bases after relief, ordinal).
`OpenLotFactorPaydown.Allocate` requires the position principal to equal the lots' held par face x
(prior - new) rounded once to `CurrencyMinorUnits`, spreads it by largest remainder (each lot's raw
share truncated, the leftover minor units to the largest remainders, ties to the later lot in the
given order), so every lot's principal is non-negative, at most its raw share rounded up, and the
lots sum to the position exactly, and relieves each lot's basis pro rata (`basis x new / prior`,
rounded once in the lot's currency), so across several lots the currency rounding is part of the
realized result. `Project` re-runs that allocation, requires equality and returns each lot at the
new factor with its version advanced, closed when the new factor is zero. V1/v2 `OpenLotAmortization`
refuses a lot that holds a `CurrentFactor`; explicit v3 remaining-face policy supports it. `RealizedResult` is principal less functional basis relieved;
`Components` exposes principal, basis relieved and realized gain/loss to Rules Studio's
`LotMutationComponent` formulas. Same-currency Long face lots only. `OpenLotDto.CurrentFactor`
(omitted when null) and `FaceValueLot` now admit a factor of zero for a fully repaid pool; a
successor must inherit its predecessor's factor. Optional factor-paydown fields on the event spine,
lot mutation, posting command and basis adjustment are omitted from JSON when absent, so retained
fingerprints are unchanged.

`AssetLotMutationInstructionDto.DisposalSalePrice` optionally retains the original disposal quote
through governed drafting and posting. It is omitted from JSON when absent so existing retained
event payloads keep their shape. Aggregate-only instructions do not claim an original quote.

`Workstation/CloseReadinessDtos.cs` defines the declared five-dimension close scope, required contributor posture, and owner/record-linked blockers. `Accounting/Lots/` defines security-identified decimal lot views with retained acquisition currency, FX, basis, and evidence; this is an additive migration contract, not a legacy-writer cutover.

`OpenLotBackfillDtos` adds retained acquisition-source packets, independent review, a durable exception queue, and versioned application receipts. Apply accepts a retained source identity rather than replacement acquisition facts. `MarkFreshnessDtos` carries one server decision per position, including observation date, age, policy version, and blocking reason; absent assessments remain review required. Close plan transports retain workflow, account, and evidence-version stamps for declared-scope validation.

`PrepareFactorPaydownRequestDto` carries operator factor/source assertions without caller-owned
actor or tenant fields. `FactorPaydownPreparationDto` binds the exact lot/account preview to a
fingerprint; `CreateFactorPaydownDraftRequestDto` requires that fingerprint before server-side
repreparation and governed candidate creation. Component and nested decimal response values are
exact strings on these HTTP routes, and factor input fields accept decimal strings.
Optional `AssetAccountingEventSpineDto.PreparationRevision` links a freshly reviewed, undrafted
factor preparation to its exact prior spine version and canonical fingerprint. The link records
the authenticated preparing actor, time and reason; absent links preserve historical JSON.
The non-positional init property preserves the original constructor/deconstruction signatures and
the serializer order of previously populated links as well as historical null-link snapshots.
Recovery keeps the same economic event, factors, evidence and owner identity. Drafted and posted
authority cannot enter this transition, and ordinary lifecycle appends preserve the retained link.
`ManualJournalEntryDraftDto.AssetAccountingDraft` retains the exact typed asset candidate and source
fingerprints in the review queue. It is omitted on historical manual drafts and cannot be introduced,
removed or edited by a client. Submission preserves it. Optional `AssetAccountingApproval` retains
the actual authenticated decision bytes/hash and exact candidate scope; `AssetAccountingPostIntent`
binds the original command before canonical posting; `AssetAccountingPostingResult` contains only
the actual durable financial receipt. These fields are omitted when null on legacy drafts.
`AssetAccountingDraftCapabilitiesDto` is caller-, scope- and version-specific; missing/unknown
protocols remain read-only. Pending post commands must be retried unchanged, including their
original optimistic version. Approval/posting require the same independent certified operator;
financial edits and generic corrections remain unavailable for asset-linked drafts.

Use `BondPricingMath` for receipts naming `bond-pricing-math-v1`. Analytics versions 1 through 3
retain that pricing version, including its discount bounds on zero payments. New F# yield
and scenario calculations name `BondPricingMathV2.ModelVersion` (`bond-pricing-math-v2`).
V2 validates the original schedule, excludes zero amounts before discounting and only
returns a yield after the shared solver passes its price tolerance.

`FixedIncome` contains explicit calculation contexts, typed analytics and settlement results, bounded reference pages and hash-bound migration commands. Prices and accrued interest are per 100 face; yields are annual fractions. Shared bond pricing math supplements historical lot calculations without changing their retained model versions. `DiscountMath` is the one home for discount-factor arithmetic: the double-first yield factor behind `bond-pricing-math-v1` and the decimal-first contractual factor whose operation order is part of retained `contractual-cashflow-v1` packet hashes; the two are deliberately separate entry points. Rounding boundaries are likewise deliberate: lot amortization basis is carried to twelve decimals (it is a basis, not cash), bond settlement cash rounds to the currency's minor units through `CurrencyMinorUnits`, and posted ledger lines use `LedgerCurrencyRounding` (two decimals, away from zero) because every journal line in the book shares that policy; a currency-aware ledger line policy is a separate reviewed change, not a per-path exception. `ContractualCashFlowJsonContext` is the source-generated serializer for every contractual cash-flow shape that is hashed or retained; the input and output digest records name exactly the members that form a run's identity, and the pinned hash test in the Contracts unit tests guards those bytes. Missing economics returns blockers instead of inferred financial defaults.

## Purpose

`TenantScopeEnforcementOptions.ConfigurationKey` names the supported `TenantScopeEnforcement`
setting; host composition defaults to strict and honors its environment override. Compatibility
mode is an explicit migration posture. Missing request/session authority cannot be replaced by
client-supplied tenant IDs or an ambient worker scope.
The application-setting parser accepts only the documented canonical values; the environment
parser retains its legacy aliases separately. `TenantReadPredicate` uses the same resolved-tenant
definition for rejection and filtering: `all` is unresolved. Strict mode refuses it, while explicit
deployment-boundary compatibility leaves an unresolved caller unfiltered so migration does not
hide records already attributed to real tenants.

`Coordination/IExecutionLease.cs` defines execution-scoped ownership. A unique run owner can
execute a side effect only while the coordination store excludes lease transfer. Managers or
stores that do not implement this capability throw rather than falling back to a check followed
by an unprotected action. This service contract does not change workstation transport payloads.

Meridian contracts contains shared DTOs and cross-layer contracts used by host, services,
dashboard, and WPF.

## Layer responsibility

`SecurityAssetTermsSchema.ElementFields("Swap", "legs")` declares the serialized swap-leg
field names and types. Codec tests compare this nested contract with persisted terms and the
cash-flow reader so a top-level `legs` array alone cannot conceal missing leg economics.
`ElementFields` also declares the twelve-member `scheduleConventions` shape under
`Bond.scheduleConventions`, `CertificateOfDeposit.scheduleConventions`,
`StructuredCredit.scheduleConventions` and `Swap.legs.scheduleConventions`, and the shared
twelve-member call entry and nine-member put entry under six paths: `callSchedule` and
`putSchedule` on `Bond`, `CertificateOfDeposit` and `StructuredCredit`. `WritableFields` (what the
registry, term blocks and field edits offer) now includes these top-level containers at the raised
Bond/CD/StructuredCredit ceilings; swap-leg conventions remain readable ahead. `PopulatedTermsAbove`
still guards containers introduced above a node's writable ceiling, and `ScheduleTermsWriteRules`
checks populated declarations. Its `Validate` and `ValidateDeclarations` overloads that take the
retained terms apply the rules added on 2026-11-02 (E4, E7, E9a/b, E10d, C1a, C5c and the
strict-walk checks) only to a root container the write introduces or changes; the overloads without
them treat the write as a create (ADR-025, declared-schedule write-rule gaps). The members of a container introduced above version 1 are frozen once readable:
`SecurityAssetClassTermsHistoryTests` compares each one with the committed
`tests/fixtures/security-master/terms-element-shapes/versioned-containers.json` fixture, so a
member added later needs a new container key at a new readable version.

A term field that names something the instrument depends on declares its role with
`LinksUnderlying` (`SecurityAssetTermField.UnderlyingRole`): an underlying, reference entity or
obligation, index or collateral, at the top level or inside an element shape (a swap leg's `index`,
`Equity.convertibleTerms.underlyingSecurityId`). `SecurityUnderlyingLinkDeriver` builds the derived
underlying graph from those declarations alone, one link per field, and
`SecurityUnderlyingRoleCoverageTests` fails on a reference-shaped field that declares no role.

This module owns stable transport payloads, compatibility-safe DTOs, and shared schema objects.
Consumers depend on contracts; contracts should not depend on host, UI, application orchestration,
or provider implementations.

Reconciliation break-queue statuses serialize as text (`Open`, `InReview`, `Resolved`,
`Dismissed`, and `SignedOff`) for browser and desktop consumers. The shared enum converter also
accepts older numeric status payloads; persisted queue records already use text statuses.

## Key folders and files

- `Integrity/` - the canonical SHA-256 digest contract. `Sha256Digest` is the single required seam
  for digest validation and comparison; do not add a local `IsSha256`/`FixedHashEquals` helper.
  It keeps three questions apart on purpose: `IsCanonical` enforces Meridian's canonical form
  (64 lowercase hex) on write and certification paths, `IsWellFormed` accepts any 64 hex characters
  for read paths, and `Compare`/`FixedEquals` decide whether two digests denote the same bytes.
  Comparison is case-insensitive, because hex casing is a presentation detail and not a security
  property, and it reports a malformed digest distinctly from a genuine mismatch so callers can stop
  surfacing a data-hygiene problem as an integrity failure.
  Its span-destination `ComputeBytes` overload writes the same 32 SHA-256 bytes while reusing a
  private provider per thread. Each successful call resets the provider; hashing failures discard
  it. This synchronous path allocates no managed memory after the thread's first call.
- `Lifecycle/` - shared runtime state, readiness-check, shutdown-operation, shutdown-receipt,
  supervisor-manifest, exact-process-identity, database-identity, and session-receipt contracts.
  `LifecycleStartupTiming` defines the startup stage budget shared by the launcher and supervisor.
- `Operations/` - the program-wide verified terminal-outcome contract and append-only operational
  case-history port. Terminal operations use only `Succeeded`, `CompletedWithWarnings`, `Failed`,
  or `Blocked`, with evaluated postconditions, retained evidence and artifacts, issues, and
  actionable recovery guidance. Durable stores assign case-event sequence and hash-chain values.
  Null object entries in terminal receipt collections are validation errors, so malformed retained
  JSON cannot crash consumers or satisfy the launcher's verified startup gate.
  `OperationsOriginGuard` owns the "reviewed automation may not perform this action; a human
  operator is required" control — the predicate and the canonical refusal message live there, so the
  rule evolves in one place instead of across every module that enforces it. Only the throwing gates
  carry `HumanOperatorRequiredException`, either directly or as the inner exception of a
  module-specific type, so those refusals are identifiable by type; it derives from
  `InvalidOperationException` so existing catch sites keep working. Gates that return the refusal as
  data instead carry shared refusal text in an ordinary blocker or error DTO and throw nothing —
  `BlockerMessage` where an operator reads a blocked workflow, `RefusalMessage` where a caller reads
  a rejected request — so absence of the exception does not mean the action passed, and a structured
  result has to be read on its own terms rather than by catching.
- `Workstation/` - workstation and operator workflow DTOs, including the persisted statement
  reconciliation report status, stage, current retained JSON/CSV artifact generation, immutable
  superseded-generation manifest and receipt history, evidence-link, and recovery payloads.
  Security Master open-lot DTOs carry additive init-only `IsShort` direction without changing their
  positional constructor/deconstruction shape, so browser and desktop consumers do not infer lot
  direction from an always-positive lot quantity.
- `AssetOperations/` - shared Security Master-keyed asset operations DTOs, readiness payloads,
  terms/obligations timeline payloads, instrument-role and book-position semantics, economic-state
  and event references, projection lineage, and query/command service contracts.
- `Ledger/` - shared accounting configuration, ledger-book, posting-intent, journal query, dimension,
  authoritative book-context snapshot, and existing rule-pack reference contracts.
  `LedgerDimensionTags` is the single owner of GL-dimension tag parsing and of the
  "does this dimension set carry anything?" predicate. Storage, endpoint, reporting, and close
  callers consume it rather than redeclaring a local copy, so a whitespace-only dimension value
  cannot be treated as present at one layer and absent at another. Whitespace-only counts as
  absent, matching the `NormalizeOptional` convention used across the ledger surface.
- `SecurityMaster/` - shared Security Master command/read payloads, including corporate-action
  append requests, append results, structured audit metadata, and the injectable command service
  contract used by HTTP endpoints, imports, provider backfills, and workstation commands.
  `SecurityMasterConflictFieldCategories` classifies a conflict by whole field-path segments
  against declared names (`SecurityIdentifierKind` values, `TradingParametersDto` fields and
  explicit lifecycle, corporate-action, classification, currency and display names), never by
  substrings. `SecurityMasterConflictRouting` routes a conflict to the identity or terms review
  surface the same way, adding the term keys and aliases the record's own asset class declares in
  `SecurityAssetTermsSchema`. Each `SecurityAssetClassDescriptor` owns its routing keys (name,
  aliases, `ClassificationLabels`) and its `ReclassifyingProfileIds`; the pack registry's profile
  lookup is derived from them. `SecurityListingIdentity` keeps the primary listing market, a
  listing identifier and a venue MIC as three concepts and declares the consistency rules between
  them (LI001 to LI003). `BondExerciseNoticeWatch` reads declared call and put schedules for every
  class whose terms schema declares the arrays; classes without a coupon schedule resolve the
  declared dates through `BondExerciseEconomics.TryResolveDeclaredDates`. The contract-owned `InstrumentTypeDescriptorCatalog` carries additive provider-routing,
  validation, lifecycle, ledger, and risk hints for existing `InstrumentType` values without
  changing enum wire values. Its sibling `CorporateActionTypeDescriptorCatalog` does the same
  for the canonical corporate-action vocabulary in `CorporateActionEventTypes`: per-type ISO
  15022 CAEV alignment, provider aliases (alias-tolerant `TryNormalize`), required fields,
  asset-class validity, and adjustment/ledger-posting behavior. Lifecycle support rides
  `CorporateActionLifecycleStates` (write-side Announced/Confirmed/Cancelled; Ex/Paid derived
  from dates) plus `CorporateActionEffectiveStateProjector`, which folds append-only
  supersede chains (`CorporateActionDto.SupersedesCorpActId`) into effective actions with
  amendment timelines.
  Data vendor entitlement payloads carry optional client, account, fund-profile, security, and
  operator metadata scope so the shared Instrument Passport operating model can identify the
  most-specific applicable vendor/data-type control without browser-only or WPF-only rules.
  `DayCountConventions` is the single day-count engine; its `TryFraction`/`Fraction` overloads
  that take a `DayCountPeriodContext` (ICMA reference periods and frequency, termination date,
  business-day predicate) refuse when a convention's context is missing instead of degrading.
  `RateUnitNormalizer` is the single reader of stored rate units (review D10, slice 4): a record's
  declared unit (`scheduleConventions.couponRateUnit`, or a leg's unit) wins for the fields it
  governs, then the field default declared in `SecurityRateFieldUnits`, and otherwise the value is
  `RateUnitResolution.Undeclared` and is flagged, never converted. Magnitude never selects a unit;
  zero resolves as unit-invariant. Its `ToFraction` is the one unit-to-fraction conversion: the
  direct-lending normalizer and observed-fixing conversions (`ToFractionOrNull`) call it, while
  ranges and sign policy stay per domain. `SecurityRateFieldUnits` inventories each rate field's meaning,
  default unit (Fraction, Percent or BasisPoints), fraction range and negative-rate policy. Only
  `*Bps` fields (BasisPoints) and Deposit/CashSweep rates (Fraction) declare a default; fields
  stored both ways declare none. D3 (decided 2026-11-05): undeclared non-zero rates block; no field
  default is added.
  Every `SecurityAssetClassCatalog` descriptor also declares an accounting disposition: an
  `AccountingInstrumentClass` or `AccountingOutsideSlice` (StructuredNote is outside the slice).
  `ResolveAccountingInstrumentClass` returns null for a catalogued outside-slice name before the
  `FixedIncome` taxonomy fallback, which remains only for names the catalog does not model.
  `SettlesDailyVariationMargin` (Future only) declares that positions settle the daily price change
  in cash instead of exchanging notional; the paper book reads it to book futures on variation margin.
- `SecurityMaster/Schedules/` - the contractual schedule kernel (`ScheduleGenerator`, kernel
  version `contractual-schedule-kernel-v1`). A pure, deterministic `ScheduleSpec` →
  `ScheduleGenerationResult` generator: anchored or compounded grids, forward or backward
  generation, anchor-day/fixed-day/end-of-month/IMM rolls, short/long/require-regular stub
  policies, explicit first and last regular dates, business-day adjustment of accrual and payment
  dates, and FpML-style payment lags. Every data problem is a typed `ScheduleFailure`, not an
  exception. Each `SchedulePeriod` keeps its unadjusted dates (its identity and its ICMA reference
  periods), adjusted accrual dates and payment date; `SchedulePeriodId` derives a deterministic
  GUID from the unadjusted dates within a consumer-chosen scope and stream, and `ScheduleDayCount`
  dispatches period day counts through `DayCountConventions`. `ScheduleSpec.IssueAnchoredForward`,
  `CompoundedForward` and `BackwardFromTermination` name the legacy generator modes.
  `SecurityMaster/ScheduleSpecFactory` maps a security's declared `scheduleConventions` block to a
  `ScheduleSpec` (`Resolve`, with the node's calendars) or a typed `DeclaredScheduleRefusal`, and
  `ResolveShape` applies the same rules without calendars for write validation. It dispatches on
  `CashFlowBehavior` and schema facts, reads the block only where the mapping decodes it, never
  falls back to the effective-from date, an annual cadence or a weekends-only calendar, and never
  throws for any terms shape. Its mapping is frozen as `DeclaredMappingVersion`
  (`security-master-declared-schedule-v1`, ADR-025).
- `Calendars/` - the business-day calendar seam: `IBusinessDayCalendar` (id, content hash,
  coverage), `HolidayBusinessDayCalendar` (weekend mask plus holidays, versioned and
  SHA-256 content-hashed through `Sha256Digest`), `JointBusinessDayCalendar`, the built-in
  `BusinessDayCalendars.WeekendsOnly` (`WEEKENDS`) and the shared roll, add and count extensions,
  `BusinessDayConvention` with `BusinessDayAdjustment`, and `IBusinessDayCalendarSource` with the
  in-memory `StaticBusinessDayCalendarSource`. `BusinessDayCalendars.IsCanonicalCalendarId` (with
  `MaxCalendarIdLength` and `CanonicalCalendarIdDescription`) owns the canonical id grammar, an
  uppercase ASCII letter followed by 1 to 15 uppercase ASCII letters or digits, matched exactly;
  calendar files and declared `paymentCalendars` share it. A source never falls back to weekends-only for an
  unknown id. Calendars are pure: no clock and no I/O. The file-backed source every host registers
  is `Meridian.Storage.Calendars.FileBusinessDayCalendarSource`.
- `Backfill/` - shared historical backfill run-result and per-symbol completeness signal payloads
  published under `Meridian.Contracts.Backfill`.
- `Coordination/` - shared cluster lease, leadership, scheduled-work ownership, subscription
  ownership, lease-record, and coordination snapshot contracts published under
  `Meridian.Contracts.Coordination`.
- `FundStructure/` - fund-structure command, query, DTO, ownership lifecycle, and graph-validation payloads.
- `Plaid/` - Plaid provider, account-link, transaction, investment, identity, webhook, and transfer DTOs.
- `Reconciliation/` - statement-import and reconciliation casework DTOs
  (`StatementImportContracts.cs`) and the scope-authorized `IReconciliationApiService` seam shared by
  the web host and the WPF workstation. Moved here from `Meridian.Ui.Shared` so desktop clients
  consume these contracts without depending on the server project for them.
- `Services/` - cross-module service contracts such as backtest preflight and Security Master
  validation gates, fund-structure graph/query orchestration, operational scheduling/deterministic local trading-calendar
  coordination, plus Environment Design draft/publish/runtime projection contracts that
  must be injectable without depending on Application implementation types.
- `Etl/` - shared ETL DTOs, the job-definition store contract, and the SFTP publisher port used by
  Application orchestration, Data Integration ETL services, Infrastructure adapters, and
  Storage-backed persistence.
- `Extensibility/` - stable financial operations core object, configurable layer, governed
  foundation, configuration envelope, tenant template, activation readiness/result, and
  extensibility catalog DTOs.
- `Integrations/` - provider integration template catalog entry, manifest, endpoint, mapping,
  validation, sync, OpenAPI import request/result, setup-save request/result,
  activation-readiness, activation request/result, manual CSV and REST dry-run request, raw
  payload, quarantine review/replay request/result, staging review, staging identity-resolution
  preview, promotion readiness, reconciliation handoff, sync-run summary/history, tenant-store factory
  seam, connection monitor, and run-due sync orchestration contracts for no-code read-only provider
  setup, monitoring, activation evidence, scheduled execution, and replayable ingestion. Quarantine
  review DTOs also carry pending, decisioned, replay-requested, ignored, and cash-position
  candidate counts so clients can render operator review posture without recounting decisions.
- `Monitoring/` - shared event-pipeline metrics contracts, snapshot payloads, and monitoring
  webhook sink contracts consumed by Application, Platform tracing/monitoring, diagnostics
  endpoints, WPF, and browser workstation services.
- `Pipeline/` - shared pipeline policy constants and runtime pipeline statistics DTOs consumed by
  Application pipelines, Platform monitoring, diagnostics endpoints, WPF, and browser workstation
  services.
- Contract DTO files - shared payloads consumed across host, UI services, desktop, and dashboard.
- Project metadata - serialization and package references for contract consumers.

## Important workflows

Streaming trade and aggregate payloads retain the provider's integer fields and optional decimal
observations side by side. Consumers use `Quantity` for arithmetic. A null `ExactSize` or
`ExactVolume` means the source supplied no exact measurement. The unchanged JSON of legacy
observations preserves old receipts. `TradeAmendment` records a native lifecycle edge. A quote's
`HasAsk`, `HasBid` and `IsTwoSided` determine which measurements a consumer can use.
`UsEquityTradeDate` owns the Massive equity cutover and split boundary.

Treat additive and breaking changes as cross-module compatibility work. Operations Continuity
workflow DTOs publish the shared broker intake, Security Master, ledger posting, reconciliation,
reconciliation-break assignment/escalation, approval, close, and audit vocabulary consumed by both
browser and WPF workstation clients. Keep
returned workflow blocker codes in `OperationsWorkflowContractMatrix.BlockerCodes`, including
ledger journal context-validation failures, so clients can handle command failures without parsing
messages. Close-checklist control approval blockers are part of that shared vocabulary and must
remain contract-owned rather than browser-only or WPF-only state. Close readiness score payloads
are also contract-owned and include server-derived Security Master, position, cash, ledger,
pricing, reconciliation, corporate-action/factor-schedule, report, and approval components so UI
clients can render readiness without client-local scoring rules. Gate posture requests can carry
required provider capability gaps and degraded provider capability gaps from the shared provider
routing matrix; the server turns those into broker-ingest blocker/review states instead of asking
clients to infer close readiness from provider metadata. Closed operations workflows also
publish `OperationsClosePackagePublicationDto` with close-package id, retained manifest id/route,
evidence hash, sign-off actor/rationale, report pack id, evidence links, checklist approvals, and
frozen vault document snapshots so clients can inspect close-package publication without rebuilding
package metadata locally.
Strategy-run detail payloads add a read-only acceptance checklist for the bounded Covered Call W6
path. Each item carries its canonical checklist id, server-derived status, keyed evidence link,
operator, decision time, audit reference, and blocker. Consumers must treat unknown or missing
items as review-required and must not infer completion from retained declarations, metric
eligibility, or a locally created Paper session. Evidence Vault identities and document/query
payloads carry additive tenant/company scope; legacy unscoped store calls remain obsolete,
source-visible fail-closed compatibility shims.
`Workstation/EvidenceVaultReference.cs` owns the server-side canonical Vault reference grammar:
`evidence://evidence-vault/ev-` plus 24 hexadecimal characters, normalized to lowercase, with no
port, user info, query, fragment, extra/encoded path, or traversal. Browser validation mirrors this
contract and its shared malformed-vector proof; storage, Covered Call admission, and Paper
promotion must call the contract helper rather than maintain separate parsers.
Strategy-run trial-balance and journal DTOs expose the canonical `LedgerDimensionSetDto` beside
legacy account/entity/sleeve/vehicle scope fields so browser and WPF ledger drill-throughs can use
the same dimensional accounting vocabulary as rules, drafts, period reports, and external GL
mapping flows. Fund-level ledger trial-balance, journal, and reconciliation snapshot rows carry the
same dimension envelope so Accounting and Reporting exports can retain fund/entity/sleeve/account
scope instead of collapsing fund-ledger evidence to account-only rows. Ledger journal line DTOs carry optional Security Master identity, client-observed active status, approval
reference, provenance, and ledger-mapping evidence, and the shared blocker vocabulary includes the
posting gate failures used when an instrument-bearing posting lacks authoritative server-side
Security Master active-status proof or when journal/line provenance does not reference the resolved
Security Master id. The vocabulary also includes symbol
mismatch blockers for journal candidates whose instrument line symbol diverges from the
journal-level Security Master symbol and mapping mismatch blockers for generic ledger-mapping
references that do not name the resolved symbol or Security Master id. Operations Continuity
journal candidate lines also carry optional `LedgerDimensionSetDto` scope so reviewed close,
reconciliation, or accrual postings can preserve line-level fund/entity/cost-center/counterparty
and external-GL dimensions through the Financial Operations posting gate.
Strategy-run reconciliation summaries and rows also carry optional bank-entity/source scope,
Operations Continuity correlation keys, a versioned logical-break identity, and the retained first
observation time. These additive fields let shared governance and workstation consumers distinguish
entity-scoped incidents without changing the legacy positional record constructors.
Reconciliation break queue items carry optional `LedgerBookId` scope so shared Accounting,
Reconciliation, and close-readiness surfaces can filter explicit book cases without inferring
accounting ownership from fund labels, routes, or exception text.
Accounting-system production-readiness contracts also expose migration-run execution requests,
execution results, retained migration run artifact list/upsert payloads, and generated migration
rollout plan rows so browser, WPF, and admin surfaces can store ledger-book scope, historical
journal backfill, dimensional backfill, configuration-promotion, and close/reporting evidence
migration proof under shared routes and render the required migration lane actions instead of
passing one-off request-only evidence. Migration-run execution requests can also reference a
retained worker plan, and the shared worker-plan DTO plus list/upsert request payloads carry source
and migrated row counts, ledger-book scope, evidence references, tenant/company scope, and optional
canonical dimensions for governed historical-journal and dimensional backfill execution.
Ledger draft requests also carry explicit approval and ledger-mapping evidence flags so controller
workflows can block the draft gate before post-time journal-line validation when Security Master
provenance exists but approved identity or accounting mapping proof is still missing.
Operations Continuity workflow DTOs also carry an optional accounting-record summary with eight
contract-owned evidence categories: retained source data, normalized transactions and positions,
reconciliation case history, journal and ledger evidence, approval history, report-pack lineage,
export evidence, and restatement lineage. Keep these categories shared so browser and WPF
accounting-record review surfaces do not derive audit readiness or evidence grouping independently.
The same workflow payload now carries canonical Financial Operations reconciliation lane summaries
for cash, position, trade, income, MBS factor, bank, and GL support coverage. Lane status, break
counts, required actions, route hints, and retained evidence links stay in the shared contract so
operator clients do not infer reconciliation completeness from local table state.
`GovernanceLifecycleProjectionDto` also carries active Operations Continuity evidence packages,
reconciliation lane summaries, break cases, close-checklist tasks, and approval rows so Fund Ledger
and browser report-pack handoff can render package, lane, queue, and sign-off posture without a
UI-only DTO fork. The same projection carries reviewed-automation posture so browser and WPF
handoff surfaces can show allowed/prohibited automation guardrails and retained review evidence
without reading the workflow detail separately.
It also carries `OperationsDashboardSummaryDto`, a source-backed operational dashboard rollup for
Receive Activity, Match Records, Resolve Exceptions, Approve Results, Produce Evidence, and Close
Support. The dashboard metrics expose status, retained evidence, route hints, and required actions
so browser and WPF clients can present the Financial Operations core flow without recomputing it
from lower-level workflow fragments.
`FinancialOperationsCommandCenterDto` also carries the optional
`FinancialOperationsCloseSupportDecisionDto`, which packages period state, lock/reopen posture,
NAV/report dependency posture, unresolved exception count, pending approval count, retained
evidence gap count, and blocking decision rows into one shared close-support read model. Browser
and WPF clients should render those server-owned decisions directly instead of deriving close
completion readiness from queue rows independently.
`FinancialOperationsQueueRowDto` carries deterministic row labels for status, owner, due date,
severity, SLA, blocker type, close/report impact, evidence, action, and route so browser and WPF
clients can present the same FINOPS queue without recreating exception-aging or close-impact logic.
The workflow detail contract also carries `OperationsReviewedAutomationSummaryDto`, which lists
allowed suggestion/draft use cases, prohibited material actions, current review stage, required
human actions, retained evidence, and artifact rows for extraction, match suggestion, journal draft,
report commentary, audit request list, missing-support, and evidence-summary review outputs.
Guarded mutation request DTOs carry
`OperationsActionOriginDto` so Financial Operations can reject assistant or automation-origin
ledger posting, Security Master override approval, reconciliation break assignment, escalation, or
resolution, approval, close-package publication, and governed reopen commands before they mutate
the operating record. Report-pack-ready workflows can use the
same review-stage contract to surface report-commentary and audit-request-list drafts as
evidence-backed review artifacts rather than approved publications.
Payment approval/rejection, bank-evidence recording, manual-journal approval submission,
ledger period close, report-pack workflow approval/restatement, report-pack publication, and
report-pack delivery request contracts also carry the same action-origin metadata so assistant or
automation-origin calls cannot approve or reject payment requests, satisfy cash evidence, submit
journal drafts for approval, close accounting periods, approve report packs, restate published
report lines, publish reports, or create stakeholder delivery packages.
Banking contracts keep payment approval separate from bank-side evidence: approved payments remain
Meridian approval records, while `RecordPaymentBankEvidenceRequest` records retained confirmation,
return, reversal, or failure evidence under a human-operator origin before downstream cash,
reconciliation, or transfer surfaces can treat the payment as bank-supported. Bank transactions now carry the retaining operator so
confirmation and return evidence remain attributable in audit packages.
`OperationsEvidencePackageSummaryDto` publishes the same workflow's package posture for accounting
record evidence, report-pack evidence, close-package manifests, and audit-support packages. Package
rows carry status, category completeness, retained evidence counts, route hints, and required
actions so operator clients do not stitch package readiness together from report-pack,
close-package, accounting-record, and timeline fragments.
Operations reconciliation break cases also expose contract-owned SLA state/due time, materiality,
root-cause code, approval posture, and blocked downstream outputs beside owner, due date, variance,
supporting evidence, escalation, and correlation keys, so browser and WPF clients do not rebuild
v0.18 exception operations locally. Break-assignment/escalation and break-resolution requests carry
retained evidence and origin metadata so critical or material breaks cannot be cleared by
assistant/automation-origin commands or without resolution proof.
`PrivateCapitalCloseCockpitDto` publishes the v0.18 close cockpit as a shared read contract over
fund/book/period/entity scope, close workflow rows, close-readiness blockers, next actions, and
lane posture for data receipt, reconciliation, journals, capital accounts,
partner capital account tie-outs, expense/fee/allocation review, management-company operating
records, NAV support, valuation evidence, reporting, delivery, close-package, and period-lock
evidence. Journal posture is source-record strict: every retained fund-event record in scope must
be posted with ledger impact before the lane can report ready. The management-company lane keeps
expense allocation, management-fee, intercompany,
bank/card, budget or cash-plan, and reimbursement evidence in the shared lane contract so clients
render review-required states from source posture instead of local ERP-style calculations. It also
includes a close-control checklist lane for reversal approval, recurring journals, stale marks, and
period lock or governed reopen evidence. Reporting, delivery, and partner-capital statement
posture require approved report outputs before retained manifests can satisfy close readiness. It
also carries approval history rows for workflow
approval decisions, governed reopen approvals, and checklist-control approvals plus
NAV support package rows for positions, cash, pricing, shadow NAV, administrator NAV, the
administrator-versus-Meridian tie-out, and retained evidence links, so clients can inspect
approve-result and NAV-support evidence without rebuilding it from timeline, close-package, or
report-output fragments.
Financial Record Explorer DTOs under `Workstation/FinancialRecordExplorerDtos.cs` define the shared
ledger, portfolio, Security & Instrument, and report-line provenance explorer contract consumed by
both browser and WPF. The report-line provenance payload uses the same row, proof-action,
relationship, and graph DTOs to expose the retained instrument, position or transaction,
reconciliation, journal, report-line, evidence, and audit-link chain without adding browser- or
desktop-specific contract shapes.
Accounting configuration workspaces expose a computed `AccountingRulesStudioDto` beside the raw
posting-rule, version, approval, dry-run, and regression-test DTOs. Browser and WPF clients should
render rule counts, generated-posting coverage, effective-dated rule posture, saved-test coverage,
promotion queues, activation readiness, and server-owned required-action counters from this shared
studio read model instead of recomputing approval, regression-test, promotion, or validation state
locally.
Accounting-basis projection-set DTOs let shared clients request one retained source event across
multiple accounting bases, ledger books, periods, policies, and dimension scopes, returning the
governed posting candidate for each target without creating posted ledger facts. Approved generated
candidate posting uses a separate request/result contract so clients cannot confuse preview with
durable append.
`AssetAccountingEventSpineDto` provides the canonical Acquisition, Capitalization, Valuation,
Income, Corporate Action, Impairment, Depreciation/Amortization, and Disposal lifecycle envelope.
It keeps Expected, Projected, Drafted, Approved, Posted, Reconciled, and Reported distinct and allows
posted impact only when the response identifies the immutable journal, book, period, accounting
basis, Posted status, currency, balanced amounts, and journal lines. `RetainedEvidenceIdentityDto`
is the shared fail-closed evidence shape; a URI or operator rationale without identity, SHA-256,
source reference, accepted review, effective date, positive version, retention metadata, and subject
scope does not satisfy canonical asset posting or production-readiness gates.
Drafted authority retains the full candidate intent/result and canonical fingerprints, including
all dimensions, rule-pack and policy identity, period/version assertions, evidence, and any lot
instruction. Typed correction lineage identifies the exact earlier event version and posted journal
(plus mutation batch for lot-backed events). Acquisition, disposal, canonical amortization, and
bounded corporate-action successor instructions retain their exact lot and accounting authority;
other event kinds cannot carry lot mutations.
The workspace can also carry a `LedgerBookSetupCandidateDto` when a selected ledger book is missing
but the server can derive a safe setup target from registered ledger-book scope. Clients should use
that candidate for ledger-book setup actions instead of guessing fund-structure node context.
Accounting-system contracts also publish `AccountingProductionReadinessDto`, a read-only control-plane
assessment for production rollout. The payload aggregates ledger-book rollout, Rules Studio,
posting-rule execution, journal lifecycle, dimensional accounting, external GL, close/reporting,
tenant-administration posture, explicit ledger-book-native workflow certification for posting
rules, journal lifecycle, close/reporting, external GL, reconciliation, direct-lending
projections, and strategy ledger reads with retained ledger-book-scoped
workflow evidence, and migration-rollout controls for
ledger-book migration, historical journal backfill, dimensional backfill, accounting configuration
promotion, and close/reporting evidence migration with shared blocker codes and retained
`AccountingMigrationRunExecutionRequestDto`, `AccountingMigrationRunExecutionResultDto`,
`AccountingMigrationRunWorkerPlanDto`, `AccountingMigrationRunWorkerPlanListDto`, and
`AccountingMigrationRunArtifactDto` rows so browser, WPF, and admin setup surfaces can retain
worker plans, execute a governed rollout run, render the same fail-closed readiness state, and avoid
recomputing production gaps or treating certification booleans as executable migration proof.
Execution requests can select a retained worker plan by id so historical journal and dimensional
backfill runs carry the plan's source counts, migrated counts, evidence references, and canonical
dimension scope into the retained artifact. Migration run artifacts can
carry the canonical
`LedgerDimensionSetDto` plus tenant and company scope; dimensional backfill certification is
expected to retain fund, ledger-book, entity, sleeve, strategy, investor, capital-account,
instrument, tax-lot, cost-center, counterparty, and external-GL dimensions with the migration
evidence instead of relying on account or run names.
`AccountingLedgerBookWorkflowReadinessDto` counts posting rules, journal lifecycle,
close/reporting, close-plan configuration, external GL, reconciliation, direct-lending, and
strategy-ledger-read controls as complete only when the certification flag is paired with retained
ledger-book-scoped typed evidence for that specific workflow lane. Legacy string links and full-token
certification packets remain navigation metadata and cannot establish readiness. The retained
evidence URI must use an explicit `ledger-book:<id>`,
`ledger-book/<id>`, `book:<id>`, or `ledgerBookId=<id>` marker, with `ledgerBookId:<id>` and
`ledgerBookId/<id>` accepted for route-shaped evidence; incidental bare GUID references and generic
evidence links do not certify every workflow lane by implication.
`AccountingDimensionalReportingReadinessDto` separately certifies posted ledger-line dimension
persistence, trial-balance dimension filters, period reports, cross-period reports, journal
dimension filters, report-package provenance, and external-export dimension mappings with retained
ledger-book-scoped evidence before production readiness treats dimensional reporting as complete.
Each dimensional control requires evidence for that specific ledger/query/report/export lane and a
`dimension-scope` or `ledger-dimension-set` marker on the same complete typed retained artifact.
This keeps one generic ledger-book evidence link, incidental bare GUID
reference, or split support artifact from certifying all dimensional reporting controls by
implication, and keeps ledger-book proof separate from proof that fund, entity, sleeve, strategy,
investor, capital-account, instrument, tax-lot, cost-center, counterparty, and external-GL
dimensions were covered by the certified query/report/export path.
`AccountingTenantAdministrationReadinessDto` carries tenant, company, admin-role, scoped-access,
reporting-group, aggregate operator-surface, browser accounting admin-studio, WPF accounting
admin-studio, chart administration, rule-test and promotion, close setup, provider/external-GL
mapping setup, tenant/company/report-group setup, ledger-book administration, posting-rule
authoring, approval queues, dimension mapping, implementation sandbox validation, audit review
tooling, bulk import/export safeguards, performance validation, disaster-recovery runbooks, and retained-evidence readiness so
production accounting setup is blocked by shared contract state rather than workstation-local
assumptions.
Each configured tenant administration or enterprise configuration studio control requires retained
evidence for that setup lane, or an explicit `tenant-admin/full` or `tenant-administration/full`
certification packet, before readiness counts the control as complete. That evidence must identify
the selected tenant and company, so a generic or wrong-company setup packet is retained for audit
context but cannot certify every tenant-admin control by implication. When a rollout is scoped to a
ledger book, operational-hardening controls for audit review, bulk import/export safeguards,
performance validation, and disaster-recovery runbooks also require retained evidence naming that
selected ledger book before readiness treats those controls as production-ready.
`AccountingTenantAdministrationProfileDto` is the retained setup profile shape for the same controls,
allowing shared endpoints, browser, and WPF to review or certify tenant administration posture
without passing transient request-only booleans.
`AccountingProductionCertificationProfileDto` is the retained tenant/company/fund/book certification
profile for ledger-book-native workflow controls and dimensional ledger/query/report/export controls, so
production readiness can load approved evidence from the shared Accounting System store only for the
active tenant, company, fund, and ledger-book scope instead of trusting request-time certification
flags alone.
`AccountingProductionGapDto` adds a stable, shared production-gap checklist to the readiness
payload for the five current productization lanes: configurable multi-ledger workflows,
enterprise accounting configuration studio, guarded external-GL integration, dimensional
ledger/reporting, and production controls hardening. Each row carries status, highest severity,
component areas, blocking issue codes, issue messages, suggested actions, routes, summary, and
required action so browser, WPF, and admin setup surfaces can show the same remaining-work checklist
without reverse-engineering it from component labels or local heuristics.
Certified migration run artifacts must also be operationally clean: a retained certified run needs a
completion timestamp and zero retained issue count before the migration rollout plan can mark that
lane ready. This keeps ledger-book, historical journal, dimensional, configuration-promotion, and
close/reporting evidence migrations from becoming production proof while unresolved run issues
remain attached to the artifact. Migration execution requests can retain source-store and migrated
row counts on the same run, either supplied directly or extracted from retained evidence links;
mismatched, incomplete, negative, or body-versus-evidence-conflicting counts fail closed, and
successful reconciliations are retained on the artifact and evidence references for rollout review. Execution
requests that ask to certify a migration run must also provide operator-retained evidence naming the
selected tenant, company, fund profile, ledger book, and migration kind; generated run lineage alone
does not certify a migration control.
Private-capital command-center DTOs in `Ledger/AccountingConfigurationDtos.cs` compose a single
fund event into evidence, workflow, ledger-impact, capital-account-impact, treasury expectation,
reconciliation, report-usage, delivery-record, tax-support, and audit-history lanes so clients can
navigate the v0.18 fund-event spine without deriving lane readiness locally. `SupportPackages`
carry operational evidence, payment intent, report output, delivery, tax-support, and audit-support
package posture so clients can reconstruct retained package readiness without mining lane details.
Manual journal lifecycle DTOs keep posted-entry correction provenance in the shared contract:
reversal and rebook actions retain typed original/correction links plus generated-draft transition
rows so browser, WPF, audit export, and report package surfaces do not infer corrections from memo
text or audit action names. Approval, rejection, and posting transitions also carry retained
evidence links so governed lifecycle state is not represented only by notes.
The DTO owns scope, saved views, summary, filters, columns, rows, selected-record detail, proof
actions, record graph, `Used In`, and `Impacts` relationships; clients must render empty or blocked
states from the contract instead of fabricating totals when source-backed projections are missing.
Report-pack delivery packages also expose a contract-owned delivery evidence packet that binds the
stakeholder recipient, entitlement scope, approval chain, publication manifest, report-line
provenance, selected branding theme, delivery artifacts, request history, and restatement lineage
into one reconstructable proof object.
Workstation reporting run payloads carry the source as-of date beside run id, template, status,
trigger, attempts, section counts, linked-lineage counts, artifacts, and audit actions so browser
and WPF reporting surfaces can render version/audit metadata without inferring it from filenames or
delivery-package side channels.
The shared audit-pack readiness model exposes completeness, missing category keys, warnings,
evidence-category summaries, measured generation seconds, a 60-second SLA target, and SLA pass/fail
posture. Older report-pack manifests may omit readiness; clients must treat that as unknown or
incomplete rather than invalid. Each category also carries contract-owned required evidence labels
so browser and WPF clients can display the source, normalized activity, reconciliation, ledger,
approval, document, export, and restatement requirements without parsing status prose.
Evidence workflow linkage and vault lookup DTOs include `AccountingRecordId`,
`ReportPackDeliveryAttemptId`, and `ReportPackDeliveryPackageId` so retained accounting-record
and report-pack delivery manifests can be indexed and queried as first-class audit records, not only
by a generic evidence subject string. Evidence nodes can also carry additive string metadata for
typed proof identifiers such as report-pack delivery attempt and package ids, allowing manifest
exporters to index delivery records without parsing operator summaries. Evidence Vault identities
also publish frozen request-list groups for event, close, audit, tax, and report-package support
beside the individual support requests so browser and WPF clients do not infer package checklists
from request ids. `EvidenceVaultRequestListQueryDto` and `EvidenceVaultRequestListEntryDto` expose
those retained request-list groups as a shared read index with vault id, manifest route, subject
linkage, support requests, open counts, severity, and blocked-output metadata.
`FundOperationsNavigationContext` also carries optional evidence subject metadata for shared
evidence routes such as `EvidenceWorkbench:accounting-record/{recordId}`, allowing browser and WPF
clients to preserve the subject and source target while resolving to their local audit surfaces.
`WorkstationAccountingPayload` can also carry the optional `ManualJournalWorkbench` projection so
Accounting and Reporting workstation surfaces can review fund events, ledger impact, capital-account
subledger impact, approval state, retained evidence, and report output from one contract-owned
private-capital activity model.
That private-capital contract now includes `PrivateCapitalFundEventLedgerRecordDto`,
`PrivateCapitalCapitalAccountSubledgerDto`, `PrivateCapitalReportOutputDto`, and
`PrivateCapitalEvidenceCategoryDto` so clients receive unified event, ledger-impact,
capital-account impact, evidence, approval, report-output, readiness reason, next-action, and
route metadata from the shared DTOs. `CapitalAccountWorkbenchDto` and
`ICapitalAccountWorkbenchService` extend that same contract-owned model into an investor-level
capital-account evidence surface with governed allocation policy trace fields, effective windows,
approval and replay inputs, statement publication, restatement changed-line lineage,
audit-support drill-through rows, and explicit live-versus-planned capability lists for browser
and WPF consumers. Payment-intent DTOs cover expected cash movement, requester,
payee, account scope, business purpose, approval policy, retained source evidence,
approval chain, bank/cash evidence with retaining-operator attribution, reconciliation linkage, audit history, and explicit
execution-deferred posture for the v0.18 cash evidence layer. Keep broader cap-table
administration, broad LP portal, native live-payment execution, full forecasting, and Backtesting
Studio out of these contracts until the W1-W5 operational-record slice explicitly reopens those
lanes.

Cluster coordination contracts define the shared lease and ownership vocabulary for distributed
runtime work under `Meridian.Contracts.Coordination`. Keep `IClusterCoordinator`, `ILeaseManager`, `ICoordinationStore`,
`IScheduledWorkOwnershipService`, `ISubscriptionOwnershipService`, `LeaseRecord`,
`LeaseAcquireResult`, and `CoordinationSnapshot` contract-owned so Application orchestration,
Platform runtime coordination, Storage lease persistence, diagnostics, WPF, and browser endpoints
use the same leadership and ownership semantics without depending on Application implementation
types.

Historical backfill contracts include the shared run outcome and per-symbol validation/completeness
signals published under `Meridian.Contracts.Backfill` and consumed by Application orchestration,
Storage status persistence, endpoints, tests, and
operator surfaces. Keep these payloads transport-safe and additive so backfill status can move
between services without reintroducing Application-layer dependencies into durable storage.

Plaid contracts define the shared provider lane for bank account linking, transaction sync,
balance evidence, investment snapshots, identity verification, webhook retention, and sandbox
transfer gating. Keep Plaid DTOs contract-owned so Data provider onboarding, Treasury cash
movement, fund-account reconciliation, browser, WPF, and endpoint services consume the same
auditable account evidence rather than vendor-shaped payloads.
Accounting-system contracts define the shared GL provider lane for external chart-of-accounts,
journal-entry, trial-balance, import-summary, reconciliation-preview evidence, row-level external
and Meridian ledger evidence references, and GL reconciliation evidence-package posture. Keep these
DTOs provider-neutral so QuickBooks-like adapters, shared endpoints, browser Accounting, Settings,
and future WPF surfaces consume the same read-only import, tie-out, and package vocabulary before
any posting/export workflow is enabled.
Provider connection and readiness DTOs also carry optional non-sensitive credential field and
environment metadata so browser and WPF provider setup surfaces can render from shared catalog
truth without receiving stored secrets or environment variable contents.

Core extensibility contracts define Meridian's stable financial operations object vocabulary,
configurable tenant layers, governed foundations, configuration envelopes, tenant templates,
activation readiness/results, and catalog registrations. Keep tenant-specific workflows, rules,
mappings, reports, permissions,
custom fields, source priority, ledger controls, notifications, and domain-extension descriptors
attached to these shared DTOs instead of creating browser-only, WPF-only, or provider-local
extension vocabularies. `UiApiRoutes.WorkstationExtensibilityCatalog` publishes the shared
workstation read endpoint for that registry, and the tenant-template route constants publish the
shared save, activation-readiness, activation, and activation-history endpoints under
`/api/workstation/extensibility/tenant-templates`. Activation readiness preserves the approval
evidence model by blocking unapproved configuration envelopes and envelopes that lack retained
approval actor/timestamp metadata.
Provider integration manifest contracts under `Integrations/` define the versioned setup payloads
for no-code provider intake. They keep credentials as secret references, preserve raw payload,
quarantine, quarantine-review decisions, quarantine replay summaries, and staging identities, and
expose template catalog entries, OpenAPI import requests/results, setup-save requests/results,
manual CSV dry-run requests/results, schema-drift check requests/results, sync planning
requests/results, sync-run history payloads, run-due sync requests/results, promotion-readiness preview rows, durable
reconciliation handoff request/result/history records, activation state, mapping confidence,
validation issues, endpoint definitions, and sync schedules as shared contracts before browser or
WPF surfaces render setup, monitoring, reconciliation handoff, or scheduled execution state.
Manifest persistence distinguishes immutable revisions from the compare-and-set current pointer.
Retained payloads and sync runs carry exact manifest id, version, and digest provenance. Replay
contracts distinguish the original mapping from intentional remediation with a selected newer
mapping and preserve both source and execution provenance. Missing historical provenance remains
unknown rather than being inferred from the current manifest.
`ProviderIntegrationManifestReferenceDto` supplies the shared identity; `ManifestReference` and
`OriginalManifestReference` distinguish the applied and original mappings. Replay defaults to
`Original`; `Remediation` requires an explicit target version and digest.
Handoff result payloads include duplicate-record counts so clients can show idempotent retry
failures from retained history rather than issuing another downstream reconciliation input.
`IProviderIntegrationTenantManifestStoreFactory`
lets workstation-hosted services resolve a tenant-partitioned manifest store while preserving the
existing global store contract for non-workstation callers. Activation-readiness
payloads carry operator-safe issue codes and required evidence labels so no-code setup can block
unresolved canonical mappings, missing approval evidence, and production-write capabilities that
are not backed by a certified provider adapter.

Canonical governed reporting uses `Draft`, `Validated`, `InReview`, `Approved`, and terminal
`Released` states from `Meridian.Reporting`. `Meridian.Contracts.Reporting` publishes the thin HTTP
commands and projections for immutable tenant/organization/company/fund/book/access snapshots,
normalized run parameters, point-in-time source and reconciliation hashes, maker-checker receipts,
server-owned action availability, release artifacts, series history, and governed restatement.
Callers supply only business rationale and optimistic versions; actor, permissions, evidence,
snapshot identity, and release authority remain server-owned.

Secure distribution contracts retain non-secret delivery and access-grant state. Delivery DTOs
include governed run/package/release identity, immutable payload metadata, retry state, provider
message reference, receipts, and failure detail. Grant issue returns an opaque fragment link once;
grant list/detail DTOs contain only audience, artifact scope, expiry/use, and revocation state.
`UiApiRoutes` owns the canonical `/api/fund-structure/reporting/distribution/*`, authenticated
`/portal/reporting/secure/packages/{runId}`, and token-safe
`/portal/reporting/access-grants/{grantId}/exchange` paths. Legacy query-token package and artifact
routes are retired with `410 Gone` and must not be emitted by browser, WPF, or shared read models.

Older `ReportPack*` workflow/delivery DTOs remain readable only for tenant-filtered historical
compatibility. Their `Published` lifecycle and delivery-link fields are not an authoritative
mutation, release, or recipient-access contract.
`WorkstationReportingPayload` and `FundReportingSummaryDto` also carry
`reportWriterDatasetSources` for no-code report-writer authoring. Each source includes a stable
source id, label, description, row count, field catalog, retained source rows, tags, certification
state, validation state, reconciliation state, refresh cadence, owner, version, release-approval
summary, lineage manifest, source run ids, permitted consumers, and optional row-lineage/evidence
index field names. Payloads publish a combined retained-reporting source plus dedicated
portfolio-cut, Top-N/contribution, cross-fund consolidation, and certified operational data-mart
sources so browser and WPF clients can preview pivot, Top-N, contribution, formula, and
row-lineage-index grids from governed portfolio, analytics, and consolidation data without
generating sample rows locally.
`ReportingRunRequestDto`, `ReportingScheduleUpsertRequestDto`, and `ReportingScheduleRecordDto`
can also carry `datasetSourceId` so ad-hoc and scheduled report-writer runs resolve one of those
retained sources server-side when callers do not embed explicit `datasetRows`. Generated reporting
run payloads and manifests retain the resolved report-writer dataset source id, label, and row
count so audit cards, delivery packages, and downstream evidence consumers can prove which governed
dataset powered a no-code report-writer output.
`ReportingStarterKitDto`, `ReportingStarterKitStateDto`, and
`ReportingStarterKitProvisionResultDto` describe editable Reporting desk presets in the shared
contract. `WorkstationReportingPayload` and `FundReportingSummaryDto` carry the available kits and
selected starter state, while `ReportingScheduleStateDto.Draft` represents schedule stubs that were
seeded for review but should not run until an operator activates them.
`ReportingScheduleStateDto.Disabled` is set by the schedule `disable` route and cleared by `resume`.
Both schedule DTOs carry an optional IANA `TimeZoneId` for cron evaluation (null means UTC; it is
omitted from JSON when null so previously retained payloads keep their content hash).
`ReportingScheduleUpsertRequestDto` and `ReportingScheduleRecordDto` can also retain a
`BrandingThemeId` or `BrandingThemeOverride`, and the generic Reporting manifest carries the
resolved theme into scheduled generated-run packages so recurring report-writer deliveries preserve
firm identity, colors, footer, and disclaimer metadata.
Delivery attempts are also addressable as shared Evidence Workflow Fabric subjects by combining
`reportId:attemptId` under `report-pack-delivery`, allowing clients to open the canonical delivery
evidence graph without inventing browser- or WPF-local delivery identity rules.
`ReportingScheduleDeliveryPlanDto` also carries contract-owned `ReadinessBlockers` beside
`IsReady` and `ReadinessSummary`, so clients can fail closed when a scheduled recipient is inactive,
overdue without a retained package, configured with an incompatible email-link/portal/vault/internal
mode, or missing one of the requested artifact formats. Schedule plans also project the latest
delivery package access-link rows so operators can open the exact retained package, portal, manifest,
or artifact downloads produced by the last schedule run without inspecting delivery package internals.
Workstation Reporting run rows carry typed drilldown links and next-action references so browser
and WPF clients can distinguish open evidence routes from reference-only approval, publication, and
restatement actions without parsing artifact strings. Generic Reporting run rows also carry
`generatedReportWriterGrids` metadata for each retained `report-writer://.../grids/{gridId}`
artifact, including grid title, kind, dimension count, metric count, formula count, and retained
validation pass/warning/failure summary counts, so clients can render generated no-code grid
evidence and fail-closed readiness without inferring it from artifact URIs. `UiApiRoutes`
also owns the retained grid artifact route at
`/api/fund-structure/reporting/runs/{runId}/report-writer-grids/{gridId}` so browser and desktop
clients build JSON/CSV/XLSX links from the same route contract.
`ReportPackDeliveryPackageDto` preserves the same generated grid rows and report-writer dataset
source evidence for historical reporting-run delivery packages plus optional
`renderedReportWriterGrids` rows, columns, warnings, lineage, data-dictionary fields, and validation
checks. It is a compatibility read shape, not the authority for rebuilding or downloading governed
artifacts. Canonical PDF/XLSX/CSV artifacts are retained once by the governed run artifact store and
downloaded only through a released package plus a scoped distribution grant.
`ReportingRunRequestDto` and `ReportingScheduleRecordDto` can also carry optional
dataset rows for approved report-writer grids; clients should only provide rows from a governed
dataset snapshot and should treat missing rows as an explicit no-data render, not as permission to
fabricate portfolio values. Shared services may resolve omitted ad-hoc or scheduled run rows from
retained portfolio cuts, Top-N/contribution analytics, and cross-fund consolidation rows before
calling the generic Reporting orchestration contract.
Workstation and fund-operations reporting summaries expose `reportPackDistributions` as
recipient-level distribution records instead of static `reportPackTargets` strings. Clients should
render recipient, role, channel, owner, state, due time, pending item count, and pending summary so
operators can see who receives each package and what is still waiting on approval, publication, or
delivery.
Fund-operations reporting summaries also expose `PortfolioReportingCutDto` rows for fund,
strategy, and user-tag views. These rows carry exposure, cash, P&L, shadow-NAV, variance,
source-count, evidence-route, and version-stamp fields so Reporting clients can show portfolio
cuts without recalculating portfolio or NAV state locally.
`PortfolioReportingLiveViewDto` extends those cuts with shared live-summary routes, source-backed
freshness state, liquidity summaries, optional run cash-ladder routes, and telemetry copy. It also
carries explicit market-tick telemetry: tick timestamp, safe numeric tick sequence, tick age,
provider label, tick freshness summary, and an `IsMarketTickLinked` flag. Clients must render the
`LiveLinked`, `SourceBacked`, `Stale`, or `Blocked` state from the contract instead of implying live
market ticks when the shared source evidence is missing or stale. `LiveLinked` is reserved for
source snapshots inside the server-owned live freshness window; older retained snapshots remain
`SourceBacked` until they cross the stale threshold. Blocked and stale live views also carry
`ReadinessBlockers`, allowing browser and WPF clients to fail closed with the same operator-facing
source-evidence gap. `FreshnessPolicy` records the policy name, evaluation time, source age, live
and stale thresholds, classification booleans, and reason used by the server so clients can explain
why a reporting view is live-linked, source-backed, stale, or blocked without recomputing that
state. Browser clients may poll or auto-refresh the shared portfolio route for tick-linked
reporting views, but they must continue to render the server-owned state, tick age, provider,
policy, and blocker fields rather than recomputing freshness locally.
`PortfolioReportingPnlSliceDto` carries daily, weekly, monthly, and yearly P&L rows derived from
retained portfolio run timestamps. Rows include current/prior period totals, realized/unrealized
P&L, change, source counts, readiness text, route, tags, and version stamp so clients can show
period P&L without inventing browser-local time-series logic.
`PortfolioReportingAnalyticsRowDto` carries source-backed Top-N winner, Top-N laggard, and
contribution rows for Reporting. Rows include security/strategy/asset-class scope, rank,
realized/unrealized/total P&L, contribution percent, heat-map intensity, source counts, route,
readiness text, tags, and version stamp so clients can render P&L contribution analytics without
recomputing retained portfolio positions.
`CrossFundReportingConsolidationDto` carries company, fund, and legal-entity rollups for
cross-fund reporting. Rows include fund/entity/account/run counts, gross and net exposure, cash,
P&L, shadow-NAV, variance, source counts, readiness text, route, tags, and version stamp so
Reporting clients can display consolidated portfolio metrics without deriving multi-fund state.
The same summary carries `StructuredReportingExportDto` descriptors for regulatory trial balance,
warehouse ledger facts, investment portfolio-cut outputs, Top-N/contribution analytics outputs,
and cross-fund consolidation outputs. Each descriptor carries retained artifact path, retained
manifest path, deterministic SHA-256 integrity hash, integrity summary, schema/row/field/source
counts, row-lineage count, readiness, route, evidence, and version-stamp fields so downstream
regulatory, warehouse, and investment consumers can prove exactly which governed export artifact
was described.
`StructuredReportingExportPayloadDto` returns stable column metadata, data-dictionary fields,
validation checks, string-valued JSON rows, and optional row-lineage entries with one-based row
numbers, stable row keys, and schema-ordered SHA-256 row hashes for downstream export consumers. The same endpoint
accepts `format=json`, `format=csv`, or `format=xlsx` for schema-ordered file output; XLSX exports
also carry Metadata, DataDictionary, Validation, and RowLineage worksheets, including data-warehouse
descriptors whose default retained format is JSON. Payloads also carry the generated timestamp,
actor principal, company id, and report group principals used for the request so JSON, CSV, and
XLSX downloads can be bound to user-stamped export audit headers.
Reporting summaries and generated report-pack snapshots also carry shared `ReportBrandingThemeDto`
metadata for firm name, colors, logo URI, footer, disclaimer, and built-in/custom posture. Summary
payloads retain fund-profile context so clients can generate branded governed report packs without
hard-coded fund ids. `FundReportPackPreviewRequestDto` accepts the same saved-theme id or custom
branding override as generation, and `FundReportPackPreviewDto` echoes the normalized theme so
clients can verify styling before writing retained artifacts. Delivery artifacts apply the selected
theme to rendered HTML/PDF packet presentation and retain the same theme details in XLSX metadata,
keeping client-facing packet styling tied to the governed contract rather than browser-local copies.
`ReportingScheduleDeliveryPlanDto` carries schedule-to-recipient delivery plans with PDF/XLS/CSV
format sets, email-link or secure-portal mode, readiness text, due/as-of posture, last retained
delivery attempt metadata, latest package artifact counts, checksum integrity summaries, and
version stamps plus the schedule or last-package branding theme. It also carries the last retained
download summary, access-expiry timestamp, package access/channel summaries, notification proof,
report-writer dataset/grid summaries, and entitlement scope from the package evidence packet so clients can show whether the latest
scheduled no-code package was generated from a retained dataset and whether its pivot/Top-N/formula grids were rendered,
as well as whether it was company-wide, private, or restricted to specific user/group/company
principals. Legacy delivery package `accessLinks`, including `artifact-xls`, are retained only as
historical compatibility data and must not be used for new recipient access. Governed recipient
access uses an opaque, expiring, revocable grant whose bearer is returned once in a URL fragment,
exchanged in a no-store POST body, and never included in list/detail DTOs. Artifact retrieval is
bound to the released run, immutable package and artifact scope, tenant, audience, expiry, maximum
uses, and exact retained-byte integrity.
`ReportingRunAuditTrailDto` exposes retained generic Reporting run lineage with run/template/as-of
metadata plus timestamped actor/action/notes rows, letting browser, WPF, and export consumers inspect
the same audit trail persisted by the orchestration store instead of relying on collapsed action
labels. For no-code report-writer runs, the audit trail also echoes the retained dataset source id,
label, and row count from the manifest so audit consumers can prove which governed dataset backed the
generated grids without reading package artifacts first.
`FundReportPackGenerateRequestDto` accepts either a `BrandingThemeId` or validated
`BrandingThemeOverride`, and `ReportPackPublishRequestDto` can retain that selected
`ReportBrandingThemeDto` on the publication manifest for downstream packages. Browser, WPF,
distribution, and retained-artifact readers therefore consume the same branding contract instead of
inventing presentation metadata locally.
Report template contracts now also carry the governed authoring lifecycle for built-in and custom
template versions: draft requests, review submission, approval/rejection decisions, immutable
built-in markers, latest-approved posture, validation issues, approval references, and audit events.
Template definitions can include report-writer grid definitions for detail, pivot, Top-N,
contribution, and formula-backed tables, and render responses carry structured grid rows, columns,
warnings, lineage metadata, optional data-dictionary fields, and validation checks alongside the
compatibility rendered-content string. The lineage payload includes input/output row counts,
filtered-input row counts, source fields, metric source mappings, formula dependencies, and saved-filter lineage so report previews and exports can retain
an auditable dataset trace. Render requests can also carry a temporary `Grids` override, allowing
no-code clients to preview an unsaved drag/drop layout through the shared renderer without mutating
the approved template record. Keep those template lifecycle and grid fields shared so Reporting,
browser, WPF, and endpoint tests use the same version-approval and no-code report-writer vocabulary
instead of maintaining client-local template state. Workstation
template metadata also carries report-writer row fields, column fields, metrics, formula
expressions, Top-N, sort settings, saved filters, and source-field catalog entries with field role,
data type, dataset, label, and description metadata. Operator clients can render no-code writer
canvases and drag/drop palettes without parsing template JSON, deriving grid composition from
count-only summaries, or guessing which source-backed portfolio, analytics, consolidation, and
generated contribution fields are available.
Workstation template metadata now projects the same audit/version-control fields used by the
governance record, including based-on template id, created/updated/submitted/approved/rejected
actors and timestamps, decision rationale, approval reference, validation issues, and retained
template audit events. Operator clients should render those fields directly instead of inferring
version lineage from display strings.
Template
definitions and report-pack workflow records also carry `ReportAccessPolicyDto` with private,
restricted user/group/company, and company-wide modes; workstation template payloads expose access
mode, summary, and accessibility posture so clients do not invent report audience rules locally.
Generic Reporting run manifests can retain the resolved policy from the approved template, allowing
scheduled generated-run delivery evidence to preserve restricted user, group, company, or private
entitlement scope instead of broadening no-code report packages to company-wide access.
`WorkstationReportAccessAuditSummaryDto` adds aggregate user/group/company access evidence to the
Reporting payloads, including visible and hidden template, report-pack, schedule, delivery, and
structured-export counts plus generic denial reasons, so browser and WPF clients can explain
locked report scope without leaking private report names.
Pilot readiness contracts also carry W4 acceptance evidence categories and roles so acceptance proof
can be distinguished from evidence-vault manifest/export support in serialized artifacts.
Report-line provenance carries the reported value plus run, source-session, ledger-entry,
provider-event, Security Master definition, reconciliation-case, reconciliation-run,
reconciliation-outcome, and approval pointers so each retained line can be traced back to the source
workflow evidence before publication. It also carries the Financial Record Explorer id and href used
by browser and WPF clients to open the shared ledger, portfolio, or Security & Instrument Explorer
for that retained line. Generated report-pack lineage pointers also carry optional display labels, source-system
tags, related ledger or journal evidence IDs, line amounts, latest evidence timestamps, and API
routes back to run continuity, ledger trial-balance, reconciliation, and Security Master search
evidence. Keep these fields shared so browser, WPF, and service tests enforce the same publication,
drilldown, and no-orphan-evidence rules.

Fund-structure contracts include the shared entity setup draft, validation summary, graph preview, and create-result payloads used by WPF, browser, and `/api/fund-structure` to create organization, business-lane, client/fund, legal-entity, vehicle, investment-portfolio, ownership, and account-handoff records without UI-local command vocabulary. The shared `IFundStructureService` contract lives in `Services/` so browser, WPF, Identity scoped-access lineage, endpoint, and composition consumers can depend on the fund-structure orchestration contract without depending on Application implementation types. The shared `IFundAccountTraversalQueryService` contract also lives in `Services/` so fund-account endpoints can use the same authoritative Fund -> Owns -> Account traversal contract while Identity owns the current cached implementation. `IGovernanceSharedDataAccessService` is contract-owned for the same reason: governance structure views should consume a shared Security Master, price, and backfill accessibility summary shape while Application keeps the current implementation. Fund-structure contracts include the ledger mapping workbench payload used by Accounting
surfaces to show account-to-ledger-group assignment source, unresolved mapping issues,
and recommended operator action without requiring clients to duplicate mapping precedence rules.
Investment Accounting Transaction Lab contracts carry shared preview payloads for trades,
dividends, fees, accruals, corporate actions, and broker-reconciliation examples. These payloads
reuse the balanced expected-journal preview contract and add trial-balance impact,
reconciliation expectation, source run/session, statement/case, and evidence ids so browser, WPF,
and endpoint services can reason about Books Before Broker accounting impact without client-local
accounting rules. Requests can now opt into `BooksBeforeBroker` preview mode, which returns
server-owned broker-staging readiness, required approvals, blockers, evidence ids, and expected
broker action before any paper/live movement is routed.

Identity auth contracts moved to `src/Meridian.Identity/Contracts/Auth` and are published under
`Meridian.Identity.Auth`. Role/profile, permission, scoped-access request/result, and audit-event
payloads, including approval-limit and segregation-of-duties metadata, should stay Identity-owned
so browser, desktop, endpoint, and F# policy consumers share the same authority-configuration
vocabulary without keeping auth DTOs in the generic contracts project.

Operations approval policy contracts include a shared approval policy matrix for close governance,
governed approval-policy rule upsert requests, result envelopes, and audit-event metadata.
Close-calendar contracts summarize workflow due posture from server-derived close checklists and
include governed item upsert requests, result envelopes, and audit events for owner/due-date
configuration.
These payloads describe server-owned approval actions, reviewer independence, required permissions,
report-pack requirements, checklist-control approvals, audit event types, rule-change rationale,
next due task, readiness, readiness components, blocker codes, next actions, due-date ownership,
and route contracts so Settings, browser, and WPF clients can render and configure the same policy
without duplicating enforcement rules.

Evidence workflow contracts now carry policy-owned SLA/freshness assessments and the Meridian
Assurance Score on packet completeness. Keep provider validation, replay checks, reconciliation,
approval, and report freshness policy output in shared DTOs so browser and WPF clients render the
same cross-workflow readiness signal without local scoring rules.
Evidence packets and graph responses also carry the v0.18 proof-chain coverage model for Source,
Normalization, Reconciliation, Ledger, Capital accounts, Close, Reporting, Delivery, and Audit
layers. Keep this contract-owned so client workbenches display Operational Evidence Graph coverage
without reclassifying packet nodes locally.
The shared `ISecurityValidationGateService` contract lives in `Services/` and returns
Security Master validation DTOs from `SecurityMaster/`; Backtesting, Execution, Strategies, browser,
and WPF consumers should depend on this contract rather than the Application-layer implementation.
Environment Design service contracts also live in `Services/` and return DTOs from
`EnvironmentDesign/`; browser, WPF, and host composition should depend on those contracts while the
Workflow module provides the current local-first `EnvironmentDesignerService` implementation.
ETL contracts include `EtlJobDefinition`, run/export/preview result payloads,
`IEtlJobDefinitionStore`, and `ISftpFilePublisher`. Keep the SFTP publisher port contract-owned so
Data Integration-owned services can target SFTP without depending on Infrastructure, while the
Infrastructure adapter implements transport-specific connection, staging, post-processing, and
publishing details. SFTP source and destination definitions carry `hostKeySha256Fingerprint` so
shared job definitions can pin remote server identity without leaking transport-library types into
Contracts. Source definitions also carry post-processing intent so local and SFTP readers can leave,
delete, archive, error-route, or mark completed files consistently after a successful import. The
transport adapter accepts either normalized 64-character hex SHA-256 fingerprints or OpenSSH-style
`SHA256:<base64>` fingerprints and normalizes them before host-key comparison.

Event-pipeline metrics and monitoring delivery contracts live in `Monitoring/` under
`Meridian.Contracts.Monitoring`. Keep `IEventMetrics`, `MetricsSnapshot`, and
`IMonitoringWebhookSink` contract-owned so Application
notification services, Platform tracing/monitoring, diagnostics endpoints, WPF shell, and shared
browser endpoints can depend on the same metric and alert-delivery shapes without introducing
Application-layer dependencies. Runtime pipeline statistics live in `Pipeline/` under
`Meridian.Contracts.Pipeline`; keep
`PipelineStatistics` contract-owned so Platform backpressure alerting can observe Application
pipeline state without referencing Application implementation assemblies.
Operational scheduler contracts live in `Services/`. Keep `IOperationalScheduler`,
`IOperationalTradingCalendar` (plus the obsolete `ITradingCalendarProvider` compatibility alias),
operation types, resource requirements, scheduling decisions, slots, trading sessions, and
maintenance-window records contract-owned so deterministic local scheduling behavior can be
implemented in Platform while tests, future hosts, and operator surfaces consume the same
scheduler shape.
Evidence Vault identities also expose retained artifact metadata, grouped request lists, and
support request rows for file-backed evidence bundles: storage kind, artifact id, kind, relative
vault path, content hash, retained size, source route, canonical subject linkage, request-list
target, typed close/audit/tax/report-package/operational-event request-list family, highest
severity, blocked outputs, missing/stale evidence requests, blocking work-item references, and
validation support issues. Retained artifact references and copied vault artifacts
can also carry capture channel/source metadata plus extracted fields with confidence, review state,
expected value, validation status, and linked record identity. Keep that metadata shared so packet,
report, approval, screenshot, statement, audit, tax, close, and validation producers can enforce the
same retained-artifact, extraction, and request-list vocabulary. Request-list index DTOs should stay
contract-owned so close, audit, tax, report-package, browser, and WPF review surfaces can query the
same frozen support posture without parsing manifest JSON. `EvidenceVaultIdentityDto.ManifestSnapshot`
is the public frozen-manifest contract over that retained package, carrying package kind/id,
typed package family for close binders, audit packets, report support packages, tax support packages,
and event support packages, content hash, document snapshots, support request snapshots, and linked
operational objects for close, report, tax, and audit packages.
`EvidenceDocumentDto`, `EvidenceDocumentLinkDto`, `EvidenceRequestDto`, and `EvidenceManifestDto`
name the document-intake surface explicitly over the retained vault: document identity carries
classification for bank statements, admin packages, valuation support, capital notices, invoices,
tax/audit support, agreements, custodian files, immutable source hash, received timestamp, source
imported-file adapter seams, intake source kind for uploaded content, local/imported files, email,
SFTP, API, and portal-download adapter references, actor, tenant/scope, extraction status including pending, extractor id,
reviewer state with human-confirmed field rows for accepted evidence, audit trail, explicit
support-only authority flags, and links to period, portfolio, fund, account, instrument, journal,
reconciliation case, report line, or close task objects. The same source facts are also grouped in
`EvidenceDocumentSourceRecordDto` as the immutable receipt record, including hash, receipt time,
channel, actor, tenant/scope, source system/reference, and receipt hash for manifest and review
consumers that need a single provenance object. `EvidenceVaultDocumentQueryDto`
and `EvidenceVaultDocumentEntryDto` provide the shared browser/WPF queue shape for retained
documents, including vault context, manifest route, open support-request count, and filters for
classification, typed channel kind, extraction state, reviewer state, subject, tenant/scope, and
linked object.
`EvidenceVaultIntakeRequestDto` and `EvidenceVaultIntakeResponseDto` extend that vocabulary to
API-backed document intake: callers provide the evidence subject, channel, file name, uploaded
base64 payload or an `EvidenceDocumentIntakeSourceDto` local/imported/adapter source reference, optional
expected SHA-256 hash, source reference, extraction fields, lifecycle metadata, document
classification, intake channel kind, reviewer state, object links, and lookup linkage, while the response returns the
retained artifact path, content hash, capture metadata, extraction review fields, document record,
and vault identity. Non-ready extraction fields are part of the shared support-request vocabulary so
direct intake can freeze close, audit, tax, report-package, or event request lists without browser or
WPF clients parsing manifest JSON. Intake and manifest export both populate the same public
manifest snapshot on the vault identity so browser, WPF, and close binder consumers do not have to
deserialize the retained manifest payload to discover frozen documents or requests.
Accepted document review requests must carry at least one `EvidenceDocumentConfirmedFieldDto`,
keeping accounting-grade evidence behind a human-confirmed field trail instead of a status-only
transition. `EvidenceDocumentAuthorityDto` remains support-only by default: documents can support,
block, suggest, and link, but cannot approve, post, certify, or release authority-bearing outputs.

Audit Trail Explorer contracts live under `Workstation/AuditTrailExplorerDtos.cs` and normalize
retained audit records into cross-object timeline rows with object kind, object id, actor,
correlation, related-object ids, metadata, evidence routes, and action-ledger proof fields. Keep these query and result
payloads contract-owned, including object-kind/object-id and related-object filters, so browser and
WPF clients search the same audit vocabulary instead of inventing client-local timelines. Manual
override rows now use `OperatorAction` object kind keyed by override id, and circuit breaker rows
use `ExecutionControl` object kind with control-route evidence links for operations review.
Action-ledger proof fields publish the source ledger, source-local sequence, current event hash,
previous event hash when the source owns one, and status so v0.18 audit evidence can show the
immutable event trail without client-side reconstruction.
`UiApiRoutes` also owns the canonical workstation root route constants for Strategy, Data,
Accounting, Reporting, Trading, and Portfolio while retaining Research, Data Operations, and
Governance constants as compatibility aliases. Shared endpoints and clients should consume the
canonical constants for new route references so visible workspace routing stays aligned across
browser and WPF surfaces. Contract XML documentation should describe visible workspaces as
Strategy, Data, and Accounting. Legacy Research, Data Operations, and Governance identifiers are
route or serialized payload compatibility concepts only, not active workstation contract type names.

Instrument Passport contracts are attached to the shared Security Master workstation trust
workbench payloads. `InstrumentPassportDto` carries identifier and provider mappings, lifecycle
events, corporate actions, pricing/trading-parameter readiness, downstream usage, and trust posture
so browser and WPF clients do not rebuild governed passport semantics locally. Provider-confidence
rows expose mapping source, freshness, confidence score, identifier-conflict links, and override
history for each provider symbol mapping. The same passport now carries an operations workbench
with identity, provider-evidence, terms, readiness, and handoff panels so browser and WPF clients
can render valuation, ledger, reconciliation, close, and report readiness without local readiness
rules.

Security Master custom asset profile contracts live under `SecurityMaster/` and define versioned
profile definitions, typed field schemas, identifier preferences, lifecycle states, accounting-impact
hints, pinned profile-backed terms, and approval metadata. Keep these contracts shared so future
Data, Settings, browser, WPF, and endpoint flows validate the same no-code custom asset model
instead of accepting client-local JSON shapes.
`SecurityAssetClassCatalog` also exposes `CustomAsset` so create workflows and projection consumers
can distinguish profile-backed alternative assets from generic `OtherSecurity` fallback records.
Alternative asset operations are represented as first-class Security Master asset classes for
`StructuredCredit`, `PrivateFundInterest`, `PrivateCompanyEquity`, `RealEstateHolding`, and
`CommitmentGuarantee`, while `DirectLoan` remains the private-credit class. `StructuredCredit`
carries typed tranche terms at asset-class terms version 2 (`structuredCreditKind` from the
`structured-credit-kind` taxonomy, `seniority`, `attachmentPoint`/`detachmentPoint` as fractions
of the deal balance, `weightedAverageCoupon`/`weightedAverageMaturityMonths`/
`weightedAverageLoanAgeMonths`, and the CLO `reinvestmentPeriodEnd`/`nonCallPeriodEnd` dates); all
are optional, so a version-1 payload reads unchanged, and the pool statistics bridge to the
`structuredProduct` economic module. It reads through version 4: version 3 adds only the optional
`scheduleConventions` block and version 4 only the optional `callSchedule` and `putSchedule`
arrays. Both versions are writable, but a populated conventions block remains refused until the
class declares the required root schedule anchors. The registry keeps
`CustomAsset` as the governed compatibility and wide-capture fallback for profile-backed records
that cannot yet be upgraded to one of those minimum first-class classes.
`SecurityAssetPackRegistry` defines the additive asset-pack registry contract for wide capture and
narrow automation: each pack declares contract schema dimensions, lifecycle events, valuation
methods, lifecycle-event automation coverage, journal-template rule hooks, structured template
rules by lifecycle event/accounting basis/currency scope/entity scope, validation rules, reporting
taxonomy, automation depth, an admission policy for wide capture/narrow automation, and the policy
that asset packs extend accounting through event-to-template mappings without changing the core
ledger. `CreateCandidateDescriptor`, `ValidateDescriptor`, `ValidateAll`, and `ValidateCandidateSet`
provide the contract-level admission gate for new packs, checking required schema sections,
supported lifecycle and valuation methods, lifecycle capture/automation coverage, structured
journal-template scopes, validation/taxonomy coverage, evidence-gated automation policy, and the
core-ledger extension policy before an asset pack is exposed as registry-valid. Candidate descriptor
creation gives imported or proposed packs the same standard schema, lifecycle coverage builder,
template rule derivation, validation taxonomy, and admission policy as built-ins; candidate-set
validation then proves their schema and asset-class claims against the built-in registry without
mutating the built-in list or adding asset-specific core-ledger paths.
`MultiAssetCoverageSummaryDto` carries those pack
descriptors beside asset-class readiness rows so shared browser, WPF, and endpoint clients can
inspect supported asset packs without rebuilding registry rules locally.
`SecuritySearchRequest` carries optional `customProfileId`, `profileVersion`, `profileFieldKey`,
and `profileFieldValue` filters so shared clients can find profile-backed alternative assets
through the canonical Security Master search route without depending on endpoint-local JSON.
Profile governance request/result DTOs carry draft, approval, rollback, lineage, audit event,
rationale, actor, approval-reference, and correlation metadata so Data, Settings, browser, WPF, and
endpoint tests share the same governed profile lifecycle contract.

Strategy run comparison and diff contracts live in `Workstation/StrategyRunReadModels.cs`.
`RunComparisonDto` preserves the SDK's named JSON values for `SortinoRatio` and `ProfitFactor`
(`"Infinity"`) and unavailable `Xirr` (`"NaN"`). `EquityCurveSummary.SortinoRatio` follows the same
contract, including nested comparison curves and portfolio drawdown profiles. Handling stays scoped
to those properties; unrelated metrics and endpoint JSON options remain strict.
Run diff payloads include base/target mode and engine plus final-equity, drawdown, Sharpe,
return, fill-count, net-P&L deltas, strategy id/version metadata, lineage relation,
compatibility level, artifact completeness, and warnings so browser, WPF, and service tests can
compare strategy versions and engines without endpoint-local DTOs.
Strategy promotion readiness contracts also carry retained approval checklist and evidence
references so paper-to-live promotion gates remain contract-owned and browser/WPF clients can show
the same human-approved evidence requirements without local promotion-state rules.
Trading readiness contracts also expose broker execution reconciliation evidence when a broker-backed
gateway is active: the shared payload carries broker/OMS open-order match counts, break details, and
a stable broker execution reconciliation work-item kind so clients do not infer live-readiness parity
from order rows. The same readiness payload now separates paper operation readiness from live
operation readiness: `ReadyForLiveOperation` fails closed until the live promotion trace,
account-scoped brokerage sync, and broker execution reconciliation evidence all clear, and
`LiveOperationBlockers` names the remaining shared blocker codes. `LiveOperationRequirements`
also exposes the approved live-promotion trace plus each W7 checklist/evidence item as typed rows
so clients can show trusted data, paper validation, reconciliation, accounting records, governed
reporting, governance sign-off, exception handling, rollback/kill-switch, audit retention, and
broker parity without duplicating checklist-token rules.
Strategy briefing contracts live in `Workstation/StrategyBriefingDtos.cs` and provide the
canonical Strategy-named payloads for run drill-ins, saved comparisons, alerts, "what changed"
items, workspace summary, and the full briefing DTO. Older `ResearchBriefing*` contracts are
retained as compatibility payloads while WPF and new consumers move to the Strategy names.
The workstation bootstrap contract in `Workstation/WorkstationBootstrapDtos.cs` now exposes
`WorkstationStrategyPayload` as the canonical payload for `/api/workstation/strategy`;
`/api/workstation/research` remains a compatibility alias for existing clients.
Data upload template, preview, and bank-statement import result contracts live under
`Workstation/DataUploadDtos.cs`. The Data bootstrap payload includes the upload-template catalog so
browser and WPF clients can render the same trade, transaction, bank-statement, asset-information,
servicer position statement, servicer remittance statement, and entity-configuration intake
templates while upload preview results remain retained source
evidence, validation issues, and bounded sample rows only. Bank-statement import responses identify
the retained source path, imported batch, target bank account, statement date, and line count after
the shared endpoint applies evidence through the fund-account service.
Custodian/broker statement connector commit results live in `Workstation/StatementConnectorDtos.cs`
and stay additive: successful imports return retained break ids, reconciliation case ids, legacy
case-route arrays, and `StatementImportReconciliationCaseLinkDto` structured reconciliation case
links with break id, route, status, priority, reason, and suggested next action alongside Evidence
Vault identity, Evidence Workbench route, reconciliation route, and operator next actions so browser
and WPF clients can deep-link into the exact casework opened by the statement run without relying on
parallel arrays.
The same additive contract family carries persisted statement-fetch schedule and upsert payloads.
Schedules expose an explicit `SourceKind` (`broker` or `custodian`) so background imports preserve
the same reconciliation classification as file imports; omitted values on older upsert clients and
persisted snapshots default to `broker` for compatibility.
Direct Lending servicer statement requests and results live in
`DirectLending/DirectLendingWorkflowDtos.cs`. Source selectors, provider event and
predecessor IDs, operation IDs and review evidence are additive. Preserve v1 row hashes
for comparison. Use the server-derived owner, revision, disposition and permitted action
from `DirectLending/ServicerRemittanceDtos.cs` to display current eligibility.
`RemittanceFence` binds a typed loan command to a specific claim. HTTP clients cannot
supply that authorization through command metadata.
The same workstation contract file owns the multi-asset operational coverage DTOs returned by
`/api/workstation/portfolio/multi-asset-coverage`: `MultiAssetCoverageSummaryDto`,
`MultiAssetClassCoverageDto`, `MultiAssetEvidenceRequirementDto`, and
`MultiAssetReadinessBlockerDto`. Each asset-class row also carries
`MultiAssetDrillThroughTargetDto` entries for Security Master passport/profile, provider evidence,
reconciliation casework, ledger mapping/evidence, Asset Operations detail, and close readiness.
Private-credit `DirectLoan` rows can also carry loan-schedule, commitment/covenant, and paydown/obligation targets, while
structured credit, private-fund, private-company, real-estate, and commitment/guarantee rows carry
class-specific trustee/servicer, factor, collateral tape, administrator/GP, capital call,
distribution, NAV, cap-table, appraisal, debt-service, fee-accrual, covenant, and release/expiry
targets. `CustomAsset` rows remain available for profile-lineage, servicer/trustee, valuation/NAV,
and obligation close-readiness compatibility coverage. Browser, WPF, and shared endpoint clients
should render those rows as supplied instead of recalculating asset-class readiness, ledger
coverage, reconciliation status, or close blockers locally.

Asset Operations terms/obligations timeline contracts carry the shared projection view for
expected cash flows, projected obligations, retained evidence posture, variances, ledger support,
formula trace, and next action. Browser and WPF clients should render `AssetTermsObligationsTimelineDto`
and its event/variance rows as supplied instead of rebuilding projection math or source-support
rules in UI-specific DTOs. Event kinds are open text: a Bond with a declared call or put schedule
carries `IssuerCallExercise`, `HolderPutExercise`, `IssuerCallNoticeDeadline` and
`HolderPutNoticeDeadline` rows instead of `CallPutReview`, and the timeline's `ExtensionPayload`
then carries a `declaredExercise` object (`status` `Resolved` or `Blocked`, `blockers` with `code`
and `reason`, `diagnostics`). `EngineVersion` is evidence to display, not a value to branch on.

`Workstation/MarginLoanHistoryDtos.cs` carries the margin loan each broker last reported per recorded
UTC day. A null loan means not reported, a missing day has no row, and amounts are exact JSON strings.
It has no rate, average or cross-account total; clients must not derive one.

Brokerage sync activity payloads are fund-account scoped under `Workstation/BrokerageSyncDtos.cs`.
Keep readiness and work-item decisions on `WorkstationBrokerageSyncStatusDto` and reserve
`FundAccountBrokerageSyncActivityDto` for durable account-level evidence, positions, orders, fills,
and cash-transaction details. Fill rows can carry explicit provider-reported realized P&L for
shadow-book review, but that value stays optional because many providers do not expose it in
activity feeds. Activity rows can also retain explicit provider corporate-action and factor events
for split, dividend, amortization, paydown, and factor-schedule evidence instead of forcing
reconciliation to infer every candidate from positions or cash activity. Provider-ledger
reconciliation payloads in the same file are also fund-account
scoped and compare the latest provider projection with Meridian's internal
account-balance snapshot plus Security Master coverage posture. Account-balance snapshots carry
optional realized and unrealized P&L fields so shadow-book comparisons can use retained internal
book values when those measures are available. The retained shadow-book comparison lines also carry
custodian-statement versus provider-position quantity and market-value rows when statement lines are
available for the snapshot date, plus bank-statement cash closing balance and income cash-flow rows
against retained ledger/provider activity. Non-primary shadow-book variances are promoted into the
same break payload stream so custodian, bank statement, income/accrual, realized P&L, unrealized
P&L, and pending-settlement availability issues can age, be assigned, require sign-off, and seed
casework like primary provider-ledger breaks. Reconciliation break payloads carry stable break keys, owner
assignment, tolerance, first/last-observed aging, sign-off state, and a structured
`ReconciliationBreakExplanationDto` with source systems, probable cause, ledger impact, suggested
next action, and evidence links so controller workflows can treat provider-ledger variances as
accounting-grade case records without rebuilding "Explain the Break" copy locally. Security Master
classification gaps and stale resolved provider mappings from provider-ledger reconciliation route
through steward-owned casework metadata instead of generic fund-accounting sign-off. The detail contract
also carries provider capability checks for account support, held asset-class position support,
historical quote/valuation-mark support, corporate actions, and factor schedules before controller
close readiness treats the provider evidence as clean. It also carries Security Master confidence passports for provider positions, including resolution
source, provider freshness, confidence score, validation issue codes, identifier-conflict evidence,
and retained Security Master override audit history when an operator override exists for the
resolved instrument. Stale provider evidence is represented directly on the passport with a capped
confidence score and `PROVIDER_EVIDENCE_STALE` validation issue code, not only in the account-level
provider freshness component. When break-queue storage is registered, stale resolved passports can
also be retained as Security Master steward cases with provider sync cursor and sign-off metadata.
Ledger amount provenance payloads expose structured strategy/run links in addition to generic
evidence rows so a report line drilldown can show the originating run id, label, route, source, and
whether the run pointer was captured at the selected line scope.
Corporate-action readiness now includes retained provider evidence candidate rows for equity
corporate actions, factor schedules, loan schedules, income cash activity, and principal/paydown
cash activity so downstream accounting and Security Master workflows can inspect the exact provider
event, required feed, attribution status, amount, quantity, and retained evidence source without
rebuilding the projection. The readiness contract also distinguishes generic provider corporate-action routing
from factor-schedule routing, so fixed-income and structured candidates can show whether
factor/coupon/principal feed support is actually routable. It also carries ledger-effect rows that
classify factor events as valuation inputs, loan-schedule events as valuation inputs with principal
context, attributed dividend/interest cash activity as cash/income journal-preview support, and
attributed principal/paydown cash activity as cash/principal journal-preview support. The readiness
contract now also exposes Security Master schedule feed rows that map each retained provider
candidate/effect to the target Security Master feed kind, required provider feed, factor/cash
amounts, attribution status, and whether the row can update Security Master history and support
ledger valuation. Degraded candidate rows can also be represented as durable
reconciliation casework with
Security Master steward sign-off metadata. Account close-readiness contracts consume the same
readiness evidence and require matched Security Master schedule feed rows that can update Security
Master history and support ledger valuation before fixed-income or structured positions can be
marked ready for close. Close readiness also treats retained
shadow-book comparison breaks as reconciliation review blockers and bridges retained Security Master
passports to open global Security Master casework for the same held securities, so pending
identifier-conflict or operator-override cases remain visible in the controller score.

Report-line provenance payloads live with the fund-operations workstation contracts.
Ledger period and cross-period reporting DTOs expose closed-period trial-balance rows and P&L
summary totals with accounting-basis, policy, prior-period variance, open-break count, and signoff
posture so clients can render period close and cross-period reports without recomputing ledger
semantics locally. `CloseLedgerPeriodRequest` carries action-origin metadata because reviewed
automation can summarize close posture but cannot lock an accounting period for a human operator.
`LedgerPeriodPnlSummaryDto` also separates realized revenue/expense net income
from accrual-basis adjustment impact and retains the accrual adjustment lines used for the split.
`LedgerTrialBalanceReportDto` wraps closed-period trial-balance detail rows with locked-period
status, aggregate totals, accounting-policy lineage, and a SHA256 report signature so browser, WPF,
export, and audit clients can verify the same period report payload.
`LedgerAmountProofDto` is the shared browser/WPF contract for one posted debit or credit amount.
The subject uses immutable journal and line identifiers and a debit/credit side; `LedgerAmountScopeDto`
retains tenant, company, fund, ledger book, and accounting period. The subject-addressed evidence API
returns verified retained evidence, status, and warnings in `EvidencePacketDto.LedgerAmount`.
A journal record alone does not establish source support. Missing or stale support requires review;
ambiguous identity, changed content, or foreign scope blocks proof.

The compatibility `LedgerAmountProvenanceDetailDto` report-pack reader now requires an explicit
`RetainedLedgerAmountDto` plus scoped lineage pointers and their retained source snapshot hash.
Account names, symbols, prose, report-level runs/artifacts, and guessed provider metadata cannot
establish an amount association. Older label-only manifests are unavailable for amount proof;
current report generation still needs a separate migration to emit these typed bindings.

Statement reconciliation payloads live under `Workstation/StatementReconciliationDtos.cs` and keep
source-file evidence, mapping/tolerance profile versions, normalized positions, cash, transactions,
match summaries, breaks, operator cases, run create/reconcile commands, run validation envelopes,
and run-scoped break rows in the shared contract lane. Statement case payloads expose durable
casework metadata for owner/SLA disposition, aging, threaded comments, statement-row attachments,
Explain-the-Break summaries, and audit events so browser and WPF clients can inspect broker and
custodian statement exceptions without rebuilding domain aggregates locally. Shared statement break
rows also carry retained case SLA due/warning/breach timestamps, SLA state, escalation label, and
escalation reason so statement-originated exceptions keep the same assignment and escalation posture
in browser, WPF, and evidence-package views. Keep these DTOs
additive and transport-safe so browser, WPF, retained evidence, and automation consumers can
reconcile custodian statements without referencing application, UI, or infrastructure types.

Direct lending command result codes distinguish validation failures, missing aggregates,
optimistic concurrency conflicts, and idempotency/command conflicts so persistence stores can return
operator-safe failure reasons without parsing exception text.

Direct lending terms carry an optional `ExcessPaymentApplication` rule (`HoldUnapplied`,
`PrincipalPrepayment` or `PrepaidInterest`) for the part of a payment left after every amount owed
is settled. A null rule behaves as `HoldUnapplied` (`EffectiveExcessPaymentApplication`). It is an
expand-only `init` member, omitted from JSON while null, so every terms version recorded before it
existed keeps its terms hash. Setting a rule is a material term and changes the hash, and the C#
and F# lanes pin that value identically. `OutstandingBalancesDto` also carries `PrepaidInterest`
and `UnappliedCash`, appended with 0 defaults so earlier positional constructions and persisted JSON
are unchanged. Both are owed *to* the borrower, so read models must not add them to outstanding
exposure. `LoanSummaryDto` carries both per loan for the browser and WPF loan books, appended with 0
defaults; `LoanPortfolioSummaryDto` totals still exclude them. Nothing sets them yet on `main`;
routing and journals follow in later PRD-115 increments; see the
[excess payment application blueprint](../../docs/engineering/blueprints/direct-lending-excess-payment-application.md).

Accounting reconciliation casework contracts are shared here: break queue items carry assignee, priority, SLA policy/state/timestamps, age band, versioned taxonomy, threaded comments with mention/evidence/hash metadata, evidence counts, sign-off/reopen metadata, source-origin metadata, and optimistic concurrency versions. Resolve/dismiss, casework command, and bulk casework request payloads carry `ActionOrigin` so reviewed automation can draft triage but cannot resolve, sign off, dismiss, or reopen accounting exceptions. Casework command, bulk-triage, taxonomy, SLA policy, validation-problem, and sequenced audit-event payloads must remain additive so browser and WPF workstation clients use the same Accounting workflow. `ReconciliationBulkCaseworkRequest.AssignToCurrentOperator` (init-only, omitted from JSON when false) asks the server to assign the selected cases to the authenticated operator. `OperatorSurfaceVisitDto` carries an operator's previous and current visit to a workstation surface, the shared baseline for "since your last visit" markers.

Manual journal entry contracts include private-capital entry types for capital calls,
distributions, subscriptions, redemptions, LP transfers, and management fees. `TreasuryLedgerContextDto`
is the shared audit context for those drafts and carries effective date, idempotency key, fund
event, capital account, investor, payment intent, and settlement references so browser, WPF,
Financial Operations, and ledger metadata use the same retry-safe fund-event vocabulary. `AccountingPostingCommandDto` is the shared event-accounting posting envelope for source-backed journal impact; it carries command, aggregate, period, ledger-book scope, source/correlation/causation, idempotency, reviewer state, treasury context, correction lineage, action origin, and typed evidence references so posting services and durable storage validate the same intent.
`AccountingBookContextDto` adds the ledger-book, period, basis, policy, currency, owner-scope, and
dimension snapshot used to validate that intent. It is an assertion for transport and evidence;
posting services must resolve server-owned book state and reject mismatches rather than trusting a
browser- or WPF-supplied snapshot. `AccountingRulePackReferenceDto` points to the existing
`AccountingPolicyRulePackDto` and selected rule/version, preserving one Rules Studio authority
instead of defining a second rule-pack model.
Asset Operations publishes additive `InstrumentRoleDto`, `BookPositionDto`,
`PositionEconomicStateDto`, `EconomicEventReferenceDto`, and `ProjectionLineageDto` records keyed by
canonical Security Master identity. Posting-candidate and command contracts may carry these optional
typed references alongside legacy source-event fields; populated representations must agree. The
types remain transport-safe and default-empty where they extend existing detail/projection payloads,
so older JSON and existing browser/WPF constructors remain compatible.
Security Master reconciliation events can additionally expose their typed
`EconomicEventReferenceDto`, `ProjectionLineageDto`, and retained evidence links. Older JSON and
positional callers remain valid; typed factor events use these fields to carry deterministic event
and projection identity into the existing posting-candidate route without accepting journal rows
from a client.
Append-only `PositionEconomicStateDto` rows may retain their typed `ProjectionLineageDto` so an
older factor event remains reconstructable after a later position update; older payloads default
that optional property to `null`.
Manual journal drafts, workbench reads, lifecycle requests, and evidence-attachment requests also
carry optional tenant/company scope so shared endpoints can stamp the authenticated accounting
context, resolve the tenant-scoped chart, and retain scoped lifecycle audit rows without trusting
browser- or WPF-supplied organization fields.
Accounting configuration contracts also carry the productized rules-studio vocabulary:
effective-dated posting rules, flat conditions, grouped `All`/`Any` condition sets, formulas,
allocation metadata, priority, dimensional scope through `LedgerDimensionSetDto`, generated posting lines, dry-run results,
persisted and ad-hoc rule/version-pinned test-case requests/results with expected generated posting-line assertions and saved-test evidence provenance, service-owned version history, promotion approvals, and
the dedicated promotion-approval request for approving a retained rule version with approver notes,
retained approval/review evidence that identifies the retained rule, rule version, and approval id in the same artifact,
human-operator action origin, and passing saved current-version regression tests whose retained evidence identifies the test case, expected rule, and expected version in the same artifact. Activation-readiness blockers for promotion-gated rules
remain contract-visible. Chart, template, posting-rule, regression-test, and promotion mutation
requests can carry `LedgerBookId`, `TenantId`, and `CompanyId`, and
`IAccountingConfigurationStore.GetAsync` accepts the same tenant/company/fund/book scope so clients
can address tenant-isolated fund-level and ledger-book-specific rule studios without sharing one
fund-wide workspace by accident. Accounting configuration audit events also retain optional
tenant/company scope so browser, WPF, and admin review surfaces can list mutation history without
blending same-company events across tenants. Dry-run generation expands positive static
or formula-backed allocation weights into generated posting lines, preserves balance through
residual rounding, and merges allocation target dimensions into the preview payload. Generated
posting-rule predicates can evaluate dimensional fields and external GL dimensions through the
same shared dry-run request, including explicit external GL field aliases such as
`externalGl.Department` and `gl.Department`.
`PostingRuleJournalCandidateRequestDto`, `PostingRuleJournalCandidateIssueDto`, and
`PostingRuleJournalCandidateResultDto` publish the next execution step after dry run: a source
event can be evaluated by the shared Rules Studio engine and returned as a governed journal draft
candidate with selected rule/version metadata, generated posting lines, retained evidence links,
blocking/non-blocking issues, and an approval-gated `AccountingPostingCommandDto` when validation
passes. Candidate requests also carry tenant/company scope alongside fund and ledger-book scope so
the dry-run and chart resolution path uses the same isolated Rules Studio workspace as accounting
configuration. `UiApiRoutes.LedgerAccountingConfigurationPostingRuleCandidates` exposes that shape
as the shared browser/WPF preview route. The candidate contract is non-posting by design; browser
and WPF clients must treat it as review input for the JE lifecycle, not as a ledger append.
`PostPostingRuleJournalCandidateRequestDto` and `PostedPostingRuleJournalCandidateResultDto` publish
the approved generated-candidate append contract behind
`UiApiRoutes.LedgerAccountingConfigurationPostingRuleCandidatePosts`; that route requires the
candidate aggregate to be the target `LedgerBookId` while `SourceEventId` remains the economic event
identity, allowing one event to post separately into GAAP, cash, tax, statutory, or primary books.

A successful draft preview returns ordered `resolvedAccounts`. Each item identifies the generated
line, resolved chart node, final ledger account, debit and credit, currency and dimensions. For a
new ordinary candidate, preserve the reviewed list and send it as `expectedResolvedAccounts` on the
approved post request. Keep the binding debit and credit as decimal strings when round-tripping
JSON through a browser. If rebuilding the candidate resolves different accounts or line values,
obtain a new preview and review. A canonical asset candidate uses its retained Drafted result for
this comparison. The list is concurrency and intent evidence. Posting authorization still comes
from the existing certification, approval and ledger controls.

For the canonical asset workbench, new protocol 2 approval decision bytes bind both the source
request fingerprint and the fingerprint of the reviewed Drafted result. The capability response
exposes the latter as `candidateResultFingerprint` for bound drafts. Previously retained protocol
1 decision bytes can verify historical posting recovery for their original unbound drafts.

Posting and allocation formula references are fail-closed contract concerns: duplicate formula ids,
missing formula references, and formula-backed allocation weights that resolve non-positive surface
as critical validation issues in workspace validation and dry-run previews. Rules sharing source
event, priority, effective-date window, and overlapping dimensions are reported as
critical priority conflicts unless required amount predicates make the rules mutually exclusive, so
operators must make dry-run selection deterministic before activation. Dry-run results also expose
`rule.no-candidate-match` when effective rules exist for a source event but all candidates are
rejected by dimensional scope or predicates, preventing clients from treating an empty generated
posting preview as a valid non-posting outcome. Manual journal lifecycle contracts carry
submit, approval, posting, rejection, close-lock, reversal, and rebook actions plus transition audit and
evidence attachment payloads so posted entries remain immutable and corrections move through
separate drafts. Approval/rejection evidence, posting evidence, close-lock evidence, and correction
evidence must identify the relevant reviewer, posting, correction, or close-lock intent plus the
journal entry or accounting period on the same retained artifact, giving browser, WPF, and service
consumers the same retained-evidence provenance contract. Reworked `Draft` and `NeedsFix` entries
must not carry stale submitted, approved, posted, or close-lock metadata from an earlier rejected
review cycle, but their lifecycle transition history remains retained for audit reconstruction.
Close and reporting contracts publish `ClosePeriodPlanDto`,
`ClosePeriodPlanConfigurationDto`, `UpsertClosePeriodPlanConfigurationRequestDto`,
`SignOffCloseTaskRequestDto`, `LateAdjustmentRequestDto`, `ReviewLateAdjustmentRequestDto`,
`ReviewCloseEvidenceRequestDto`, `CloseEvidenceReviewDto`, `LockClosePeriodRequestDto`,
`ClosePeriodLockResultDto`, `CloseOperatingCoverageItemDto`, and
`AccountingReportPackageBundleDto` so
browser and WPF consumers use the same dependency, role-scoped sign-off requirement, governed
close-plan setup with configurable task approval role/count plus multi-role sign-off matrix rows,
dependency reason retention, and optional
loaded-configuration timestamp guard, close-calendar milestone,
evidence-backed close task sign-off whose retained artifact identifies the task, sign-off role, and workflow or period, materiality, retained
late-adjustment approval/rejection with request-, journal-, workflow-, or period-specific evidence
on the same retained artifact, retained active-blocker evidence reviews that remain separate from
validation clearing, service-owned operating coverage rows for setup, dependencies, sign-off
matrix, late adjustments, blocker review, and period lock, governed period-lock request/result, financial statement, investor capital
statement, realized gain/loss, NAV, export-artifact manifest, certification, validation, and restatement vocabulary.
Operations Continuity workflow start, summary-list, and workflow projection DTOs can carry an
optional `LedgerBookId`, and close-plan DTOs preserve that book scope so close/reporting clients can
remain ledger-book-native after workflow handoff. Close-backed report package contracts treat ledger-book
scope as evidence scope as well: retained ledger, reconciliation, rendered-report, and NAV support
links are expected to name the selected book before the package is ready for certification.
Posting-rule promotion approval, close sign-off, late-adjustment, report-package certification, and external GL export certification
request DTOs also carry `OperationsActionOriginDto` so reviewed automation can draft support but
cannot approve, sign off, certify, or retain governed accounting evidence without a human operator.
Report export artifacts also expose a controlled retrieval manifest with content hash, evidence links,
certification state, and `ExternalPostingAllowed = false` so clients can prove what would be exported
without enabling live external posting.
External GL export package manifests expose the same controlled-review posture for guarded
QBO/Xero/NetSuite artifacts: generated mapped lines, validation state, retained evidence, content
hash, mapping/reconciliation lineage, and `ExternalPostingAllowed = false` remain visible without
enabling live posting. Import summaries carry a stable `ContentHash`, and reconciliation summaries
carry the selected import hash as `ImportContentHash` so shared clients and export certification
guards can detect provider-evidence drift beyond row totals or provider-facing reconciliation ids.
Provider rows also publish shared mapping-requirement DTOs for account mapping, journal lineage,
trial-balance tie-out, and dimension mapping so browser, WPF, and admin setup surfaces can render
QBO/Xero/NetSuite-specific guarded-export prerequisites without hard-coding provider vocabulary.
`AccountingTenantAdministrationProfileDto` carries retained enterprise setup controls and now also
includes `AccountingApprovalQueueConfigurationDto` rows for queue id, display name, workflow kind,
required approval role/count, segregation policy, and evidence requirement so browser and WPF
Configure persist approval queue setup through the shared Accounting System profile instead of
checkbox-only readiness posture. The same profile now carries
`AccountingDimensionMappingConfigurationDto` rows for mapping id, provider id, Meridian dimensions,
provider dimensions, and evidence requirements so dimension-map setup is retained as structured
tenant/company configuration rather than only a certification flag.
Export packages also retain mapping profile, reconciliation, and balanced-reconciliation lineage so
Financial Operations can revalidate the current external-GL mapping and latest reconciliation state
before certification.
`SubmitManualJournalEntryApprovalRequest` carries action-origin metadata because reviewed
automation may draft journal content, but cannot submit the durable approval record on behalf of a
human operator. Manual-journal save, validation, submit, evidence-attachment, and lifecycle
requests can also carry requested `LedgerBookId` scope so the shared service rejects cross-book
draft mutations before normalization, persistence, approval, or correction state changes.
Manual-journal mutation requests also carry period-lock posture so save, submit, evidence
attachment, and lifecycle mutations can be rejected once close management locks the accounting
period; validation requests stay non-posting and return `manual-je.period-locked` as a critical
issue. Shared manual-journal validation also treats GUID-backed `PeriodId` values as ledger period
references when a ledger store is registered, blocking approval and lifecycle promotion if the
period is missing, closed, or scoped to a different `LedgerBookId`.
Evidence subjects can carry optional `LedgerBookId` scope so shared accounting evidence packets can
resolve the same ledger book as the initiating accounting surface instead of falling back to
fund-wide activity.
`LedgerDimensionSetDto` is the canonical dimensional accounting envelope for rules, generated
postings, manual JE headers/lines, mapping profiles, close checks, and reporting/export filters. It
now supports neutral operational-finance scope across organization, entity, portfolio, book,
account, customer, vendor, project, counterparty, instrument, cost center, and external GL
dimensions; fund, investor, and capital-account fields remain first-class specializations for
fund/private-capital workflows. Manual journal normalization trims and retains header dimensions,
merges deterministic external GL dimension keys, and propagates fund/entity scope to line
dimensions while allowing line-specific organization, entity, portfolio, account, instrument,
tax-lot, cost-center, and external GL overrides.
`PositionId` is an optional dimension beside `InstrumentId`; it scopes lineage to a book position
without treating the position or a projected balance as an accounting fact. Candidate journals stay
non-posting review artifacts, and Asset Operations economic-state, projection-event, and balance
snapshot DTOs stay rebuildable read models. `JournalEntry` with child ledger entries remains the
authoritative posted accounting aggregate.
Generated posting candidates also carry those line dimensions into the governed draft request shape,
where retained ledger entries receive first-class line dimensions while compatibility metadata tags
remain available for downstream report and external-GL mapping recovery. This keeps dimensional
scope available without exposing a direct posting path.
Ledger period and cross-period trial-balance report lines carry that same dimension envelope so
closed-period accounting reports can distinguish account balances by retained fund/entity,
strategy, capital-account, instrument, cost-center, counterparty, and external GL context instead
of collapsing all activity to the account alone.
`LedgerJournalEntryDto` and `LedgerJournalEntryLineDto` expose raw period journal entries through
the same ledger-book and line-dimension contract so browser/WPF drill-through views can inspect the
underlying immutable postings without falling back to account-only report totals. The same payload
shape is used for aggregate-level journal drill-through, allowing clients to scope an operational
aggregate back to retained ledger-book postings and dimensional lines.
`OperationalFinanceScopeDto`, `OperationalEventCommandContextDto`,
`OperationalFinanceTraceNodeDto`, and `OperationalFinanceRecordTraceDto` provide the read-only
trace contract for the customer-neutral proof path from operational event through evidence,
posting candidate, journal lifecycle, ledger impact, report line, package, and audit event without
introducing a new posting command or bypassing manual journal lifecycle controls.
`AccountingReportPackageRequestDto` accepts an optional `LedgerDimensionSetDto` so report package
assembly can be scoped by fund, entity, sleeve, strategy, investor, capital account, instrument,
tax lot, cost center, counterparty, book, project, and external GL dimensions before certification.
It also carries optional tenant and company identifiers so retained package history, certification,
and export retrieval can be isolated by authenticated enterprise scope.
`AccountingReportPackageBundleDto` carries close-plan validation and optional retained close workflow
lineage into financial statement, investor capital, realized gain/loss, NAV, line-level provenance,
export-artifact manifest, certification, and restatement outputs. Financial statement, investor
capital, realized gain/loss, NAV, and provenance artifacts carry the retained ledger-book and
`LedgerDimensionSetDto` scope so report consumers can remain book- and dimension-native without
reconstructing package context from parent rows or retained-history routes. The retained bundle
also preserves tenant and company scope so browser/WPF history routes do not blend packages across
companies that share a fund, period, or ledger-book naming convention. The bundle also carries
service-owned close readiness rows for checklist/sign-off posture, period lock, late-adjustment
review, report evidence, export certification, and restatement workflow state so browser, WPF, and
API consumers do not rebuild certification safeguards locally. Package
certification remains `Draft` when close checklist dependencies are incomplete, approved sign-offs
are missing, or material late adjustments are not approved, and close-backed certification can
refresh the current close plan before moving a retained package to `Certified`.
`CertifyAccountingReportPackageRequestDto`
is the shared evidence-backed command payload for moving a retained ready-for-review package to
`Certified`; consumers supply the package id, reviewer notes, actor context, and evidence links that
carry approval, certification, sign-off, or review evidence and identify the retained package,
certification id, ledger book, package period, and explicit dimension scope when the package is
dimension-scoped on the same evidence artifact,
while Financial Operations owns the validation and state transition. Export artifact rows expose
artifact kind, format, route, content hash, source statement id, retained ledger-book scope,
`LedgerDimensionSetDto` scope, retained evidence, and certification state so browser and WPF
clients do not infer report output readiness or dimensional context from package ids or route
strings.
Guarded external GL export packages require certified account and dimension mapping coverage before
they can reach `ReadyForReview`: account mappings must be present, every dimension mapping must be
certified, both Meridian and external GL dimension sides must carry fund/entity scope, and generated
export lines must come from mapped Meridian-owned ledger totals rather than external-only evidence.
Reconciliation summaries carry `LedgerBookId`, and guarded export package requests must name the
target Meridian ledger book and use reconciliation evidence from the same book before review or
certification can proceed. Retained export package and manifest DTOs also carry a reconciliation
snapshot hash so certification can detect content drift in rows, totals, or evidence even when the
provider-facing reconciliation id is unchanged; the snapshot includes the retained import content
hash so chart, journal, trial-balance, or evidence-reference changes remain part of drift review.
Certified mapping profiles must retain mapping approval, certification, sign-off, or review evidence
that identifies the mapping profile or provider/fund scope on the same evidence artifact, and the
certifying upsert must carry a human-operator action origin; split support and approval links leave
the profile in `Draft`.
The retained export-control evidence supplied at package creation must identify the export fund,
provider/fund scope, or exact export period before the package can move beyond Draft, and governed
export package retention also requires a human-operator action origin.
`CertifyAccountingSystemExportPackageRequestDto` carries the retained export package id, reviewer
notes, actor context, and evidence links for the service-owned transition to `Certified`; the
certification evidence artifact must itself identify the retained export package, certification id,
and exact export period, and the action origin must be a human operator. Export package request,
certification, package, and manifest DTOs also carry optional tenant and company scope so guarded
external-GL artifacts can be retained, certified, and retrieved without blending companies that
share provider, fund, period, or ledger-book naming conventions. Live
posting remains disabled even when those checks pass and the export artifact is certified. The
certification transition also fails closed if the retained package's current mapping profile or
latest reconciliation now has critical validation blockers.
`AttachManualJournalEntryEvidenceRequest` and
`UiApiRoutes.LedgerManualJournalEntryEvidence` expose a governed manual-journal evidence mutation
for mutable drafts and submitted/approved entries. The request carries the current journal version,
one typed evidence attachment, optional evidence links, and origin metadata; the shared service
validates line-scoped attachments, audits `manual-je.attach-evidence`, and rejects posted,
reversed, rebooked, or close-locked entries.
Evidence Vault document DTOs retain extracted-field rows on the document snapshot itself, alongside
source record, reviewer state, confirmed fields, authority posture, and object links, so browser,
WPF, and manifest consumers can review the same field-level evidence before a document becomes
accounting-grade support.
`ManualJournalEntryWorkbenchDto` also carries an optional `PrivateCapitalActivityProjectionDto`
with server-owned fund-event rows, capital-account activity aggregates, ordered capital-account
subledger entries with running net activity, ledger-impact rows, report-output readiness candidates,
signed net activity, and projection validation issues so browser and WPF clients do not rebuild
private-capital ledger views from draft-local heuristics. Report-output rows also carry governed
report-pack identity, workflow state, publication manifest path/hash, signed-off publication
metadata, and report-line provenance counts when retained report-pack workflow records are linked
to the fund event. Posted report-output rows scope to the report-pack target capital account or
retained line provenance when either identifies one capital-account impact; unresolved multi-account
outputs remain `capital-account:unassigned` so clients do not display one investor's statement on
another investor's subledger. They also carry canonical report-output, fund-event record,
capital-account subledger, evidence-packet, and approval routes so report-package clients can drill
back into the same accounting record without reconstructing endpoint URLs. Report-output rows also
promote readiness label/reason and next action/route so clients can explain missing evidence,
pending approval, posting review, publication pending, missing governed packs, ready outputs, and
published outputs without parsing validation issue codes.
`PrivateCapitalFundEventLedgerRecordDto` groups each fund event with its
capital-account subledger movements, GL impacts, retained evidence links, approval state, and
report outputs so detail and drill-through clients can consume a single event-level accounting
record instead of stitching sibling arrays together. It also carries `PrivateCapitalEvidenceCategoryDto`
rows that classify source support, capital-account subledger support, ledger impact, approval state,
and report output readiness so clients can show operational evidence coverage without parsing child
arrays. The event-level record also promotes journal
entry id, gross and net capital activity, capital-account opening/ending net activity, memo,
payment and settlement references, canonical private-capital activity route, event evidence-packet
route, approval id/route when an approval exists, child-row counts, primary report-output
id/type/route, workflow state, publication manifest path, provenance counts, server-derived
readiness label/reason, and next-action route so operator tables and report-package
drill-throughs do not reopen nested arrays for basic record posture. The
`PrivateCapitalActivityRoutes` helper publishes the route-shaping API used by Financial Operations
and UI adapters; it is a route contract helper only and does not own readiness or accounting
semantics.
projection also includes `PrivateCapitalCapitalAccountSubledgerDto`, which groups a capital
account's fund-event records, running subledger entries, GL impacts, retained evidence, approval
queue count, posted/published counts, report outputs, and validation issues into one
capital-account-level accounting record. It carries the same classified evidence categories at the
capital-account level so report and audit surfaces can compare source, ledger, approval, and report
coverage for one LP subledger without rebuilding coverage state. The account-level record also
promotes readiness, readiness reason, next action, and next-action route from the child fund-event
ledger records and evidence lanes, so clients do not infer subledger posture from counts. It normalizes omitted fund-event ledger records and
capital-account subledgers to empty collections
so clients can treat that event-level model as present even when there are no private-capital
events yet.
The projection is additive across draft and posted sources: posted ledger-backed fund events win
over same-id drafts, and it exposes posted fund-event and published report-output counts so clients
can distinguish retained ledger truth from unposted authoring state. Fund-event and subledger rows
also carry `IsPosted`, while report-output rows carry `IsPublished`, so drill-through clients do
not have to infer source state from approval labels. `IsPublished` remains a report-workflow fact;
`IsReportReady` is only true when the same fund event is posting-ready across approval, retained
evidence, balanced ledger impact, capital-account impact, and report-specific publication or
line-provenance evidence. `IsPublished` remains visible even when report-specific evidence is
missing so clients can show the retained output without treating it as ready. Fund-event and
capital-account report-output evidence categories require at least one report output, every linked
report output to be report-ready, and at least one retained report evidence link before marking the
evidence lane complete. Posted
private-capital rows inherit the owning ledger book's base currency across event, ledger-impact,
capital-account subledger, and report-output records instead of falling back to a client-local
currency default.
`IManualJournalEntryWorkbenchService.ListFundProfileIdsAsync` exposes retained manual-journal and
ledger-book fund scopes for evidence discovery without introducing investor portal or cap-table
surfaces.
`IManualJournalEntryWorkbenchService.GetPrivateCapitalActivityAsync`
and `UiApiRoutes.LedgerPrivateCapitalActivity` expose the same projection as a first-class review
endpoint for reporting, audit, and future LP support package consumers, without introducing an
investor portal or cap-table surface. The activity endpoint accepts optional `fundEventId`, `capitalAccountId`,
and `investorId` filters, retains posted fund events through matching child subledger, GL-impact,
or report-output rows, and recomputes account totals and net activity from the retained subledger
rows so multi-account posted events still drill into the selected capital account.
Report outputs are matched against every report pack the fund retains, limited to the tenant and
company when the caller supplies them.
The fund-event command center and the evidence subjects for fund events, payment intents, and journal
entries pass the signed-in tenant and company to these reads.
`UiApiRoutes.LedgerPrivateCapitalFundEventRecord` exposes one shared event-level record by
`fundEventId`, and
`UiApiRoutes.LedgerPrivateCapitalCapitalAccountSubledger` exposes one capital-account subledger by
`capitalAccountId`, `investorId`, and `currency` when those fields are needed to identify one
subledger, so review and report drill-through surfaces can load the needed accounting record
without interpreting an empty aggregate or accidentally selecting the wrong investor record.
`UiApiRoutes.LedgerPrivateCapitalReportOutput` exposes one private-capital report-output row by
`reportOutputId`, `reportPackId`, or `fundEventId` with optional capital-account and investor
filters, keeping report-to-ledger navigation on the same shared contract as activity, event-record,
and capital-account subledger review.
`UiApiRoutes.LedgerPrivateCapitalCapitalAccountWorkbench` exposes the narrow v0.18 Capital Account
Workbench slice by fund, ledger-book, fund-event, capital-account, investor, or currency scope. The
payload keeps investor-level account evidence, allocation rules, statement/restatement lineage, and
audit drill-throughs on shared DTOs while naming broader cap-table, LP portal, live-payment, and
forecasting behavior as planned rather than live.

`LedgerAccountRunningBalanceDto` and `LedgerAccountRunningBalancePointDto` carry one account's
posting history inside a ledger period with a running balance in the account's normal-balance
sign, served from `UiApiRoutes.LedgerPeriodAccountRunningBalance`
(`/api/ledger/periods/{periodId}/accounts/running-balance`).

## Security Master governance controls (2026-11)

- **Asset-class behaviour.** `SecurityAssetClassBehavior.For(assetClass)` is the one answer to what a class is and does: derivative, tradeable, requires an underlying, produces cash flows, pays a contractual coupon, lot tracked, needs a contract multiplier. Each flag derives from the class declaration (which generates the F# registry), its catalog descriptor or its term schema. `InstrumentTypeDescriptorCatalog` keeps provider routing (provider security type, capabilities) and must not be asked these questions: a Treasury bill routes as a bond but pays no coupon. Required underlying and multiplier flags say what a record must carry, so a class with an optional reference (CFD, swap leg index) reports no required underlying.
- **Contract notices.** `SecurityAssetTermField.GivesNotice(role)` marks a schema date a holder must act before. `ISecurityContractNoticeService` lists those dates; `UiApiRoutes.SecurityMasterContractNotices` is its route.
- **Canonical-merge outcome.** `SecurityMasterPublishResultDto.CanonicalMerge` (`SecurityMasterCanonicalMergeOutcomeDto`) reports `Merged`, `AlreadyCanonical`, `OverlayOnly` or `NotApplicable`. It is null when no handler reports.
- **Historical identifier window proposal.** `ProposeHistoricalIdentifierWindowRequest` (`Contracts/Workstation`) carries a proposed identifier window (`SecurityIdentifierKind`, value, optional provider, `ValidFrom`, optional `ValidTo`), its Evidence Vault reference and justification, the expected passport version and an optional fund profile. `Actor` is server-derived; clients send it empty. `UiApiRoutes.SecurityMasterWorkbenchHistoricalIdentifierWindow` is its workbench route.
- **Identifier change proposal.** `ProposeSecurityIdentifierChangeRequest` (`Contracts/Workstation`) carries a governed identifier rename (`SecurityIdentifierKind`, old and new value, optional provider, `EffectiveAt`), its Evidence Vault reference or `CorporateActionId`, the justification, the expected passport version and an optional fund profile. `UiApiRoutes.SecurityMasterWorkbenchIdentifierChange` is its workbench route. `PositionRecord.SecurityId` (omitted when null) lets valuation key a snapshot position by Security Master identity across a rename.
- **Security creation proposal.** `ProposeSecurityCreationRequest` (`Contracts/Workstation`) carries the `CreateSecurityRequest` a governed creation draft will apply, its justification, optional Evidence Vault reference and fund profile; `Actor` is server-derived. `UiApiRoutes.SecurityMasterWorkbenchCreate` is its route (review Priority 3).
- **Profile drafter.** `SecurityAssetProfileDefinitionDto.DraftedBy` records who last drafted a profile version and is kept through approval, so maker-checker no longer reads the author from `ApprovedBy`. It is null on versions drafted before the field existed.
- **System-ingest amender.** `ISecurityMasterAmender` is the system-ingest write path (provider backfill, EDGAR ingest, ticker changes). The governed-amendment setting does not block it, and its implementation refuses operator source systems.
- **Stored classification labels.** `ClassificationLabelReader.Normalize` decodes labels retained before the F# name helpers (`Some(PreferredEquity)`, `OtherFamily "x"`, `Some(OtherSubType "x")`, `None`) at read, match and grouping seams. It removes at most one `Some(…)`, and only around a known case name (`KnownCaseNames`), a union payload or a quoted literal. A payload is returned verbatim, so `OtherSubType "Some(Nested)"` reads as `Some(Nested)`, and every current canonical label is returned unchanged. Stored events and projections are never rewritten. `IsAmbiguousFreeText` reports new free text the reader would change; the Security Master write path uses it to refuse such `OtherSecurity` subtypes and categories.
- **Descriptor labels.** `InstrumentTypeDescriptorCatalog.DomainLabelExceptions` lists the descriptor `OtherFamily`/`OtherSubType` placeholders that are not F# domain labels, and `ApproximateDomainLabelMappings` records Warrant/FX spot/Deposit approximations. A coverage test fails when a descriptor label is neither a domain label nor listed. Descriptor values are unchanged.

See the [Security Master extensibility review](../../docs/architecture/security-master-extensibility-review.md) (D5–D8) for status and open decisions.

`Workstation/OperationsWorkflowPurposeDto.cs` scopes an operations-continuity workflow: `Close`
(the default, omitted on write) or `SecurityMasterRevision`. `OperationsContinuityWorkflowDto` adds
optional `Purpose`, `SubjectRevisionId`, `SubjectMaker`, `SubjectEvidenceId`,
`SubjectEvidenceSha256` and `SubjectReviewState`; each is omitted when unset, so existing close
workflow payloads serialize unchanged. The authority rules live in
[Meridian.FinancialOperations](../Meridian.FinancialOperations/README.md).

`SecurityAssetClassDeclarations` is the one authored row per class from which the
`SecurityAssetClassNames` constants and the F# `SecurityKind`, `AssetClassRegistry` and flat-writer
regions are generated (W11-PACK-002); see the
[class-plumbing codegen plan](../../docs/engineering/plans/security-master-class-plumbing-codegen.md).

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Bounded CertificateOfDeposit accrual policy (2026-11-25)

`SecurityRecurringAccrualPolicies` selects tested recurring accrual profiles; the descriptor's
`SupportsRecurringFixedIncomeAccrual` is now a wrapper over `RecurringAccrualPolicy`. CD version 6
adds explicit issue date, principal and cadence for `fixed-bullet-actual365-v1`; the profile requires
Actual/365, AtMaturity, fixed scalar rate/unit and par face lots with NoAmortization.
`SecurityVersionedScalarTerms` and the versioned scalar amendment rules prevent older-stamp residue
activating during unrelated edits, and the schedule factory reads only anchors declared at the
record's terms version. Bond/StructuredCredit v5 evidence stays stable. CDs below the declaration
stamp keep v5 analytical capture/replay; explicit v6 profile declarations must pass the strict terms
contract and cannot fall back to normalized legacy economics. The policy adds no posting authority.
See [recurring journals](../../docs/domain/recurring-journal.md#declared-certificateofdeposit-accrual-profile).

## Bounded vanilla interest-rate swap profile (2026-11-25)

`SecurityVanillaSwapProfile` (`vanilla-irs-v1`) adapts exactly two same-currency opposite
fixed/floating legs to the shared contractual cash-flow engine with explicit per-leg rate units,
conventions and dated rate authority; Swap leg `scheduleConventions` are writable only through that
bounded validation. Optional `calculationProfile` on `ContractualCashFlowRequest` preserves old
omitted request bytes and adds no posting authority. Cross-currency exchange, notional schedules,
optionality and undated index rates remain refused. See
[contractual projections](../../docs/domain/contractual-cash-flow-projection.md).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-CONTRACTS -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W10-STRESS-001` | Bounded portfolio rate and credit stress with comparable retained evidence |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W3-CONT-001` | Research to paper continuity |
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
| `W10-RECON-004` | Operator-taught match rules with promotion gate |
| `W10-PERF-001` | Portfolio and investor return measurement |
| `W10-CONSOL-001` | Intercompany elimination on consolidated ledger views |
| `W12-ICAGREE-001` | Intercompany accounting profiles and legacy attribution |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
| `W12-ICPAIR-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
| `W12-ICINCOME-001` | Policy-governed intercompany revenue and expense elimination |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-CONTRACTS -->
| TODO | Title | Status | Priority |
| --- | --- | --- | --- |
| `TODO-SRC-CONTRACTS-001` | Complete W5 accounting record evidence-chain contract coverage | done | high |
<!-- source-todos:end -->

## API and contract notes

Plaid Item sync exposes additive `balanceOutcomes` records with a Meridian account ID and admission
status. The aggregate balance count remains the number of snapshots actually saved. The receipt
contains no provider balance amount or external account identifier. [Plaid operations](../../docs/operators/plaid-provider-operations.md)

`Api/TimeSeriesAlignmentContracts.cs` carries the shared request, aligned rows, coverage,
price-basis evidence and content hash used by the host and the desktop workstation.


Canonical symbol registries retain their stable read/write interfaces. Implementations that can
apply a startup seed batch atomically opt into `ICanonicalSymbolRegistryMigrationWriter`; callers
must require that additive capability rather than widening the general registry contract or
falling back to per-definition writes. Security Master seeding similarly requires the additive
`ICanonicalSymbolRegistrySecurityMasterWriter` capability. It supplies an explicit security-ID scope
and the current active definitions, replacing only that source's aliases and non-override provider
mappings while preserving independent authority.

`WorkstationWorkspaceCatalog` classifies browser workspaces by product maturity only:
`Preview`, `Setup`, or `Available`. Execution environment (`Demo`, `Paper`, or `Live`) and runtime
operator state (`Ready`, `Review`, or `Blocked`) come from session, provenance, and readiness
evidence; they must not be encoded in static workspace metadata.

The instrument-to-journal semantic alignment is additive and requires no initial schema migration.
It does not replace Security Master identity, create an Instrument Master above Security Master,
migrate direct-lending/portfolio/fund-account stores, or expose a route that accepts authoritative
`JournalEntry` or ledger-line rows. The ownership direction remains Reference Data/Security Master
to Instruments/Asset Operations to Financial Operations to Ledger/Storage, with shared read models
consumed by the active browser and WPF workstations.

`IPartnerFileParser.ParseAsync` accepts an optional partner schema id so ETL orchestrators can route CSV and Excel workbook rows through the persisted mapping schema while retaining checkpoint-aware streaming envelopes.
`ExecutionPositionActionRequest` carries an optional `FundAccountId` so browser and WPF close/upsize
position actions can keep account-scoped live-readiness evidence aligned with the selected
operating fund account before the execution layer routes a broker order.
`TradingExecutionReconciliationReadinessDto`, `TradingExecutionReconciliationBreakDto`, and
`TradingLiveOperationRequirementDto` extend the trading operator readiness contract with broker
open-order reconciliation posture and explicit live-operation checklist evidence for the bounded
W7 live-readiness gate.

### Security Master asset-class registry

`SecurityAssetClassRegistry` composes, per asset class, the catalog entry (lot unit, cash-flow
behaviour, projection kind, preferred identifiers, terms version, multiplier key; every class now has
a projection, and CustomAsset's kind is `Specialized` for its profile-keyed table), the term
schema, validators and editor hints. `SecurityAssetClassRegistryCoverageTests` fails when an F#
`SecurityKind` case has no definition. The registry backs `/api/security-master/asset-classes`.
The OTC derivative classes `FxForward` (deliverable forward: pair, notional, forward rate, trade
and value dates, settlement method), `NonDeliverableForward` (adds the settlement currency, the
fixing date and an operational fixing source) and `CreditDefaultSwap` (reference entity and
obligation, `protectionSide` Buy/Sell, notional, `fixedCouponBps`, effective and maturity dates,
payment-frequency and day-count conventions, seniority, restructuring clause, upfront points,
recovery assumption, index name) are declarative classes in the `derivatives-fx` pack with
registry-written projections from the day they were modeled; `Forward` left the pack's planned
vocabulary. `Swaption` (payer/receiver, exercise style, strike rate, expiry, underlying swap dates,
notional, fixed-leg conventions, settlement method) and `CapFloor` (Cap, Floor or Collar on a
reference index with cap and floor strikes, notional, dates, reset and day-count conventions,
premium) join the same pack; `StructuredNote` (issuer, reference asset, maturity, denomination,
principal protection, participation, return cap, coupon, barrier) is a face-value class in the
`fixed-income` pack, classified as issuer debt rather than a derivative.
`SecurityTermConventions` types day count, settlement method, option right and payment frequency
(`SecurityPaymentFrequency`, the one cadence vocabulary; the direct-lending `PaymentFrequency`
enum maps onto it through `ToSecurityPaymentFrequency`) as canonical conventions: stored text
stays verbatim, writes must name a recognized spelling, and the reference DTOs (future
`SettlementMethod`, deposit and CD `DayCountConvention`, option `Right`, bond `PaymentCadence`
and `DayCount`, swap-leg `PaymentCadence` and `DayCountConvention`) expose the typed value
beside the raw text. Schedule-driving coupon cadences (bond `paymentFrequency`, swap-leg
`paymentFrequency`) carry the narrower `CouponFrequency` convention: only cadences the cash-flow
engines step in whole months, or `AtMaturity`, are accepted on write. Both schedulers read the
cadence through `SecurityTermConventions.LegacyCouponPaymentsPerYear`, which takes
`CouponPaymentsPerYear`'s answer for every spelling it recognizes and keeps the pre-convention
reading (one payment a year, or a count clamped to 1 through 12) for anything else.
The `BusinessDayConvention`, `RollConvention` and `StubPolicy` conventions parse the
`scheduleConventions` block's spellings onto the schedule kernel's `BusinessDayConvention`,
`ScheduleRoll` and `ScheduleStubPolicy` (`TryParseBusinessDayConvention`, `TryParseRollConvention`,
`TryParseStubPolicy`). Conventions declared on the elements of an array the class writes (the swap
legs today) are enforced on write like top-level ones, but never inside a versioned container of a
profile envelope. Call and put entries declare `exerciseFrequency` with the `CouponFrequency`
convention, which is enforced once the arrays are writable. Until a contract step raises the class's
write version to a term's version, a flat payload that populates that term (the readable-only block,
`callSchedule` or `putSchedule`) is refused on write altogether. Swap legs may carry optional `notionalSchedule` (`{effectiveDate, notional}` steps) and
`resetSchedule` (`{resetDate, fixingRate}`) arrays; `StructuredCashFlowLeg.NotionalOn` and `FixingOn`
let the leg scheduler accrue on the scheduled notional (paying step-downs as principal when the leg
exchanges principal) and use a recorded fixing for a period that has already reset. `LotQuantity`/`IUnitizedLot` give execution, backtesting, ledger and face-value lots
one shape: decimal quantity, `SecurityLotUnitKind` and multiplier. How a raw quote scales into
money is a declared catalog fact (remediation slice 8): `SecurityAssetClassDescriptor.QuoteConvention`
(`PercentOfPar` for face-value paper, `PerUnit` otherwise, defaulting from the lot unit), read by
`LotQuantity.ValueAtPrice(price, convention)` and `LotQuantity.QuoteConventionFor(assetClass)`.
Deposit and Repo declare `Balance` (decided 2026-11-25): they are valued at their outstanding
balance, a quote does not scale the value, and accrued interest stays on the accrual path. The
unit-kind overload keeps the legacy rule, and `SecurityQuoteConventionCoverageTests` pins the two
routes to agree for every other catalogued class. `Iso4217Currencies` lists the ISO 4217 codes
(plus the CNH and GBX market codes) that Security Master validation recognises; its ISO codes must
match the current transaction codes of `Meridian.Core.ReferenceData.CurrencyCodeCatalog`, which
`CurrencyCodeCatalogAgreementTests` enforces. Contractual
cash-flow prepayment survival is computed in decimal (`survival-cpr-smm-psa-v2`); runs recorded
under `-v1` replay with the original double arithmetic, and runs with no survival-rate assumption
keep recording v1 so their evidence hashes are unchanged. `CommitmentLot` (commitment,
funded and unfunded amounts, recallable distributions, `Draw`) and `FundUnitLot` (units at an
acquisition NAV) are the `Commitment` and `Units` cases the registry assigns to private fund
interests, guarantees and funds. `SecurityIdentifierKind` adds
`LoanX` (`LX` plus six digits), `Clip` (nine alphanumerics) and `ListingId`
(`TICKER:MIC`, validated through `Meridian.Contracts.Domain.ListingId`). `Mic` is the
format-validated ISO 10383 market code (four letters or digits); `MicReference` bundles the
markets Meridian's providers and seed data use and maps unambiguous exchange names (`NYSE`,
`Nasdaq`, `AMEX`, ...) to a MIC, leaving routing labels such as `SMART` unresolved; its `Codes` and
`ExchangeNames` tables also drive the `securities.listing_mic` backfill.

### Security Master regulatory derivatives identifiers

`SecurityIdentifierKind` carries four regulatory derivatives-reporting kinds. All four normalize by
trimming, upper-casing and stripping everything outside ASCII `A-Z0-9`
(`SecurityIdentifierNormalizer.NormalizeValue`), and `TryValidateFormat` checks:

| Kind | Standard | Format rule | Scope |
|---|---|---|---|
| `Uti` | ISO 23897 | 21-52 characters; the first 20 are a valid ISO 17442 LEI (MOD 97-10) | one trade |
| `Upi` | ISO 4914 (ANNA DSB) | 12 characters: `QZ`, nine digits or consonants (no vowels, no `Y`), ISO 7064 MOD 31,30 check character | one OTC derivative product |
| `MarkitRedEntity` | Markit RED6 | 6 alphanumeric characters | one CDS reference entity |
| `MarkitRedPair` | Markit RED9 | 9 alphanumeric characters (entity code + 3-character obligation suffix) | one entity/obligation pair |

The UPI check character is verified against the published ANNA DSB example `QZRBG6ZTKS42`, not
against the ISO 4914 Annex C text itself. RED publishes no check digit, so RED validation is
structural.

`SecurityIdentifierNormalizer.IsSharedReferenceKind` marks `Upi`, `MarkitRedEntity` and
`MarkitRedPair`: many contracts legitimately share them, so they are excluded from
identifier-ambiguity pairing (`IsExcludedFromAmbiguityPairing`). They cannot be a primary identifier,
because the normalized primary-identifier unique index would reject the second contract: create and
amend commands refuse them in the F# command validation (`primary_identifier_shared_reference`), and
`SecurityValidationService` reports `SM_SHARED_IDENTIFIER_NOT_PRIMARY` for records already stored. A `Uti` names one trade and is a
canonical duplicate kind.

`SecurityAssetClassCatalog.MayCarryIdentifierKind` restricts which asset classes may carry them.
`Uti` and `Upi` are allowed on `Swap`, `CreditDefaultSwap`, `Swaption`, `CapFloor`, `FxForward`,
`NonDeliverableForward` and `Cfd`. The RED kinds are allowed on `CreditDefaultSwap` only. Every other
kind is unrestricted. A mismatch is the warning `SM_REGULATORY_IDENTIFIER_ASSET_CLASS_MISMATCH`.
Repo (SFTR UTIs), listed options and futures, and RED on credit-index swaptions are not admitted
yet.

The F# `SecurityIdentifier.normalizeIdentifierValue` and `kindName` delegate to this normalizer
through the exhaustive `toContractKind` mapping. Migration 016's SQL backfill predates `LoanX`,
`Clip` and these four kinds; `SecurityIdentifierMigration016ParityTests` pins its kind lists to the
C# rules.

### OTC contract model: exposure, collateral and margin calls

`OtcContracts.cs` models master agreements, collateral agreements (CSAs), netting sets and bilateral
contracts behind `IOtcContractStore`, with `OtcContractRules` as the pure write rules.
`OtcExposure.cs` adds the valuation seam `IOtcContractValuationSource` (one contract, one date, one
currency, a signed mark from the fund's side or named blockers), the append-only
`OtcExposureSnapshotDto` and `OtcExposureRules`: which contracts enter, close-out versus gross
netting by master form, the two-sided credit support amount with the agreement's independent
amount read as the fund's, holdings adjusted by the agreement's current eligible-line haircut, the
minimum-transfer test before rounding, the fail-closed blockers (among them an agreement shared
with another netting set, a positive balance valued after the as-of date and a balance no longer
eligible), null credit support sides when there is no agreement, the refusal of an as-of date
after the current UTC date (`RequireNotFutureDated`), what the computation read
(`OtcExposureSnapshotInputsDto`: the netting set, each of its contracts, each balance under the
agreement and the netting sets that reference it, each at a version, plus the securities valued
and the knowledge time of their market data) and a reproducible payload digest.
`OtcCollateral.cs` adds `OtcCollateralBalanceDto` (haircut copied from the agreement's
eligible line when written, valued amount computed, valuation date required), `OtcMarginCallDto`
(amount copied from a snapshot movement of a date that has come, refused by
`OtcMarginCallRules.RequireUnchangedInputs` once any recorded input has changed, once market data
for a valued security is recorded after `MarketDataKnownAt` (`OtcMarketDataRecordDto`), or when the
snapshot replays an earlier knowledge time) and the lifecycle in `OtcMarginCallRules` behind
`IOtcCollateralStore`, which also lists the netting sets that reference an agreement;
`IOtcExposureService` computes and records snapshots. The domain page is
[Credit Support](../../docs/domain/credit-support.md).

### Security Master income, curves, factors and corporate-action terms

`SecurityIncomeCashFlowProjector` builds the declared income schedule (dividends, special
dividends, fund distributions with a typed `distributionComponent`, returns of capital) from
effective corporate actions and lists unschedulable distributions as gaps.
`SecurityForwardCurve` and `ISecurityForwardCurveProvider` supply per-index forward fixings for
floating legs; `SecurityForwardCurve.Describe` writes the `forwardCurve:{index}@{yyyy-MM-dd}`
provenance in the invariant culture and `TryReadAsOf` reads the as-of back. `SecurityCurves.cs`
holds the stored-curve model behind that seam: a write-once
`SecurityCurveDefinitionDto` (key, kind, currency, index, tenor, day count, interpolation, source),
append-only `SecurityCurveVersionDto`s (economic as-of, knowledge time, actor, dated points and a
canonical content hash), the `ISecurityCurveStore` contract (including `GetVersionByIdAsync` for a
pinned version), and `SecurityCurveRules`, the pure
rules and arithmetic every store and model shares (normalization, `ContentSha256`, `ValueAt`,
`DiscountFactorAt`, and `ToForwardCurve`, which adapts a Forward version to `SecurityForwardCurve`
with the key, version and hash prefix in its source). `ValueAt` finds the same interpolation
neighbours in one scan of stable array/list inputs, without sorting or allocating per payment.
It preserves decimal operation order and raw duplicate-date behavior; it does not cache or mutate
curve versions. See the [valuation measurements and regression evidence](../../docs/engineering/runtime-curve-performance-2026-12-25.md).
`SecurityValuation.cs` is the valuation seam:
`SecurityValuationRequest` (security, economic as-of, knowledge cutoff, account, quantity, pinned
curves, model override), `SecurityValuationResult` (price with unit, present value, market value,
observed as-of as the oldest market input, observability, inputs, diagnostics, blockers; blocked
results carry no number),
`ISecurityValuationModel` and `ISecurityValuationService`. `SecurityAssetClassDescriptor.DefaultValuationModel`
names the model a class is valued with when a request names none (`DiscountedCashFlow` for Bond and
Swap, `QuotedPrice` otherwise). `SecurityFactorHistoryProjector` merges the declared factor schedule, paydown
factors and the dated scalar factor into one dated history with same-day conflicts.
`StructuredCashFlowTermsFactorObservations.Apply` overlays recorded factor observations on a terms factor
schedule (an observation wins its date), and `SecurityCashFlowCalculationReceipt.FactorObservations` retains
the observations a calculation applied; it is omitted when none applied.
`SecurityFactorDriftAnalyzer.Analyze` (review Priority 5, B1) keeps the conflicts that involve the declared
schedule, giving per date the schedule, paydown, current and observed factors and the largest gap;
`SecurityFactorDriftReport` collects them across StructuredCredit records to size the drift before an
observation store becomes the factor's authority.
`CorporateActionTerms.From` reads a `CorporateActionDto` into its event family's typed terms
(cash distribution, split, exchange, redemption, principal paydown and others); a coverage test
holds every catalog event type to a family. `SecurityTermBlocks` lists each class's writable nested
blocks from the registry; `BuildPatch` refuses a block the class only reads with the
not-yet-writable reason (`TryDescribeReadableOnlyBlock`). `SecurityAssetTermRole` marks operational fields (pricing sources) apart from
economics. `SecurityAssetTermFormModel` holds the schema-driven editor rules. The unused
`BondAccountingElectionsDto` and `BondYieldAdjustmentMethod` are retired; accounting elections live
on the lot.

### Intercompany journal drafts, counterpart picking and confirmation close policy

`IntercompanyCounterpartCandidateDto` lists posted journals that a counterpart link would accept.
`IntercompanyConfirmationClosePolicyDtos` define the reviewed per-book confirmation close policy (ADR-032): its
versions, propose and decide requests, `IIntercompanyConfirmationClosePolicyStore` and JSON context.
`IIntercompanyConfirmationCloseGate` and `IntercompanyConfirmationCloseGateResultDto` let close readiness take an
opt-in confirmation contributor; with no active policy the gate returns null and the decision is unchanged.
`FundOperationsNavigationContext` gains an optional, additive `JournalEntryId` for journal deep links.

## Security Master review queues and provider-integration actor flags (2026-11-25)

- `Workstation/SecurityMasterReviewQueueDtos.cs`: `SecurityMasterHeldAmendmentDto`,
  `SecurityMasterExceptionCaseDto`, `SecurityMasterExceptionCaseQueueItemDto` (the row plus
  `SlaBreached` and `AgeHours`), `SecurityMasterExceptionSyncResultDto`,
  `AssignSecurityMasterExceptionCaseRequest` and the held-amendment and exception-case status
  constants. The browser and WPF share these shapes.
- `SecurityMasterPendingRevisionDto` gains `ConflictId` and `ConflictCandidateSource`, set when a
  revision was staged by adopting a conflict candidate.
- `Integrations/ProviderIntegrationActorFlags.cs`: `ProviderIntegrationActorFlagDto` (its `FlagId`
  is derived from the record path, field path and recorded value), the scan request and result DTOs,
  `IProviderIntegrationActorFlagStore`, and `ProviderIntegrationActorLabelClassifier`, which names the
  actor and timestamp fields and classifies session desk labels, strategy desk labels, Settings
  placeholders and blank actors.

## Security Master and entity master contracts (2026-11-25)

Added by the Security Master review backlog (PR #3736):

- `ISecurityResolver.ResolveCanonicalAsync` (a default interface method), `SecurityResolutionStatus`,
  `SecurityCanonicalResolution` and `SecurityIdentityClaim`. `ISecurityMasterStore` gains a default
  `FindIdentityClaimsAsync`.
- `SecurityIdentityClaimWindow` lists the recorded periods of one identifier, and `SecurityIdentityClaims` is
  the one rule for reading them: a retired security's claim ends when the security did, unless no other
  security is recorded with the identifier past that end, and merged duplicates count once, as the survivor. The store's dated,
  period and date-free lookups all use it. `ISecurityResolver.FindClaimWindowsAsync` and
  `ISecurityIdentityQueryService.FindClaimWindowsAsync` (default interface methods) return the windows.
- `ISecurityCorporateActionsQueryService.FindMergedSecurityIdsAsync` (a default interface method) lists the other
  ids of a merged security. `GetCorporateActionsIncludingMergedAsync` reads the actions stored under all of them
  as one security's and refuses when they disagree. Replays use it, because a merge moves no stored history.
- `SecurityEconomicDispositions` (`SecurityMaster/SecurityEconomicDisposition.cs`) declares, for each
  consumer and coupon structure, whether the economics are supported, not applicable or blocked, with
  a typed issue code. `SM_COUPON_STRUCTURE_UNSUPPORTED` is the code for unlisted structures.
- `ResolveConflictRequest` carries the policy decision (`PolicyWinnerSource`, `PolicyRule`,
  `IsPolicyDeviation`, `IsDismissal`). The conflict-resolution DTO returns a `PendingRevisionId` when
  "Use B" stages a draft.
- `SecurityMasterEventPayloads.ValidFromMetadataKey` (`validFrom`) for valid-time terms.
- `SecurityFactorSource.Observation` for factor observations.
- `EntityMaster/EntityMasterDtos.cs`: legal entities with optional unique LEI and CIK, valid-dated
  parent and issuer links, `IEntityMasterStore` and `EntityMasterRules`
  ([ADR-033](../../docs/adr/033-entity-master-bounded-context.md)).

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~SecurityMasterContractOwnershipTests|FullyQualifiedName~SecurityMasterContractAdapterTests|FullyQualifiedName~StorageFeatureRegistrationTests" --logger "console;verbosity=normal"
dotnet build src/Meridian.Contracts/Meridian.Contracts.csproj /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ProviderCatalogCompositionTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~LeaseManagerTests|FullyQualifiedName~ClusterCoordinatorServiceTests|FullyQualifiedName~SplitBrainDetectorTests|FullyQualifiedName~SubscriptionOrchestratorCoordinationTests|FullyQualifiedName~IngestionJobServiceCoordinationTests|FullyQualifiedName~DiagnosticsEndpointsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
```

## Change rules

Prefer additive DTO changes when possible. Update shared compatibility tests and generated docs when
contract shape, blocker vocabulary, or route-visible payloads change.

## Related docs

- [Contract compatibility matrix](../../docs/reference/contract-compatibility-matrix.md)
- `docs/architecture/module-map.md`
- `docs/source/generated/source-module-index.md`

### Security Master economics and pricing evidence

Calculated cash-flow projections retain `BlockedReason` and `IsNormalizedPer100`: missing coupon
terms and unresolved floating fixings never mean zero, and normalized analytical schedules cannot
drive ledger postings without retained principal/notional. A schedule generated from declared
schedule conventions also carries `ScheduleEvidence` (`StructuredCashFlowScheduleEvidence`: the
kernel and declared-mapping versions, each calendar's id, content hash and purpose, and per-calendar
coverage gaps), an optional nonpositional init property omitted from JSON when null. Its legacy
twelve-argument constructor and twelve-output deconstruction remain available to compiled providers;
an undeclared projection keeps its wire shape. A projection that carries the evidence is not postable
yet. Discount rates on Treasury
bills and commercial paper are not coupon payments. Classes with no implemented calculated schedule
require provider evidence. Asset-pack template bindings use exact mappings with declared Fee,
Amortization, and MarginSettlement lifecycle coverage.

Security Master prices declare CurrencyPerUnit or PercentOfPar. Legacy Unspecified observations
remain readable but cannot support a golden copy. Selections retain economic, hierarchy and
knowledge timestamps and an immutable `SelectionReceiptId` with the exact hierarchy and quote
snapshot. `asOf` and `knownAt` filter eligible evidence but are not a PostgreSQL commit snapshot:
a pending transaction can become visible later with an earlier recorded timestamp. Reproduce an
exact evaluation using `receiptId` on the golden-copy endpoint, retaining the security/account
scope. Unknown or differently scoped receipts return no result and never silently recompute.
Mixed quote units have no percentage comparison.

StructuredCredit's free-text `factorSchedule` is the trustee or servicer report pointer and is
declared `Operational`: the paydown projector keeps it as evidence lineage, the economic bridge
carries it as `structuredProduct.factorScheduleReference`, and no cash-flow or accounting math reads
it. The dated `factorScheduleEntries` array is the schedule; a pointer with no entries raises the
`SM_STRUCTURED_CREDIT_FACTOR_ENTRIES_MISSING` warning.

`ISecurityMasterStructuredCreditReclassificationService` returns the ADR-022
`StructuredCreditReclassificationReportDto`: one candidate per active securitised `Bond` or
`CustomAsset` row with a `Ready` or `Blocked` disposition, the proposed `structuredCreditKind`, the
derived asset-specific terms and the blocker codes the operator must clear. The report never applies
a proposal.

`ISecurityMasterProfilePromotionService` returns `SecurityMasterProfilePromotionReportDto` for one
reclassifying profile: the target class, how many pinned records already carry it, and one candidate
per active pinned `CustomAsset` with a `Ready` or `Blocked` disposition and its blocker codes. It
throws `ArgumentException` for a profile no class declares in `ReclassifyingProfileIds`.

The former Application resolver/adjuster interfaces and adjustment result retain their fully qualified
names under `SecurityMaster/Compatibility/` in this assembly. Application forwards those type
identities so compiled clients continue to load. Their namespaces remain deprecated; new code uses
`Meridian.Contracts.SecurityMaster`. Legacy adjustment methods and constructor overloads preserve
existing binaries while the new canonical contracts remove the Application assembly dependency.

OTC contract servicing now has typed reset, compression, novation, credit-determination and auction
settlement payloads with required JSON members and versioned replay rules. These facts belong to an
individual bilateral contract, retain predecessor/successor and instrument-target evidence, and do
not authorize cash movements or ledger postings. See [OTC contract lifecycle](../../docs/domain/otc-contract-lifecycle.md).
Asset-pack admission uses per-class writable schemas, including registered nested item shapes;
legacy prose metadata is descriptive. Schedule write semantics share the frozen declared mapping
and the readable-ahead rollout guard. Bond/CD write through 3 and StructuredCredit through 4, while S2 document
floors keep undeclared scalar payloads at 1/1/2. Configured writers require the activated deployment
capability floor; this code change does not execute its activation SQL.


External GL posting contracts retain the exact fund, book and period, provider destination,
certified mapping, source checkpoint, journal and line identities, and exact decimal amounts.
`ExternalGlPostingPackage` combines that immutable payload with certification, approval and
receipt observations. Amounts and journal sequence values use JSON strings for exact review.

Run financing fields are nullable where the source can be unmeasured:
`StrategyRunExecutionSummary.TotalMarginInterest`, the comparison read model's
`TotalMarginInterest`, `PortfolioSummary.Financing`, `CashFinancingSummary.FinancingCost`,
`FundWorkspaceSummary.FinancingCost`, and the accounting cash-flow payloads' `Financing` and
`TotalFinancing` are `null` when financing coverage is unavailable, and a total is `null` when any
contributing run's financing is unavailable, so no consumer reads an unmeasured value as $0.

## Valid-time and issuer-concentration contracts (PR #3757)

Added by PR #3757 for the ADR-034 and ADR-033 consumers:

- `SecurityMaster/SecurityTermsValidTime.cs`: `ISecurityTermsValidTimeReader`,
  `SecurityTermsValidTimeSegment`, `SecurityValidTimeAssertion`, and the shared rule
  (`ReadValidFrom`, `Assign`, `EconomicallyEqual`).
- `SecurityMaster/SecurityClocks.cs`: `AppliedOn` and `KnownOn`, an experiment used only by the reads added
  with it: `ISecurityAppliedTermsReader` (`SecurityAppliedTerms.cs`, with the replay fallback
  `SecurityReplayTerms`) and `ISecurityUniverseReader` (`SecurityUniverse.cs`).
- `StructuredCashFlowProjectionDto.TermsPeriods` with `StructuredCashFlowTermsPeriod`: the valid-time
  periods a period-correct schedule used; null when the terms never changed in valid time.
- `SecurityMasterChangeHistoryItemDto` gains `ValidFromUtc`, `ValidToUtc` and
  `SupersededByStreamVersion` (omitted when null).
- `EntityMaster`: `IssuerConcentrationDto` and `IssuerConcentrationReport`.
- `EdgarIngestResult.IssuersLinked`.

`AssetPositionBondValuationDto` adds exact-string clean/accrued/dirty and posted carrying components to the existing position read, with completeness, calculation identity, quotation and raw input/accounting evidence. `IBondIncomePreparationEvidenceStore.ReadVerifiedAsync` reopens an exact scoped prepared artifact without manufacturing posting authority. See [bond position valuation](../../docs/operators/bond-position-valuation.md).

`EquityContractFeatureSet` composes preferred and convertible terms only at one canonical security
revision. `PreferredDistributionClaimProjector` splits gross declared ordinary preferred distributions
between explicit direct ownership and individually identified loan allocations. The projection
requires scoped conserved beneficial units and reviewed identity metadata; it does not read source
bytes, choose an effective declaration from event history, prove completeness, determine tax treatment
or post journals. It is a calculation contract for a future authorized evidence reader.
