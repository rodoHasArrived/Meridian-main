---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-INSTRUMENTS
path: src/Meridian.Instruments
status: active
owner_lane: Accounting and Ledger
last_reviewed: 2026-12-10
---

# src/Meridian.Instruments

A compiled `IInstrumentProjectionModule` calculates schedules from selected terms. See the [bond pilot](../../docs/architecture/modularity-domain.md) for the admission, evidence and posting boundaries.

`BondPortfolioRiskService` can opt into simultaneous parallel-rate and credit-spread shocks through
the existing `BondWorkflowService`. `BondPortfolioScenarioAnalysisBuilder` composes currency-specific
paired-population totals and rate/spread/interaction attribution, without introducing another pricing
engine. Incompatible scenario dependencies and unavailable quote calibration remain explicit.
Original four-scenario requests and saved results keep their existing shape. The browser consumes
the shared analysis through the existing retained account risk routes. See
[bond stress methodology](../../docs/operators/bond-workflows.md#compare-simultaneous-rate-and-spread-stress),
`BondPortfolioCombinedStressTests`, `BondPortfolioCombinedStressPricingTests` and `W10-STRESS-001`.

Account asset-liability analysis projects fixed-rate borrower arrangements through the shared
builder. Outbound principal, interest and fees feed the existing funding ladder and explicit
discounting workflow as projected liabilities. See [the methodology](../../docs/domain/financial-arrangement-builder.md#account-asset-liability-analysis).

`AssetLiabilityDedicationService` (`alm-dedication-v1`) turns an account funding shortfall into a
minimum-new-money purchase proposal from Security Master bond candidates. It reuses the accepted
holdings, the shared bond model's per-100 schedules and costs, and the governed
`CashFlowMatchingOptimizer` in `Meridian.Optimization`. Mandate limits are hard constraints, and
infeasibility is reported rather than relaxed. See
[dedicated funding](../../docs/operators/bond-workflows.md#find-dedicated-funding-for-a-liability-shortfall).

`AssetLiabilityScenarioMatchingService` (`alm-scenario-matching-v1`) selects a single whole-lot
portfolio and initial contribution for every supplied liability path. See
[scenario matching](../../docs/operators/scenario-matching.md) for the QLNet admission check,
HiGHS objectives and decimal coverage replay.

`AssetLiabilityFundingResilience` (`alm-funding-resilience-v1`) solves the breaking points of each complete
funding ladder: cash headroom, tolerated receipt delay, tolerated growth of projected payments and reliance
on each holding. Its levers match `AlmFundingStressDto`. See
[headroom and tolerances](../../docs/operators/bond-workflows.md#compare-assets-with-liabilities).

`LiabilityDuplicateDetector` (`alm-financing-check-v1`) compares a liability profile with recorded
obligations supplied by the host and reports likely or possible duplicates without changing either. See
[import and duplicate check](../../docs/operators/bond-workflows.md#import-liabilities-from-csv-and-check-for-duplicates).

`WholeUnitAllocationPreviewService` reads the asset table that the browser and desktop send, stamps the host's
evaluation time and runs `WholeUnitAllocator` in `Meridian.Optimization`. It keeps nothing and creates no order.
See [whole quantities for target weights](../../docs/operators/whole-unit-allocation.md).

`AssetLiabilityAlternativeService` (`alm-alternatives-v3`) applies hypothetical trades, new money and
assumed exercises to one retained asset-liability run and passes both populations through the same
`AssetLiabilityEngine`. It repeats declared funding stresses and refuses a base run that no longer reproduces. See
[portfolio alternatives](../../docs/operators/bond-workflows.md#test-portfolio-alternatives-before-deciding).

Options routing retains Polygon observation feed labels, source-time semantics and reported delay
counts in the existing `OptionsChainProvenance` receipt. Explicit unavailable/incomplete provider

Options routing retains provider observation feed labels, entitlement evidence, source-time
semantics and reported delay counts in `OptionsChainProvenance`. A configured Alpaca provider is
not labelled indicative before its actual observation is known. Explicit unavailable/incomplete
errors follow the existing fallback order, and only a successful winner reaches the collector.
`FetchChainSnapshotWithOutcomeAsync` distinguishes complete, returned-empty, unavailable and
incomplete outcomes without changing the compatibility nullable read. Empty fallback results do
not erase a prior failed acquisition, and cancellation never publishes a collection. Cached chains
only answer the same requested strike range. Neither receipt time nor a successful response upgrades
an unknown/delayed/indicative feed to live. Deterministic consumer cases are in
`OptionsObservationCollectionTests`.
Confirmed-empty acquisition invalidates the prior chain for the same requested range, while
unavailable, incomplete and cancelled reads retain it. A concurrent replacement remains cached;
the empty read can invalidate only the snapshot present when its acquisition began.
Only adapters declaring `DistinguishesEmptyFromUnavailable` establish a confirmed-empty outcome;
legacy null/empty answers retain unavailable provenance and preserve the previous collection.
The outcome-bearing expiration and strike reads retain the same distinction for operator discovery;
the original list-only methods preserve compatibility for existing consumers.

The opt-in `QlNetBondScheduleCheck` rebuilds supported fixed coupon and at-maturity zero-coupon
schedules. QLNet rolls raw boundaries using the declared calendars and advances positive lags
from adjusted accrual ends. Nominal discount times use coupon units plus Actual/365 Fixed for
late payments. The result compares dates, amounts, accrued interest, yield and price sensitivities
without changing Meridian figures. Missing coverage, unsupported conventions and legacy calendar
pricing return `NotComparable`. See [convention boundaries](../../docs/reference/third-party-components.md).

For floating `bond-analytics-v3` results the same check rebuilds each coupon with QLNet's floating and
capped/floored coupons. It converts the retained fixings, interpolates the retained forward curve, applies
spread, cap and floor, and compares every reset, payment and measure, including `SpreadDv01`. A missing
observed fixing is never projected, and an ambiguous curve unit returns `NotComparable`. Agreement does not
validate the shared fixings or curve. Cases are in `QlNetFloatingBondScheduleCheckTests`.

Bond analytics identifies contractual maturity and every exactly tied governing issuer-call or
maturity yield scenario; holder puts remain separate elections and do not determine yield to
worst. General option-screen validation preserves resolved contract identities, signed delta,
criteria reasons and exact decimal evidence. Basket/assessment fingerprints bind full option or
equity legs and account/order context; imported broker evidence is dated and is not a local
options margin model or permission to execute.

`OptionsChainService.DiscoverExpirationsAsync` preserves whether provider failover supplied
expiration coverage before DTE filtering. Screening treats unavailable discovery as an error;
successfully discovered dates outside the requested DTE range produce a valid empty screen.
The existing list-only expiration read keeps its compatibility behavior.

`BondMarketDataService` imports and reads typed source revisions within an explicit authenticated
tenant, retaining the first identity on exact retry and refusing conflicting revisions atomically.
Exact-date queries never substitute a prior fixing, and future observed values require forecast
curves. `BondMarketWorkflowObservationSource` supplies eligible retained inputs and exact quote
identities to the workflow model; fixing and inflation roles remain distinct even when a series name
matches, and conflicting source values require explicit review. Performance attribution first
reconciles model settlement cash and index ratios to the accepted mark.

`BondWorkflowService` prices the explicit signed fixed/floating/overnight/indexed model and preserves
legacy dispatch. Account planning, collection monitoring, risk and sequential performance consume
accepted holdings and retained inputs; accounting amortization is excluded from market attribution.
New workflow v2 requests explicitly pin their model; old null-selector v1 receipts replay v1.
Resolved curve/version pins retain definitions admitted at the knowledge cutoff. Planning and
capture combine same-identity principal installments before native rounding while retaining coupon
rights separately. Monitoring v2 and native forecast v3 age residuals from evidenced revised dates;
historical monitoring v1 and native forecast v2 retain their original replay rules.
Risk scenarios reuse the selected baseline request/version, and monitoring verifies each retained
obligation's exact model evidence. Screening drops expired verified European/Bermudan exercises;
continuous, ambiguous and unresolved calendar-adjusted rights remain conservative or unverified.
Bond pages and screens dated in the past show the terms valid on that date, as known now, when the host has
`ISecurityAppliedTermsReader`. Candidates come from current terms, so a bond that matched only under earlier
terms is missing; the page and the screen's limitation say which terms were read.
`BondOpportunityService` joins `BondScreeningService` to retained quotes and `BondWorkflowService`, so
matching bonds can be filtered and ordered on yield, spread and duration. It calculates nothing itself and
never chooses between providers. Studies are kept by `FileBondOpportunityStudyStore`.
`BondOpportunityMonitorService` rechecks scheduled studies each weekday as the tenant that owns them, and
`BondHoldingsOverlapService` relates screened bonds to one account's accepted holdings. See
[priced bond screens](../../docs/operators/bond-workflows.md#price-and-order-matching-bonds) `BondOpportunityEndpointsTests` and
`BondHoldingsOverlapServiceTests`.

See [bond operations and limits](../../docs/operators/bond-workflows.md).

New analytical requests default to workflow v3, replacing only the natural balloon in final-payment
exercise scenarios. Retained v1/v2 keep their original arithmetic. Monitoring v3 adds invariant watch
text and date identities; older localized receipts require exact complete-snapshot replay.

Fixed/zero-coupon analytics also return authoritative maturity/exercise alternatives and all governing yield-to-worst ties for the browser horizon. Issuer calls and maturity govern YTW; holder puts remain distinct. Interest and principal retain per-100-face units and maturity projection semantics. Floating v3 keeps its separate observed/forecast evidence and does not gain unsupported callable analytics.

Floating bond analytics v3 can consume explicitly pinned observed-fixing receipts for missing
already-reset periods. Security/version, index, currency, exact reset date and economic/knowledge
eligibility must agree. Existing declared fixings remain authoritative; duplicate source selections
block. Receipt IDs and hashes are retained in the input manifest and coupon source. Forward curves
remain exclusive to future resets; absent receipt selections leave earlier v3 requests unchanged,
and v1/v2 replay receives no new inputs.

Canonical call/put redemption is an explicit principal-only long-lot disposal mode. It binds every
selected lot's complete quantity and basis, retains the reviewed instruction with selections ordered
by their retained ordinal before drafting, and routes the candidate through the existing atomic
lot/journal writer. Governed fractional unit successors may retain their derived twelve-decimal
quote while their exact allocated basis remains authoritative.
Accrued-interest, make-whole, short and mixed mutation cases refuse this bounded path. Historical
corporate-action projections retain their original behavior unless this mode is selected.

Floating analytics v3 returns each projected coupon's resolved fixing evidence without repricing
in either workstation. Observed fixings and forecasts retain their distinct source and reset date;
the effective coupon reflects contractual caps/floors. Fixed/zero v1/v2 remain explicitly selectable
and keep their golden outputs. See the [bond capability plan](../../docs/engineering/plans/bond-capability-expansion.md#workstation-floating-analytics).

Bond analytics v2 consumes the shared Contracts economics and exercise calculators. Explicit `bond-analytics-v1` dispatch preserves retained settlement verification by replaying through the same kernels in `BondEconomicsCompatibility.AnalyticsV1` mode; the two versions share one code path and are pinned by the `bond-analytics-versions` golden fixture. The cash ladder v2 uses projection-bound terms for declared call/put proceeds and per-reset evidence for floating shocks. Already-observed resets remain fixed; future index rates are shifted before contractual spread and cap/floor application. Missing evidence and unsupported signed coupon cash block the scenario. The v1 cash-ladder engine was retired on 2026-11-25; an explicit `portfolio-cash-ladder-v1` request now returns a blocked ladder, and the v2 engine is pinned by the `portfolio-cash-ladder-versions` golden fixture. Current undeclared rate scenarios block unsupported negative interest with a typed blocker. The workstation notice-date watch (`BondExerciseNoticeWatch` in Contracts) uses the same scenario resolution, so its exercise and notice dates match analytics and the cash ladder.

All supported analytics versions return a blocked result when shared economic-schedule validation fails,
retaining its source and row diagnostics and exposing no partial metrics. Unrelated query or storage
failures remain errors.

`AccountCashForecastEngine` and `AccountCashForecastService` retain bounded account/book cash
forecasts over the shared `PortfolioCashLadderEngine`. Opening settled cash, expected and observed
flows, economic/settlement/receipt dates, terms/projection provenance and exact dated FX remain
inspectable. Observed flows replace corresponding predictions in the ladder; only validated
observed cash reconciles to closing cash. Missing scope, source evidence, FX or unexplained closing
variance blocks certification. Corrections retain linked earlier snapshots and factor predictions.
Opening and closing cash require independently identifiable retained observations, including
single-day periods with equal balances. Linked expected and actual flows must agree on security
identity, including whether an identity is absent. Existing receipts remain immutable; formerly
certified inputs violating these guards fail replay closed and require source review.
`AccountCashForecastService.CaptureAsync` rejects a non-UTC or missing recording time as caller input before the engine or store runs; the oversight capture endpoint applies the same rule before any retained-evidence verification.
Certification describes cash evidence reconciliation and grants no payment authority. See
[account oversight evidence](../../docs/domain/account-oversight-evidence.md) and
`AccountCashForecastTests` for the bounded contract.

Direct-lending Asset Operations publication derives terms, status, and ledger row identities
from retained loan/security facts so retries preserve those visible IDs. Ledger projection dates
come from the retained projection as-of date, or the contract effective date when no run exists.
Replay identity coverage is in `AssetOperationsReadServiceTests`; publication observation timestamps
and cross-writer ordering require separate evidence before claiming exactly-once effects.


Canonical split posting explicitly opts into `CanonicalLotTransferJournal`: the projection emits
a reviewed cashless basis transfer for one whole-unit successor. Existing operational split
callers retain their no-journal quantity projection. `CorporateActionAssetAccountingEventMapper`
requires the complete canonical instruction for exchange/refunding and explicitly opted-in lot
transfers; other split/merger projections keep their existing mapping behavior. Optional canonical
instructions retain their exact reviewed payload on the Projected event.

Bond calculations use explicit economic/settlement/recorded cutoffs. Declared Asset Operations projections consume the shared cash-flow service and stable period identities. Bond analytics exposes per-100 clean/dirty prices, accrued interest, yield and risk with typed capability blockers; principal factors remain separate from inflation indexation. Bond migration previews stage normal Security Master drafts; the persisted full-inventory cutover gate blocks undeclared live calculations without rewriting historical journals. See [bond expansion](../../docs/engineering/plans/bond-capability-expansion.md).

Bond analytics can consume an immutable Security Master observation-selection receipt instead of a
manually entered price or yield. The service replays the exact security/account-scoped receipt and
checks economic/knowledge cutoffs, freshness, explicit per-100 quotation, clean/dirty basis and
settlement agreement. Dirty quotes normalize using the calculated contractual accrual at settlement;
the result retains the receipt identity and internal serialization hash in input provenance. Missing
or incompatible evidence returns an actionable blocker. New optional request fields are omitted
when absent so retained manual-input calculations and legacy model replay keep their serialization.

## Purpose

Physical bounded-context module project for instrument terms, contracts, obligations,
classifications, instrument roles, book-position economic projections, and ledger-projection
ownership conformance.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `src/Meridian.Instruments` - registered source module root.
- `FixedIncome/BondProjectionService.cs` - storage-backed bond reference, lifecycle, and
  accrual-convention read service plus null fallback.
- `Options/OptionProjectionService.cs` - option contract, series, chain snapshot, expiry ladder,
  and import projection service plus null fallbacks.
- `Options/OptionsChainService.cs` - provider-backed option-chain discovery, failover, filtering,
  quote/snapshot caching, and summary/status service for UI and strategy consumers.
- `Equity/EquityProjectionService.cs`, `Futures/FutureProjectionService.cs`,
  `FxSpot/FxSpotProjectionService.cs`, `CryptoCurrency/CryptoProjectionService.cs`,
  `Deposits/DepositProjectionService.cs`, `CertificatesOfDeposit/CertificateOfDepositProjectionService.cs`,
  `Commodities/CommodityProjectionService.cs`, `Derivatives/SwapProjectionService.cs`, and
  `MoneyMarketFunds/MoneyMarketFundProjectionService.cs` - storage-backed asset contract/reference
  read services for shared endpoint and composition consumers.
- `MoneyMarketFunds/IMoneyMarketFundService.cs`,
  `MoneyMarketFunds/InMemoryMoneyMarketFundService.cs`, and
  `MoneyMarketFunds/PostgresMoneyMarketFundService.cs` - money-market fund reference, liquidity,
  sweep-profile, fund-family, and rebuild projection services.
  When Security Master is configured, the PostgreSQL service reads the canonical fund directory.
  Treasury owns liquidity overrides and rebuild checkpoints. A standalone Treasury deployment
  still uses its own fund rows. The master directory reads the effective terms as known at the
  instant of the request. Future launches stay hidden, scheduled amendments wait for their
  effective date and inactive funds cannot be swept. A rebuild replays the canonical security
  and verifies the stored fund projection before recording a checkpoint. With no auxiliary
  Treasury database, checkpoints last for the lifetime of the host.
  Both stores use `MoneyMarketFunds/MmfLiquidity.cs` for direct reads, search and the liquid list,
  and `MmfSearchRules` for reference filters, family normalization, and ordinal name/security-ID
  ordering before pagination and family/liquidity projection.
  Inactivity takes precedence over any override. For active funds an override wins, otherwise
  weighted average maturity (WAM) above 60 days is restricted. A WAM of 60 days or less and
  missing WAM both default to liquid. A maximum-WAM search requires a reported value even
  when a fund is liquid. Sweep eligibility and fees remain separate.
  `MmfLiquidityContractTests` exercises these decisions in memory and against PostgreSQL.
- `AssetOperations/AssetOperationsReadService.cs` - Security Master-keyed asset operations query,
  command, and projection builder for shared terms, lifecycle, cash-flow, activity,
  reconciliation, ledger, evidence, workflow-audit, terms/obligations timeline, and readiness views,
  plus durable instrument-role, book-position, economic-state, and projection-lineage collections
  merged from the dedicated projection store without replacing existing security-scoped detail.
- `AssetOperations/AssetObligationProjectionService.cs` - retained-term projection service for
  Security Master-keyed assets that emits V1 expected cash flows, non-cash obligations, formula
  traces, ledger-support references, and timeline variances without writing ledger facts, including
  contractual bond principal schedules mapped into sinking-fund repayment projections. A coupon
  field that declares a default unit in `SecurityRateFieldUnits` (Deposit `interestRate`: Fraction)
  is read through `RateUnitNormalizer`; a value outside its declared range (a legacy 4.5 written in
  percentage points) yields no accrual convention instead of being reinterpreted by magnitude
  (review D10, slice 4). Bond-family coupons keep this reader's percentage-point convention.
- `AssetOperations/FactorPaydownProjectionService.cs` - deterministic MBS factor-paydown projector
  that validates retained evidence, held face, factor bounds, currency rounding, and optimistic
  position version before producing typed event, economic-state, and projection-lineage records.
- `Indicators/TechnicalIndicatorService.cs` - live and historical technical indicator calculations
  over market trades, quotes, and OHLCV bars using Skender.Stock.Indicators.

## Important workflows

Intraday indicators accumulate exact shares within the provider trade date when supplied.
A current two-sided quote can supply a displayed midpoint. A withdrawal restores the last
observed trade price. The midpoint never supplies a trade-bar close.

Use this README to understand the module before editing source files. Update the registry when validation, roadmap links, diagrams, or ownership changes.

The portfolio cash ladder reports its daily minimum balance, first breach, first recovery and
funding gap only with opening cash and single-currency evidence. These measures are separate
from MMF classification and retained account forecast replay.

`PortfolioCashLadderEngine.GetContributionCurrencies` exposes raw currencies through the same
latest-run, date-window, held-quantity, and capital-kind selectors used to build the ladder.
The shared workstation read service uses this metadata before amount arithmetic to reject
missing currency or unsupported FX aggregation. Superseded and out-of-window flows and
unrecognized capital activities remain excluded; the engine retains its warning for an
unrecognized in-window capital kind. Early-call validation excludes flows discarded after the
selected call date while retaining coupons due on or before the call and every future principal
flow that the scenario pulls into the requested window.

Asset-specific instrument reference services live here because they expose financial instrument
terms, lifecycle, contract, expiry, maturity, accrual, sweep, liquidity, fund-family, and
chain-linkage details. Asset Operations projections also live here because they adapt instrument
terms, obligation schedules, projected cash flows, ledger projections, and readiness evidence into
the shared Security Master-keyed operational view. The terms/obligations timeline is derived here
from retained Security Master terms, projected cash-flow runs, generated non-cash obligations,
actual activity, reconciliation results, lifecycle events, variances, and ledger references so
browser and WPF clients render a shared event rail without owning projection logic.
A Bond whose row decodes a declared call or put schedule (terms version 3 or later) gets
`IssuerCallExercise` / `HolderPutExercise` events and `IssuerCallNoticeDeadline` /
`HolderPutNoticeDeadline` events from `BondExerciseNoticeWatch.EvaluateToMaturity`, the dates bond
analytics and the cash ladder use. The declared schedule replaces the scalar `CallPutReview` probe
for that bond; a schedule that cannot be resolved is a blocked outcome in the timeline's extension
payload and warnings, never a scalar fallback. Such a timeline is stamped
`asset-terms-obligations-timeline-declared-v1`; all others keep `asset-terms-obligations-timeline-v1`.
Published projections keep the timeline derived from their published terms.
The gates and the row layout of that outcome are shared, not copied:
`AssetObligationProjectionService.ResolveDeclaredExercise` / `ResolveDeclaredExerciseAsync` (terms
effective, cutover policy, then the watch) and `DeclaredExerciseRows` (an exercise row per window and
a notice-deadline row where bounds are stated). The Security Master workbench schedule book in
`Meridian.Ui.Shared` reads through the same two members, so one outcome gives both the same dates
(ADR-025 lists where a published projection, a blocked run or a fault makes them differ).
Since ADR-025 increment 8f the declaring classes are the ones whose terms schema declares the arrays:
a CertificateOfDeposit or StructuredCredit row that declares a schedule its stamp decodes gets the
same events. Those classes have no coupon schedule, so their exercise dates are the declared dates
under Bond's entry and notice rules; a populated `scheduleConventions` block, business-day notice or
an unsupported entry is a blocked outcome. Rows of either class that declare no schedule keep the
scalar probe.
`AssetOperationsEngineVersions` names the stamps: the legacy bond loop writes
`fixed-income-cash-flow-projection-v2` (stored `-v1` runs are read as they are), and declared runs
and flows keep `asset-obligation-declared-v3` / `-v2`.
Application composition wires these services to Security Master, Asset Operations, and money-market
projection stores, while UI Shared adapts them to shared browser/WPF routes without owning the
instrument logic.

The instrument-to-journal dependency direction is:

```text
Reference Data / Security Master
-> Instruments / Asset Operations
-> Financial Operations
-> Ledger / Storage
```

Security Master remains the canonical owner of `SecurityId`, identifiers, classification, and
reference-data evidence. This module consumes that identity and owns the downstream economic
interpretation expressed by `InstrumentRoleDto`, `BookPositionDto`, `PositionEconomicStateDto`,
`EconomicEventReferenceDto`, and `ProjectionLineageDto`. A unified passport/read model may compose
both domains, but this module does not introduce an Instrument Master above Security Master.

Instrument and Asset Operations projections may support a governed posting candidate, but they do
not write or redefine ledger facts. Financial Operations resolves `AccountingBookContextDto`, reuses
the existing accounting policy rule pack through `AccountingRulePackReferenceDto`, and owns the
candidate and approval workflow. Ledger and Storage remain responsible for balanced immutable
`JournalEntry` append and its child ledger entries. Candidate journals, projected economic events,
position state, and balance snapshots remain drafts or rebuildable read models rather than a second
accounting truth.
Asset Operations supplies the Expected and Projected inputs to the shared Asset Accounting Event
Spine for Acquisition, Capitalization, Valuation, Income, Corporate Action, Impairment,
Depreciation/Amortization, and Disposal. Every projected event carries the authoritative
SecurityId, book-position id and expected version, book/period/basis scope, economic-event identity,
projection lineage, projected balanced effect, and complete typed retained evidence. Generated
obligations and service availability can explain pending work, but neither can manufacture evidence
readiness or advance an event into Drafted or Posted state.
`CorporateActionAssetAccountingEventMapper` requires a reviewed `OpenLotSuccessorInstructionDto`
for cashless Reg S/144A exchange, advance-refunding handoffs and projections explicitly marked
`CanonicalLotTransferJournal`. Whole-unit splits opt into that transfer mode; older operational and
identifier-changing projections retain their existing mapping. The optional marker is omitted when
false. Any supplied instruction must match the
exact existing projection, source security version, predecessor and successor allocations, and
retained evidence; its fingerprint participates in the posting identity. The mapper carries it as
a typed corporate-action lot instruction into governed candidate preparation. It rejects missing
or contradictory instructions and successor corrections, and cannot approve or persist lots.
Corporate-action monetary projections use the Contracts `CurrencyMinorUnits` definition, including
four-decimal CLF/UYW amounts, so projected carrying allocations and canonical successor validation
agree. Explicit canonical split, stock-merger and non-taxable spin-off transfers retain the exact
functional carrying basis as their event amount, including sub-minor-unit basis left by amortization
or partial relief. Ordinary projections retain currency rounding; successor allocations conserve
the exact total through the final allocation residual. The successor handoff refuses non-`Successor`
Reg S/144A roles and zero functional carrying allocations before governed drafting.
Return-of-capital mapping requires the exact `OpenLotCapitalReturnInstructionDto` and its
reviewed in-place lot plan. Missing, changed or mixed successor/capital-return inputs refuse
mapping. Its fingerprint binds the event handoff to both independent carrying-basis reductions;
the mapper retains the approved cash/return-of-capital recipe without approving or writing it.
The factor-paydown model computes `held face x (prior factor - current factor)`. Equal factors emit
no posting candidate; factor increases, missing evidence, stale versions, invalid face/factors, and
unrepresentable currency results fail closed. Its event identity excludes run timestamps so replay
of the same retained factor row produces the same ledger-book/source-event idempotency key.
Technical indicator calculation lives here because moving-average, oscillator, volatility, VWAP,
and volume-derived analytics are instrument-market analytics rather than application orchestration.
The service keeps per-symbol streaming state bounded by `IndicatorConfiguration.MaxQuotesHistory`
and accepts historical bar batches for deterministic replay/test calculations.
Option-chain discovery and quote/snapshot caching also live here because option contracts,
expirations, strikes, and chain snapshots are instrument-market data rather than host
orchestration. Application composition still wires provider implementations and collectors, while
UI Shared and strategy adapters consume `Meridian.Instruments.Options.OptionsChainService`.

The bond reference read model no longer emits `cashFlowSource` from bond accounting elections;
those elections were never populated and are retired from the Security Master terms.

## Diagrams

`DIA-ASSURANCE-LOOP`

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-INSTRUMENTS -->
| Roadmap item | Title |
| --- | --- |
| `W10-STRESS-001` | Bounded portfolio rate and credit stress with comparable retained evidence |
| `W10-LOT-002` | Security-identified open-lot convergence |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W5-MASSET-001` | Multi-asset operational coverage proof lane |
| `W9-ASSET-010` | Asset Accounting Event Spine and atomic lot posting |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-INSTRUMENTS -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Instruments/Meridian.Instruments.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~CryptoProjectionServiceTests|FullyQualifiedName~DepositProjectionServiceTests|FullyQualifiedName~CertificateOfDepositProjectionServiceTests|FullyQualifiedName~CommodityProjectionServiceTests|FullyQualifiedName~SwapProjectionServiceTests|FullyQualifiedName~EquityProjectionServiceTests|FullyQualifiedName~FutureProjectionServiceTests|FullyQualifiedName~FxSpotProjectionServiceTests|FullyQualifiedName~BondProjectionServiceTests|FullyQualifiedName~OptionProjectionServiceTests|FullyQualifiedName~MoneyMarketFundProjectionServiceTests|FullyQualifiedName~MoneyMarketFundServiceTests|FullyQualifiedName~MmfRebuildTests|FullyQualifiedName~MmfLiquidityServiceTests|FullyQualifiedName~MmfFamilyNormalizationTests|FullyQualifiedName~OptionReferenceEndpointsRoundtripTests|FullyQualifiedName~BondReferenceEndpointsTests|FullyQualifiedName~ReferenceDataEndpointAuthorizationTests|FullyQualifiedName~AssetOperationsReadServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~TechnicalIndicatorServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~OptionsChainServiceTests|FullyQualifiedName~OptionsEndpoints" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

### Migration and archive notes

Bond, option, equity, futures, FX spot, crypto, deposit, certificate-of-deposit, commodity, swap,
money-market fund, Asset Operations, technical indicator analytics, option-chain query/failover,
and money-market fund
reference/liquidity/sweep service
contracts and implementations moved out of the layer-oriented application/reference-data owners into
this physical design module so instrument terms, asset-specific contract read models, Security
Master-keyed operational readiness projections, technical indicators, option-chain market-data
services, and MMF liquidity projections are owned by `Meridian.Instruments`.

The additive role, book-position, economic-state, event-reference, and projection-lineage contract
alignment does not migrate existing Security Master, direct-lending, portfolio, fund-account, or
asset-specific records. Slice 3 adds effective-dated security/book and position lookup plus
transactional optimistic concurrency over the Slice 2 projection tables. Asset Operations reads
compose that durable typed history with the existing security-scoped projection instead of replacing
terms, cash flows, reconciliation, readiness, or workflow state. These records remain rebuildable
economic projections; they cannot create another ledger or balance authority.

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the nearest docs when behavior or workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`
