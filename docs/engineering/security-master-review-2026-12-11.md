# Security Master investigation

**Status:** draft engineering review
**Owner:** Security Master
**Reviewed:** 2026-12-11

Reviewed Git tree e6a5f794be583abea1ecffafd88c94f31b9f84e2. This is a static review. Existing test names below identify executable evidence available in the repository. Their presence does not establish a passing run here.

## Selection after cross-checking consumers

**First priority for this batch:** bind the fund-scoped open-lot view to retained
instrument identity and withhold P&L when its position evidence conflicts.
An operator inspecting a renamed security previously lost the historical lot.
A different instrument reusing its symbol could appear in its place. This is a
read-side attribution error with a demonstrable downstream effect and no
migration dependency. It outranks new registrations for this batch.

The existing account and position snapshots retain the facts. The workbench
owns selection and disclosure. The portfolio engine owns monetary basis. The
source reason in the operator detail distinguishes an ID match from a legacy
symbol match. A missing account position or a symbol-level position containing
another security's identified lot cannot establish the selected lot's mark.
Portfolio and trial-balance impact counts also respect a supplied security ID.
Their lookup-enriched IDs have different provenance from retained lot IDs.

Acceptance requires including a renamed lot, excluding a foreign lot sharing
the symbol, preserving legacy symbol matching, and withholding an unsupported
mark without discarding the lot or its recorded basis. Applies across lot
families, with an equity-unit regression fixture. No change to registration,
typed terms, storage, revisions, market prices or posting rules. Legacy symbol
matches still depend on current identifiers and aliases. A current lookup
cannot retrospectively establish an unknown acquisition identity.

**Implementation order after this batch:** reject invalid projection scenarios,
then bind one accounting consumer to its input revision. Scope a separate
financial review of fixed-coupon stresses before changing receipt methodology.
Keep mixed-currency presentation separate until quote and functional currency
can be represented independently. Current factor applied to retained snapshots
and zero factor falling back to one in ProjectLotFaces warrant a dedicated
factor-history batch. Check the instrument family's permitted factor domain
and distinguish current exposure from snapshot-date exposure first.

## Authority and consumers

| Owner and source | Authority, derived values and operational boundaries |
|---|---|
| Meridian.FSharp/Domain/SecurityMaster.fs, SecurityMasterEvents.fs, SecurityIdentifiers.fs | Typed economic terms, stable record identity and canonical changes. A provider symbol or listing MIC qualifies a lookup. It does not replace the internal ID. |
| Storage/SecurityMaster/PostgresSecurityMasterStore*, PostgresSecurityMasterEventStore, PostgresSecurityFieldProvenanceStore | SQL record, event and identifier persistence. Terms projections and caches serve reads. Migrations 028, 038 and 039 distinguish revision values, alias revisions and payload format. Migration 057 enforces terms capabilities. A migration file alone gives no proof of recovery. |
| Infrastructure/Adapters/{Polygon,Edgar}, Application/SecurityMaster validation modules | Provider observations enter through provider-specific adapters. Classification, rate units and term consistency need domain-level checks. Imports and ingestion are distinct routes. Open #4118 and #4119 cover import conflicts and currency. |
| Application/SecurityMaster/SecurityMasterImpactPreviewService.CreateAsync / ValidateAsync | Reads existing canonical terms and proposed revision, verifies retained predecessor, scopes dependencies, hashes the receipt, refuses a changed dependency fingerprint. The impact receipt records a decision input. Accounting and reporting retain authority over their posted and released outputs. |
| Application/SecurityMaster/SecurityMasterCashFlowService*, Contracts/SecurityMaster/ISecurityMasterCashFlowService | Economic projections select terms, source and scenario. Explicit contexts can carry known-at time, version and curves. Replay uses retained evidence. Ordinary GetProjectionAsOfAsync gets its source assignment from today's store. An economic date alone cannot establish what Meridian knew on that date. |
| Ui.Shared/Endpoints/SecurityMasterEndpoints.CashFlowPreview.cs, WorkstationEndpoints.SecurityMasterImpact.cs, Wpf/Services/SecurityMasterOperatorWorkflowClient.cs | Permissioned previews, retained runs, write-once exercise notices and operator actions. UI presence or authorization alone says nothing about a projection's suitability for income posting. |
| Execution/SecurityMasterGate.CheckAsync, Meridian.Strategies accounting adapter, reporting lookup | Execution resolves active canonical tickers and refuses ambiguity. Ledger owns postings, reporting owns report release, and position/lot state lives outside Security Master. |
| Contracts/SecurityMaster/SecurityAssetPackRegistry.Readiness.cs and SharedCoverage.cs | Catalogs list desired evidence for each pack, including allowed overlap for DirectLoan. They express family coverage and dependencies. They cannot certify an individual contract or holding. |

Issuer/legal-entity hierarchy, complete source-precedence policy, measured throughput and production data quality were not independently verified.

## Cross-asset assessment

D = demonstrated in inspected source for a bounded behavior, L = implemented with limits, P = partial, U = unverified, X = unsupported in the specified path. Columns are registration, identity/classification, typed economics, validation, persistence, revisions, schedule, lifecycle, ingestion, cash flow/valuation, accounting/portfolio, risk/research, execution eligibility, operator surface, and financial tests respectively. D does not certify an entire asset family.

| Family | Reg | ID | Terms | Valid | Persist | Rev | Sched | Life | Ingest | CF/Val | Acct | Risk | Exec | UI | Tests |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Listed equity | D | L | L | L | L | L | U | L | L | U | L | U | L | L | L |
| Preferred/DR/warrant/right | U | P | U | U | U | U | U | U | U | U | U | U | U | U | U |
| Fixed/floating bond | D | L | D | L | L | L | D | L | U | L | L | L | U | L | D |
| Callable/putable bond | D | L | L | L | L | L | L | D | U | L | U | U | U | L | L |
| Inflation/convertible/municipal/private debt-specific behavior | P | P | U | U | U | U | U | U | U | U | U | U | U | U | U |
| Direct loan/amortizing loan | D | L | L | L | L | L | L | P | U | P | P | U | U | L | L |
| Syndicated/revolving/secured credit-specific behavior | P | P | P | U | U | U | U | U | U | U | U | U | U | U | U |
| Structured credit including MBS/CMO/ABS | D | L | L | L | L | L | L | P | U | P | P | U | U | L | L |
| IO/PO waterfall, contingent note payoff | P | P | P | U | P | U | U | U | U | U | U | U | U | U | U |
| Options/futures | D | L | L | L | L | L | P | P | U | U | P | U | L | L | U |
| Swap/multi-currency legs | D | L | L | L | L | L | L | L | U | P | U | U | U | L | L |
| FX forward/credit derivatives | L | L | L | L | L | U | P | P | U | U | U | U | U | U | U |
| Funds incl. ETFs/mutual funds, money market | L | L | L | L | L | L | U | U | U | U | U | U | U | L | U |
| Certificate of deposit/deposit/crypto | L | L | L | L | L | L | U | U | U | U | U | U | U | L | U |

Asset evidence includes SecurityAssetPackRegistry.*, Postgres*ReferenceProjectionStore, the modules under Application/SecurityMaster/Validation/Modules, FaceValueLotGoldenTests, ContractualCashFlowPreviewTests, DirectLoanAndSwapEconomicRuleTests and BondCanonicalProjectionTests. Some subclasses share a registration. Group entries indicate review depth, not inheritance of every specialty behavior.

## Representative scenario traces

| Scenario and professional workflow | Inspected behavior, acceptance evidence and gap |
|---|---|
| Same ticker, different instruments, execution | SecurityMasterGate.CheckAsync consumes ResolveCanonicalAsync and refuses Ambiguous, naming candidate IDs. Provider-scoped resolution and venue-qualified routing need separate evidence. |
| Ticker retired and reused, research backfill | SecurityMasterHistoricalSymbolTimelineResolver tries the chunk date, then the current date, then reads the current projection's half-open valid windows. Useful for fetching historical data under a modern ticker. A strict recorded-time universe needs a separate explicit cutoff. |
| Original report amended, auditor | SecurityMasterRecordedIdentifierQueryTests and RecordedIdentifierPostgresTests cover retained identifier retrieval. Retention of identifier revisions does not prove historical issuer hierarchies or all provider observations. |
| Source omits coupon units, accountant | RateUnitNormalizer requires declared units for nonzero coupons without an applicable field default. A basis-point spread divides by 10,000. Magnitude inference would turn small rates into plausible wrong amounts. |
| Floating fixing missing or negative, treasury | DeclaredBondLeg distinguishes reset dates, unshifted fixed observations and shifted forecasts. Inverted bounds block. Negative interest may block in the current engine. A 4% index plus 100bp on 100 principal for half a year gives 2.5 in the Dec 8 regression. No blanket zero floor is justified. |
| Fixed bond under rate shock, risk | Legacy and declared fixed coupon paths add ScenarioRateShift directly to couponFraction. Determine whether contractual and hypothetical coupon edits are conflated. A discount-rate shock to a fixed noncallable bullet should preserve promised interest. Old receipts have their own method semantics. |
| Malformed cash-flow scenario, PM | GetSecurityMasterCashFlowProjections falls back to Base on a parse error. Undefined numeric enums reach ScenarioRateShift's zero fallback. A stress request typo can display base results. |
| Invalid loan installment, financing ops | DirectLoan validator warns on nonpositive amounts, dates after maturity and dates out of order. Warning rollout permits legacy inventory counts. Posting readiness must separately check applicability and balance. |
| Mixed-currency swap, developer | Swap validation inspects each leg. A fixed rate and floating index have different input requirements. The Dec 8 review records lack of per-leg rate declarations in engine path. Currency conversion for net value belongs in valuation. |
| Call notice and approval, steward | CashFlowPreview endpoint binds actor and security ID to immutable notice evidence. Notice decision and economic exercise schedule have separate lifecycles. A call date by itself cannot establish exercised principal. |
| Correct coupon after close, accountant/auditor | ImpactPreviewService reads revision predecessor, freezes proposed terms and recomputes dependencies before use. SourceRecordId and canonical version bind own merges. Existing evidence cannot identify exact consumed revision if the original downstream consumer never kept it. |
| Simultaneous edits or process restart, operator | Inspect GovernedConcurrencyPostgresTests.Recovery and workbench stale-field tests. Staged proposals need unchanged preconditions, database transaction boundaries and replay evidence. Static inspection gives no proof of interruption recovery on this host. |

## Opportunity portfolio and critical selection

Each row specifies the smallest useful change, appropriate owner, acceptance evidence and principal reason to defer or reject. Costs assume existing stores, services and CI. No provider licensing change is proposed.

| Priority / beneficiary | Deliverable and evidence | Acceptance, dependencies and cost |
|---|---|---|
| Now, portfolio operator | Refuse unknown explicit stress labels in cash-flow endpoint and typed service. Preserve omitted Base default. | Typo and undefined numeric value refuse before provider lookup, valid scenarios round-trip. Small change with compatibility review of numeric clients. |
| Next, risk and accounting | Separate discount-rate shocks from contractual fixed coupons in calculated projections. | 5% fixed bullet pays same promised coupon under +/-100bp while floating forecasts respond. Requires domain confirmation, method version and historical replay tests. Medium. |
| Next, auditor | Bind one amortization calculation to immutable security version and methodology in Ledger metadata. | Later correction can find old calculation without changing a posting. Requires evidence available when original calculation runs. Medium. |
| Next, researcher | Resolve strict as-known symbol timelines using recorded identifier history. | Corrected ticker is absent before recording cutoff. Retain today's rename-based backfill mode. Medium. |
| Next, steward | Expose provider-scoped ambiguity with candidate IDs and namespace. | Two identical provider ticker claims produce explicit conflict, single exact claim resolves. Check all lookup callers first. Medium. |
| Later, operators | Diff selected terms revisions with missing/null/value distinctions using retained snapshots. | One approved coupon correction yields field-level old/new, actors and revision IDs. Refuse legacy missing evidence. Medium. |
| Later, treasury | Explain missing historical fixing by index and fixing date in payment preview. | One unpaid coupon shows an actionable source request without forecasting the past. Reject if current blocker already includes sufficient detail. Small. |
| Later, portfolio accountant | Record source-assignment history for historically requested projections. | Changing provider tomorrow cannot silently alter a known-at rerun. Requires inventory of receipt versus live queries and append-only migration. Medium-high. |
| Later, risk | Date predecessor/successor lookup against valid and known time. | Merger redirect applies solely after effective date and known cutoff. Corporate-action lineage and authority decision required. Medium. |
| Later, loan operations | Validate installment conservation against declared principal and scope. | Distinguish partial, complete, projected and contractual schedules first. Refuse total rule for revolving facilities. Medium. |
| Later, developer | Add declarative per-leg rate-unit support with old-reader refusal. | Mixed fixed/floating legs can project without assuming identical units. Terms capability version, fixture and provider mappings required. High. |
| Later, operator | Persist resumable import outcomes with deterministic row keys. | Partial rerun shows prior success once, pending rows resume. Defer pending #4118/#4119 and identity policy. Medium-high. |
| Later, reporting | Explain stale or unknown price observation at one report-readiness step. | Identify affected security and observation timestamp without changing certified outputs. Reject if retained report already exposes equivalent evidence. Medium. |
| Experiment, financing | Compare pool-factor corrections with held principal at explicit dates. | Compare two retained factors on the same original principal and date, distinguish estimated from settled. Validate factors and lot lineage first. Medium. |
| Experiment, developer | Reuse semantically identical schedule checks across loan and swap validators where error policy permits. | Golden diagnostics and severity unchanged per family. Reject if abstraction hides applicability. Small. |
| Experiment, production | Measure indexed valid/recorded identifier queries on controlled synthetic history. | Publish EXPLAIN and timing across two population sizes before proposing another index. No production benchmark claims. Small. |
| Experiment, portfolio risk | Inspect cross-currency leg obligations grouped by currency and payment day. | No total without dated FX and a selected reporting basis. Requires supported legs and retained cash-flow source. Medium. |

An independently useful loan extension requires principal, currency, index/reset/fixing conventions and funded-balance semantics; commitment and revolver cash availability belong with financing. A swap extension requires independent leg notionals, currencies, directions, units, calendars and schedules. Both can reuse the terms codec, reader-before-writer capability floor, validators, preview endpoints and correction receipts. Source normalization remains provider-specific. A new projection table or desktop editor per feature is optional unless query/UI evidence justifies it. Preserve typed specialization and shared revision history. A universal payoff DSL, full rewrite or distributed event system would increase migration and maintenance costs without an identified user outcome.

## Earlier work and scope limits

December 8's review (83fe2883) records the inverted collar and approval-time stale check as implemented; it supersedes parts of August's audit. November's remediation plan documents actual owner decisions on negative rates, versioned terms and migration 071. Check implementation before carrying forward older statements: current impact preview already has retained receipts, source/proposal binding and released report scope checks. Current historical identifier store already distinguishes recording time. Work on retained research (#4121), servicer identifiers (#4114), independent schedule validation (#4082), and import currency and identifiers (#4118/#4119) should not be duplicated. Existing Decimal conventions, typed term ownership, governed correction evidence, append-only historical results and execution authority boundaries should remain.

This pass did not execute an independent production-scale benchmark, PostgreSQL recovery test, or external standards certification. It did not inspect every instrument subclass or interface. It distinguishes plausible extensions from observed defects and is not an approval of any financial treatment.

## Implementation review and remaining evidence

A separate code review found that withholding the aggregate mark exposed two
presentation errors. A false short flag in a legacy snapshot could be
presented as confirmed long. Two runs retaining the same lot ID could select
the wrong row's source reason in the browser. The response now carries
direction uncertainty, both workstations display it, and browser selection
uses run, portfolio and lot identity together.

For 100 synthetic shares acquired at 97 per share, a missing position leaves the
9,700 basis intact while unrealized P&L remains unavailable.

The response change is additive. A client reading an older server response
has no uncertainty flag. A client ignoring the flag can still display an
unconfirmed direction as long. No backfill can recover missing direction from
historical snapshots without an independent source. The existing account and
position collections, lot basis arithmetic, and governed write paths retain
their respective responsibilities.

Potential next batches, in order:

1. Validate explicit projection scenario requests at the endpoint and service,
   preserving intentional Base requests. Reject if a documented public alias
   or supported numeric scenario would be broken.
2. Bind a single amortization calculation to the consumed terms revision and
   use it in correction-impact inspection. Legacy postings with no retained
   input stay unbound. Recheck current consumer metadata before introducing a
   field or migration.
3. Separate current-factor lot inspection from historical principal exposure.
   Establish the contractual meaning of zero, recording versus effective date,
   and evidence needed to reproduce a corrected factor. Do not present a
   factor-derived balance as settled principal.
4. Validate the meaning of fixed-coupon stress with risk and valuation owners.
   A change to projection semantics needs a receipt replay and method-version
   decision before implementation.

## Practical decision boundaries

| User | Question the evidence must answer | Smallest useful proof |
|---|---|---|
| Onboarding operator and reference-data steward | Which identifier, namespace and venue support the match, and which providers disagree? | Preserve both observations and display an ambiguous candidate set. Check pending import PRs before extending ingestion. |
| Portfolio manager and researcher | Did the same investment exist under this name when the run was produced? | Distinguish a retained ID from a present-day alias. A historical universe additionally needs a recording cutoff and retired instruments. |
| Accountant and auditor | Which inputs could have affected this retained calculation? | Bind a new result to the exact terms revision. Existing receipts can prove a decision without proving every earlier posting used that revision. |
| Risk analyst and treasury operator | Is this a contractual payment, a contingent payoff or a scenario estimate, and in which currency? | Show dated leg-level amounts before introducing cross-currency totals. Require explicit scenario and dated FX inputs where applicable. |
| Financial architect and application engineer | Which rules are shared across instruments, and which require a different financial model? | Reuse identity, provenance and revision infrastructure. Compare two representative implementations before extracting a shared economic validator. |
| Production operator and solo maintainer | Can a retry reproduce a state transition without changing a previous decision? | Replay a controlled interrupted import or backfill and count resulting rows and revision receipts before promising recovery. |
| Product architect | Can information already retained make an existing workflow safer immediately? | Surface retained ID and account evidence at the existing open-lot inspection point. A new independent master record adds reconciliation and maintenance cost. |
