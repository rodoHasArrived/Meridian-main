# Borrower funding against arrangement obligations

**Review baseline** `origin/main` at `bb3e0b48af3079e156bf5febc229180e8e8eb69b` on 2026-12-28. The assigned checkout started clean on `work` at `86a1689f`. After `git fetch origin main`, development began on `codex/arrangement-coverage` from the fetched commit. Level 2, synthetic inputs only. Independent human financial review required.

## Decision

The marginal capability Meridian needs here is to explain **when a borrower runs out of cash** across several proposed arrangements. The ladder already groups payments by calendar bucket. An account forecast needs a retained account and asset-liability analysis has its own holdings and reserve assumptions. None of those inputs is implied by a draft. A dated borrower plan therefore consumes complete ladder lines and explicit funding. The browser and API use the same calculation. A second calculation tests the loss of each later contribution independently. For instructions see the [builder guide](../domain/financial-arrangement-builder.md#borrower-cash-coverage).

Recent main work includes retained funding and reconciliation (#4959), financial integrity (#4958) and repayment rounding (`fd68bc6444`). Open PRs #4933, #4936 and #4800 touch shared projects. The route catalog also changes in #4800. Inspection found no competing borrower plan. Open issues #4452 (historical role metadata), #3127 (payload discrimination) and #3128 (alias corrections) illustrate why this analysis should create neither identity nor authoritative revisions. ADR [025](../adr/025-contractual-schedule-kernel.md) and [034](../adr/034-bitemporal-security-master-terms.md) describe proposed schedule and temporal boundaries with partial adoption. Preserve the existing typed definition, schedule kernel and as-of semantics. No new schema, migration, posting authority, FX conversion or instrument family.

Separate automated investigations examined ownership and component support, lifecycle and scenario failures, and candidate economics. A later code review identified permissive request binding as a risk. The coverage route uses the existing strict evidence admission settings so a missing fixing rate cannot silently become zero. These passes provide source evidence, without human approval or production certification.

## Ownership and lifecycle at bb3e0b48

The bounded hybrid already exists. Six template descriptors constrain one typed stream, while Security Master and Direct Lending supply other adapters into the same engine. Keep those adapters separate. A definition hash identifies inputs, a revision ID names a proposed change and a servicing event records activity against a real loan. None substitutes for the others. In particular, retaining only the engine contract can lose fees added by the builder.

The earlier `docs/status/financial-arrangement-economics-assessment.md` describes e6a5f794. Its gaps in delayed draws, puts, recorded history and downstream analyses have since narrowed. `docs/roadmap/data/roadmap-items.yml` still lists W10-ARRANGE-001 in progress under DEC-FOUNDATION-BOUND-001 and PortfolioLedgerReview. Identity resolution, governed adoption and WPF parity or sequencing remain exit considerations. No direct `FinancialArrangement` consumer surfaced in WPF, CLI or MCP source searches. WPF has a related `ContractualCashFlowScenarioViewModel`.

## Component matrix before this increment

Scope is the hypothetical workbench. D denotes demonstrated in source and associated fixtures, P partial, U unsupported here, ? unverified and – inapplicable. These are inspection ratings, separate from executed tests. RV = representation and validation, SC = scheduling and calculation, EH = portable evidence and revision history, VF = valuation and financing analysis, PT = account portfolio analysis and treasury overlay, AW = accounting preview and web authoring, T = regression coverage. Characters in each pair follow that order. History is caller-supplied. No row implies durable server draft storage, live authority or approved accounting.

| Component | RV | SC | EH | VF | PT | AW | T | Limits |
|---|---|---|---|---|---|---|---|---|
| Original, fixed and projected outstanding principal, bullet maturity | DD | DD | DP | DD | PP | PD | D | Scheduled balances only |
| Amortization, explicit repayments, residual balloon, interest-only periods | DD | DD | DP | PD | PP | PD | D | Level payments require supported fixed terms |
| Draws, undrawn commitment, reductions | DD | DD | DP | PD | PP | UD | D | Assumed draws, no re-borrowing |
| Revolving balance and principal factors | UU | UU | UU | UU | UU | UU | U | Other servicing and security models remain separate |
| Simple fixed interest and dated rate steps | DD | DD | DP | DD | PP | PD | D | Accounting requires nonnegative rates |
| Floating index, resets, observations, spread steps | DD | DD | DP | DD | UP | UD | D | Historical fixing or pinned future projection |
| Floors and caps | DD | DD | DP | PD | UP | UD | D | One basis, no option time value |
| PIK and compounding | PP | PP | DP | ?P | UP | PD | D | Fixed capitalization share on bullets, no general compounding election |
| Regular accrual, reset and payment dates, business-day shifts | DD | DD | DP | PD | PP | PD | D | Accounting requires payment at period end |
| Short first period, irregular principal dates | DD | DD | DP | ?D | PP | PP | D | Mid-period principal splits accrual |
| Long initial and final stubs | PP | PP | ?? | ?? | ?? | ?? | ? | Schedule kernel supports stub policies, full workbench combinations unverified |
| Upfront, periodic, exit, fixed and percentage fees | DD | DD | DP | PD | PP | PD | D | Explicit fee elections, only upfront and exit deferrable |
| Annual opening-balance charge | DD | DD | DP | ?D | UP | PD | D | Selected fixed templates |
| Commitment, per-draw and cancellation charges | DD | DD | DP | PD | PP | UD | D | Delayed draws only |
| Calls, puts | DD | PP | PP | UP | UP | UD | D | Whole hypothetical exercises, base schedule remains |
| Voluntary prepayment, restrictions and early fee | DD | PP | DP | UP | UP | UD | D | Eligible payment dates and recast rules only |
| Extension | PP | PP | PP | PP | PP | PP | D | Maturity amendment only |
| Conditional payments and arbitrary thresholds | UU | UU | UU | UU | UU | UU | U | No general trigger evaluation |
| Multiple parties, collateral, guarantees, linked obligations, seniority and tranches | UU | UU | UU | UU | UU | UU | – | No relationship graph in a definition |
| Multiple currencies | PP | PP | PP | PP | PP | UP | D | Separate arrangements by currency, no FX or cross-currency leg |

Source anchors beyond the lifecycle table include `src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementStatements.cs`, `FinancialArrangementObligations.cs` and `FinancialArrangementDelayedDraw.cs`, `src/Meridian.Instruments/AssetOperations/AccountCashForecastEngine.Arrangements.cs`, `src/Meridian.FinancialOperations/Ledger/ArrangementAmortizedCostPreview.cs` and `docs/domain/contractual-schedule.md`. The overlay checks the retained forecast hash and date. Existing `SecurityMaster/AssetModules/StructuredCreditAssetModule.cs`, `CommitmentGuaranteeAssetModule.cs` and `Meridian.Storage/SecurityMaster/PostgresOtcCollateralStore.cs` establish separate domains. Their existence does not establish a reusable arrangement waterfall, collateral model or guarantee valuation.

## From terms to historical evidence

This traces the baseline implementation. The arrangement boundary is hypothetical throughout. A user needs separate authority and evidence for an actual instrument, loan, payment or journal. The numbered rows cover the lifecycle in order. In this section, short class names such as `Builder` and `RevisionTests` expand to `FinancialArrangementBuilder` and `FinancialArrangementRevisionTests`. Look under `src/Meridian.Contracts/CashFlows/Arrangements/` for economics, `tests/Meridian.Contracts.UnitTests/` for their fixtures and `tests/Meridian.Tests/` for HTTP and service tests.

The browser begins at `src/Meridian.Ui/dashboard/src/components/meridian/financial-arrangement-builder.tsx`. The preview and ladder routes in `src/Meridian.Ui.Shared/Endpoints/FinancialArrangementEndpoints.cs` require security master or direct lending view permission. In `src/Meridian.Application/SecurityMaster/CashFlow/FinancialArrangementWorkbenchService.cs`, `BuildObligationLadderAsync` resolves curve pins against the cutoff and adds resolution diagnostics to `FinancialArrangementObligations.Ladder`. A source can fail independently of its peers. Check the whole ladder’s `IsComplete` before treating it as a complete liability schedule.

| Stage and analyst goal | Owner, required input and rule | Evidence, failure and limits | Regression source |
|---|---|---|---|
| 1. Choose an arrangement | Templates enumerates eligible combinations | Unknown template blocks the preview | BuilderTests |
| 2. Set scope | Definition identifies hypothetical terms, currency and perspective | A definition hash identifies content. Registration is a separate workflow | BuilderTests |
| 3. Size the advance | Builder validates principal. DelayedDraw separates commitment and stated draws | Refuse payments beyond available balance. A commitment alone supplies no cash | DelayedDrawTests |
| 4. State interest | Builder maps explicit rate unit, rate or reference and margin to the shared engine | Missing observations block the result. Preserve the fixing source and curve pins | ScenarioTests |
| 5. Plan repayment | Engine schedules from start, maturity, frequency, day count and conventions | Check dated installments, residual balloon and calendar coverage. Repair dates before rerunning | BuilderTests, TermOutTests |
| 6. Specify charges | Builder applies fee identifiers, bases, amounts and timing | Keep fee lines with the preview. The engine result alone misses them | EventFeeTests |
| 7. State options | Scenarios uses stated rights and eligible dates | Keep maturity unless separately simulating exercise. No behavioral probabilities | ScenarioTests |
| 8. Check terms | Evidence export requires explicit economic members and exact decimal input | Correct missing, repeated or unknown fields. Do not assume older preview binding offers identical checks | EvidenceAdmissionTests |
| 9. Check combinations | Builder checks template against repayment, fees, interest and rights | Resolve blocking diagnostics. Do not discard incompatible clauses | CapitalizedInterestTests |
| 10. Inspect obligations | Obligations groups signed cash by date, currency and certainty from the as-of date | Exclusions make the ladder incomplete. Recover the missing inputs before relying on totals | ObligationTests |
| 11. Discover limits | Preview capabilities and service-specific refusals govern use | Partial values must identify omitted risks. A preview grants no execution rights | ArrangementFinancialsTests |
| 12. Save and edit | Loan book downloads a definition. Reopening requires exact term reconstruction | Keep the source file if a term cannot round-trip. No server draft | `financial-arrangement-open-definition.test.tsx` |
| 13. Approve or register | Outside the builder. Official positions and terms remain with their book and Security Master | No inferred loan registration, approval or transaction on import | BuilderTests checks isolation |
| 14. Generate cash | ContractualCashFlowEngine projects principal and interest. Builder adds charges | Inspect component lines, dates, assumptions and methodology hashes together | EvidenceTests |
| 15. Analyze | Valuation needs a discount curve, explicit spread and source. Treasury overlays a retained forecast under account access | Separate same-day cash. Preserve forecast snapshot and identify omitted currencies | ArrangementFinancialsTests, AccountCashForecastTests |
| 16. Observe events | Direct Lending reads retained runs, cash transactions and allocations by loan ID | Never turn a projected draw or simulated exercise into a receipt | `Meridian.DirectLending.Tests/LoanObligationFulfillmentWorkflowTests` |
| 17. Reconcile | LoanObligationFulfillmentReader reads the latest reconciliation. LoanCashReconciliation matches each retained payment or allocation once | Investigate unmatched activity against servicing and cash records. No automatic link to an arrangement file | LoanCashReconciliationTests |
| 18. Amend | Amendment preview checks effective date, reason and repayment election | Keep the original. Reject historical cash changes. Accounting impact remains undetermined | TermAmendmentTests |
| 19. Retain history | Revisions reconstructs caller-supplied recorded terms and identifies governing revisions | Preserve the ordered inputs externally. A recorded-on cutoff cannot recover a missing version | RevisionTests |
| 20. Reproduce | Evidence replays retained terms, calendar, curve, culture, versions and eligible scenarios | Refuse mismatch or unknown method. A digest alone proves neither authenticity nor authorization | EvidenceTests, EvidenceScenarioTests |

## Scenario challenges

These are acceptance criteria and source references, independent of which checks ran locally. Unless specified, examples assume USD, exact annual 30/360 periods, no optional actions and amounts shown as positive borrower costs. For every case preserve the input terms and applicable observation evidence with the output. Correct failures in a new hypothetical calculation, leaving original records intact. Fixing source text alone cannot prove publication time. Changes affecting economics require independent Level 2 review.

| Question and required terms | Owner and expected behavior | Failure, recovery and historical limit | Regression source |
|---|---|---|---|
| Does a 100,000 two-year 6% bullet repay principal once? | Engine pays 6,000 then 106,000, with 100,000 separately identifiable | Reject a missing unit. Keep the stated unit for replay | BuilderTests |
| Do five annual equal principal payments on 100,000 at 6% conserve principal? | Engine interest falls from 6,000 to 1,200 by 1,200 each year. Total interest 18,000, balance zero | A stated 110,000 repayment schedule must fail. Supply a reconciled schedule | BuilderTests |
| Is a floating coupon known? | Engine applies a sourced 4% reset plus 2% on 200,000 for 90 Actual/360 days, giving 3,000 | Missing past fixing blocks. Supply that observation, never a later one. A future reset needs a pinned eligible curve | BuilderTests, ScenarioTests |
| Does a floor precede the spread? | At reference 2%, margin 1%, floor 4%, Builder maps reference basis to 5% and all-in basis to 4% | Keep one declared basis. Refuse inverted bounds. Retain dated steps | ReferenceBoundsAndSpreadStepTests |
| Does a short initial quarter count? | Schedule from February 15 to April 1, 2026 at 6% on 120,000 pays 920 for 46/360 and counts as one interest-only period if elected | Require a valid first regular date. Preserve it when comparing to regular periods | TermOutTests |
| Can payment move without extending interest? | Engine uses separate accrual and payment rules. With unadjusted accrual, payment roll alone adds no interest | Supply the declared calendar or stop. Use retained calendar evidence for replay | BuilderTests, EvidenceTests |
| Does 1% upfront reduce principal? | Builder charges 1,000 on 100,000 at inception. Principal stays 100,000 | Retain the fee separately. Accounting preview requires a fee election before calculating treatment | BuilderTests, ArrangementFinancialsTests |
| Is a 102 call after one year certain? | Scenarios keeps the three-year 6% bullet at 118,000. A simulated first-year call pays 108,000 including 2,000 premium | Undetermined exit-fee treatment blocks simulation. Preserve both paths. Discounting omits option value | ScenarioTests, EvidenceScenarioTests |
| Can undrawn amounts service debt? | DelayedDraw on 1,000,000 with 700,000 drawn and 200,000 cancelled leaves 100,000 expiring. Only 700,000 repays | Reject reductions using committed draws. Preserve cancellation dates for the undrawn fee. No revolving reuse | TermOutTests |
| Can a later repricing rewrite history? | Revisions keeps a three-year 100,000 bullet at 115,000 before recording. A 5% to 6% change effective after period one gives 117,000 once known | Refuse retroactive cash changes and conflicting identifiers. Ignore identical duplicates. Retain recording and effective dates | RevisionTests |
| Are EUR and USD fungible? | Obligations retains separate native totals for different definitions | Refuse cross-currency offer comparison. Save each currency with its lines. No conversion assumption | ObligationTests |
| Can a saved proposal become an actual payment? | Evidence reproduces fee-inclusive lines from retained dependencies with no postings | Reject altered evidence. Recover an intact original. Any settlement needs external confirmation through the actual book | EvidenceTests, EvidenceScenarioTests, BuilderTests |

## Development portfolio and prioritization

The baseline already offers six templates, period comparisons, dated amendments, scenario analysis, replay, discounting and an account forecast overlay. The useful question for a borrower is whether a specific funding plan can meet payments **when due**. Two plans can have identical totals and very different interim shortages. A late contribution can erase a deficit in a monthly total without covering an earlier installment.

`FinancialArrangementObligations.Ladder` produces dated signed obligations and reconciliation evidence. `AccountCashForecastEngine.OverlayArrangements` requires a verified retained forecast. `AssetLiabilityEngine.RetainedFunding` measures reserve-relative needs for a holdings and liability study. Preserve both account workflows. A planner with hypothetical borrowing and explicitly supplied cash can use the ladder directly, without creating an account, inventing a forecast or modifying either authority.

### Candidate increments

Each row is a proposal at the reviewed baseline. The middle column names the calculation owner, dependency and smallest useful scope. The last column gives an observable test and a reason to refuse or defer. Effort estimates are relative build/upkeep costs (S, M or L). Within the arrangement domain, short names refer to `FinancialArrangement*.cs` under `src/Meridian.Contracts/CashFlows/Arrangements/`. The needs are hypotheses about user value, without claims about adoption.

| # | Action, beneficiary and problem | Owner, dependency and bounded method | Acceptance, exclusion and principal tradeoff | Effort |
|---|---|---|---|---|
| 1 | Test borrower funding dates. Treasurers miss cash gaps within a bucket. | Obligations, complete borrower ladder, stated opening cash and dated contributions by currency. Deduct gross debt service after same-day funding, excluding proceeds and receipts. | A late top-up leaves the earlier shortfall and peak visible. Block incomplete sources. Daily timing cannot prove intraday liquidity. | M/S |
| 2 | Retain amendment histories. Reviewers need terms known at an earlier close. | Revisions + Evidence. Package one base, recorded changes, effective dates, cutoffs and method versions. | Replay both sides of a recording date without current terms. Reject missing links. More schema versions to support. | M/M |
| 3 | Stress funding dates. Borrowers need to know which contribution is critical. | Obligations + #1. Omit one stated contribution at a time, comparing minimum subsequent headroom. | Removing an indispensable 500 raises required cash by 500 in a binding case. Never sum independent stresses. Dependency analysis adds computation. | S/S |
| 4 | Select payment calendars. Authors cannot readily check holiday effects in the form. | Workbench and calendar source. Offer installed IDs, coverage dates and separate accrual/payment conventions. | A holiday moves payment only under the stated election. Block unavailable coverage. Requires catalog maintenance. | M/M |
| 5 | Reproduce discounted values. Reviewers need to distinguish spread changes from curve changes. | ArrangementValuationEngine + Evidence. Bind a fixed bullet to discount snapshot, as-of, cutoff, spread source, cash and version. | Reproduce 101,100 from 6,000 × .95 + 106,000 × .90. Refuse missing pins. Larger evidence package. | M/M |
| 6 | Preview month-end accruals. Controllers lack an interim carrying amount. | ArrangementAmortizedCostPreview + Accruals. Start with a fixed lender loan and approved interim yield and rounding conventions. | Split periods reconcile to coupon-date income and carrying amount. Block unresolved policy and posting. Policy upkeep is material. | L/L |
| 7 | Check amendment economics. Accountants need a quantitative change measure. | Ledger preview + Revisions. Discount original and replacement fixed cash at the original effective rate under explicit fee elections. | Unchanged terms give zero difference. Decline unresolved fee scope or automatic derecognition. Policy interpretation remains separate. | L/L |
| 8 | Show calendar drift. Operations needs to explain changed due dates. | Evidence replay + schedule kernel. Compare retained and explicitly selected calendar versions with unchanged terms. | List moved dates and cash deltas. Block gaps in either calendar. Requires two complete snapshots. | M/S |
| 9 | Trace fixing corrections. Rate analysts need to isolate a single restatement. | Scenarios + Revisions. Reprice one floater twice with sourced observation vintages and separate cutoffs. | Only dependent cash changes. Reject future knowledge and mixed curve pins. Needs observation history. | M/M |
| 10 | Validate template combinations continuously. Engineers risk divergence across consumers. | Templates + Builder + endpoint tests. Generate one accepted and one forbidden boundary per repayment descriptor. | Every declared pair has an independent cash or refusal assertion. Serialization alone fails. Fixtures grow with coverage. | S/M |
| 11 | Explain partial value before submission. Analysts can mistake calculated cash for full option value. | Statements + ArrangementValuationEngine. Show capability reasons for a callable bullet beside its preview. | Preserve redemption at maturity and flag omitted optionality. Suppress full-value claims. Requires parity with actual valuation rules. | S/S |
| 12 | Identify principal cliffs. Portfolio teams overlook simultaneous balloons. | Obligations. Drill from an existing risk concentration to principal by adjusted date, currency and loan. | Two same-date maturities reconcile to both principals. Exclude advances and unsupported FX totals. Concentration alone misses interest needs. | S/S |
| 13 | Size an affordable bullet. Borrowers want an upper balance under explicit payment limits. | Builder + #1. Search minor-unit principal on a fixed coupon, positive rate, no fees and fixed external resources. | Solution fits and one unit more fails. Reject nonmonotone funding or draws. Repeated previews cost time. | M/M |
| 14 | Compare draw delays. Project teams need to price postponed utilization. | DelayedDraw + ComparePeriods. Restate one draw within availability and rerun interest and commitment fees. | Lower drawn interest and higher undrawn fee reconcile separately. Reject commitment breaches. No behavioral forecasts. | M/S |
| 15 | Model withheld fees. Borrowers need an explicit net disbursement explanation. | EventFees + Obligations. Elect a fixed charge withheld at origination and bridge gross to net advance. | 100,000 less 1,000 yields 99,000 once, principal stays 100,000. Block financed fees. Requires a settlement convention. | M/M |
| 16 | Reprice a partial prepayment between coupons. Servicers need accrued interest on the prior balance. | Prepayments + engine walk. Require the date, accrued-interest election and remaining installment rule. | Split interest at the event and conserve principal. Reject unstated allocation or exit fees. Interactions multiply. | L/L |
| 17 | Price an explicit early exit charge. Issuers need realistic call scenarios. | Scenarios + fee schedule. State whether a fixed exit fee applies to a whole call. | At most one fee per hypothetical exit. Reject ambiguous fee timing. More interactions with rights. | M/M |
| 18 | Compare cap placement. Loan analysts confuse reference and all-in bounds. | Builder + ComparePeriods. Clone a sourced floater and vary only bound basis. | A 2% fixing, 1% spread and 4% floor show 5% versus 4%. Reject simultaneous bases. Extra UI for an existing calculation. | S/S |
| 19 | Explain mid-period accrued interest. Valuation users lack clean value after a balance change. | Accruals + engine segments. Start with one fixed-rate principal step and explicit payment lag. | Segment earnings sum to the coupon. Withhold separation on unresolved resets. Engine evidence must expose segment balances. | M/M |
| 20 | Bind identity evidence. Reviewers cannot infer provenance from a draft name. | Security Master + Evidence. Pin a supported bullet's ID and economic revision with an exact term comparison. | Detect one changed coupon and retain old identity. Reject ambiguous mappings. Requires historical lookup and access checks. | L/M |
| 21 | Reopen portable analyses on desktop. WPF reviewers need the same evidence checks. | Shared replay endpoint + WPF client. Read one user-held packet without client recalculation. | Show identical component totals and digest failure. Reject unsupported versions. Windows testing adds upkeep. | M/M |
| 22 | Prove cash conservation under partitioning. Developers need an independent check on aggregation. | Obligations tests. Compare daily lines with month, quarter and year rows over a year boundary and mixed certainty. | Exact component sums per currency at all granularities. Fail if an excluded source appears complete. Does not validate coupon pricing. | S/S |

### Ranking

Scores are engineering judgments from 1 to 5. Higher is better throughout, so ease and low upkeep reward cheaper changes. Order reflects dependencies and available inputs first. It is not an estimate of financial returns.

| Priority | Candidate | Correctness confidence | User value | Reuse across products | Downstream reach | Existing infrastructure | Ease | Low upkeep | Delivery confidence |
|---|---|---|---|---|---|---|---|---|---|
| 1 | 1 · Dated borrower funding | 5 | 5 | 5 | 5 | 5 | 4 | 5 | 5 |
| 2 | 2 · Revision evidence | 5 | 5 | 5 | 4 | 5 | 3 | 3 | 4 |
| 3 | 3 · Contribution stress | 5 | 4 | 5 | 4 | 4 | 4 | 5 | 4 |
| 4 | 5 · Valuation evidence | 4 | 5 | 4 | 5 | 4 | 3 | 3 | 4 |
| 5 | 4 · Calendar authoring | 4 | 4 | 5 | 4 | 4 | 3 | 3 | 4 |
| 6 | 6 · Interim accruals | 3 | 5 | 4 | 5 | 4 | 2 | 2 | 2 |

The current builder already limits combinations through templates, validates typed terms and delegates to one contractual engine. Adding an instrument subtype for funding would repeat the same timing logic across loans. A new expression language would require versioned evaluation, unit handling and execution controls for a calculation expressible as a dated sum. A read-only consumer of reconciled lines keeps the financial rules in one place. A single grouping and sort of n cash and funding events permits O(n log n) work without simulating empty days.

Deliver candidates 1 and 3 together for financing analysis. Treat candidates 10 and 22 as reusable test infrastructure and candidate 13 as an experiment contingent on a monotonicity proof. The next foundation is candidate 2, extending retained analysis to bind funding assumptions alongside the original definitions, calendar and curve evidence. Preserve the omission results against those same inputs. The accounting proposals in the existing opportunity register remain useful under explicit policy. W10-ARRANGE-001 stays in progress under PortfolioLedgerReview. These analytical increments cannot complete identity integration or approve a posted amendment.

## Financial contract and acceptance criteria

Use the existing shared arrangement workbench to rebuild a complete borrower ladder. Treat all selected definitions as concurrent obligations. Use the ladder's dates, calendars, rate conventions, fixing and curve admission, fee rules, PIK exclusions, projected draws and source hashes. Do not alter any agreement, settlement, draft or valuation. For each currency require a distinct nonnegative opening cash assumption on the inclusive as-of date (zero allowed). Allow optional positive incremental funding at the start of later dates through that currency's last payment. No duplicate dates. Carry unused balances and deficits forward. Subtract gross outgoing cash interest, principal and fees on their payment dates. Exclude all advances and receipts. Keep the contractual, curve and assumed-draw split. The first negative date and largest negative magnitude on this unrescued path identify the first gap and minimum extra cash needed at inception. No interest on balances, FX, intraday assurance, automatic cures, covenant tests or option exercise.

Require explicit budgets, borrower perspectives and complete sources. Reject invalid or extra currencies, dates, amounts, incomplete previews and overflow with no partial coverage. Read permissions only. Version the methodology and return assumptions and ladder evidence together. Reuse saved definitions. A caller-held study provides history without a server-side coverage store. Keep existing routes compatible.

Oracle: 100000 at 6% for two whole years, 1000 upfront, bullet. 5000 opening gives 4000 after fee, -2000 after year one and 2000 after 110000 added before year two's 106000. Extra 2000 at inception suffices. Calendar buckets cannot hide the earlier breach. Zero opening with 20000 annual principal installments at 6% for five years needs 118000 with no contributions.

For a later contribution F, removing it lowers that day's and every later closing balance by F. If m is the minimum unmodified balance on and after that date and P the original peak deficit, extra opening cash above the original requirement is max(0, F − m − P). A backward pass computes the successive minima. In the bullet example P = 2000 and m = 2000 at maturity. Omitting 110000 adds 106000 to the original requirement. Never sum these single-omission results.


## Follow-up implementation at 91c5c83011

The follow-up implements candidate 2 and the bounded parts of 4, 5 and 6. See the [study guide](../domain/financial-arrangement-builder.md#saving-and-replaying-a-study). The original matrix above describes the pre-change baseline. Recording dates select the terms for funding. Retained evidence includes all supplied amendments, calendar answers and curve snapshots. Valuation and interim interest continue to use the established financial engines. The remaining accounting decision is which policy, account roles and posting authorization apply at period close. Contractual apportionment alone cannot settle that decision. Calendar discovery still requires a catalog of installed IDs.

See the [calculation and replay API](../reference/arrangement-analysis.md) for request and response types.
