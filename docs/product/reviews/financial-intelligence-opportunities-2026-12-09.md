# Financial intelligence opportunities and selected implementation, 9 December 2026

**Status:** draft  
**Owner:** core-team  
**Reviewed:** 2026-12-09  
**Baseline:** `8a26ac6e2d0b78b9c052833d554355c8f0969646`  
**Follow-up main integrated:** `232c2e6338f30124b9357388ac4027bdfe4565e0` (skills/evaluation guidance), following `0025883a324df3a007333160bb031cc5e0793b73` (Polygon options integrity)
**Change classification:** Level 2, financially consequential read-model and explanation behavior

This dated assessment records product judgments, source inspection, the selected implementation
contract, and its bounded evidence. It does not change delivery status in the
[roadmap registry](../../roadmap/README.md), authorize a release, or certify a financial result.
Implementation and validation receipts are recorded separately in Sections 12 and 14. User demand,
task frequency, willingness to switch, and adoption have not been empirically measured.

## 1. Executive summary

The selected flagship increment is **an evidence-backed explanation of a posted accounting balance
change**, reached from the existing Accounting period comparison. An operator selects a changed
account, sees its classified contributions and unexplained portion, inspects the exact postings,
follows existing journal proof, and exports the bounded explanation. The calculation carries the
same book, basis, functional currency, dimensions, fiscal windows, and knowledge cutoff as the
comparison. It is a read-only investigation of authoritative postings.

This selection addresses a concrete question: **“What explains this change, and what still needs
investigation?”** The baseline can already compare posted activity and cumulative closing balances;
the missing product connection is from a selected variance to its financial contributors and their
evidence. An arithmetic tie must not conceal unknown classification, missing support, or a changed
source population. “Reconciles” and “independently verified” remain different claims.

The competitive review found substantial existing capability in portfolio scenarios, cash-flow
forecasts, attribution, reconciliation, audit trails, and institutional front-to-back platforms.
Meridian's proposed advantage is therefore a testable combination: a self-hosted workflow for its
target users that makes financial scope, source lineage, unsupported conclusions, and reproducibility
usable at the point of investigation. Neither the concept nor this implementation establishes a
market advantage by itself.

The strongest next directions are a scoped financial trust workflow, forward obligations joined to
usable cash, and bounded decision consequences. They share prerequisites with the selected slice:
stable financial identities, comparable populations, retained assumptions, explicit completeness,
exact amounts, and contextual evidence navigation. A universal digital twin, another general
backtesting engine, and autonomous capital optimization are poor first implementations.

## 2. Current product baseline

The [design charter](../meridian-design-document.md) describes Meridian as an operational-finance
and trading platform, with investment and fund specializations. The checked-out baseline uses
[.NET 10](../../../global.json), a browser workstation and an active WPF workstation. The seven
existing root work areas remain Trading, Portfolio, Accounting, Reporting, Strategy, Data and
Settings. Product maturity and release status belong to the charter, registry and readiness records;
the presence of a source file is evidence of implementation, not operator acceptance.

| Evidence ID | Inspected source and symbol | Established behavior at the baseline |
| --- | --- | --- |
| E1 | [Posted comparison service](../../../src/Meridian.Ui.Shared/Services/PostedPeriodComparisonService.cs), `GetAsync`, `SelectWindows`, `SelectClosingWindows`, `CompareLines` | Exact tenant/company ownership, selected book and accounting basis, fiscal windows, knowledge cutoff, dimensions, policy/currency compatibility, bracketed population reads, and natural-balance deltas. Movements and closing balances have separate semantics. |
| E2 | [Posted comparison endpoint](../../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.PeriodComparison.cs), `MapPostedPeriodComparisonEndpoints` | Authenticated read permission and book access; rejects unsupported selectors; exact decimal serialization; explicit unavailable/error responses. |
| E3 | [Accounting comparison UI](../../../src/Meridian.Ui/dashboard/src/screens/accounting-period-comparison.tsx), `AccountingPeriodComparison` | Existing contextual comparison, saved URL selectors, precise amount formatting, variance columns, export context and source-cut disclosure. At baseline, no per-row financial explanation action. |
| E4 | [Comparison contracts](../../../src/Meridian.Contracts/Ledger/PostedPeriodComparisonDtos.cs), `PostedComparisonMeasureDto`, `PostedPeriodComparisonDto` | Shared record for scope, current/prior intervals, source journal identities and population hash. This is posted accounting, not a strategy simulation. |
| E5 | [Posted amount provenance](../../../src/Meridian.Ui.Shared/Services/PostedLedgerAmountProvenanceService.cs), `GetPacketAsync`, `GetRetainedPacketAsync` | Exact journal-line identity and retained ownership; evidence scope checks; explicit missing or ambiguous support. A retained ledger record and supporting proof are distinct. |
| E6 | [Certified reporting snapshot](../../../src/Meridian.Reporting/CertifiedReportingSnapshot.cs), `ReportingSnapshotReceipt`, `CertifiedReportingSnapshot` | Frozen report inputs, deterministic content receipt, source-authority context and certification blockers. A model for later retained analytical outputs, not proof that every analysis is already retained. |
| E7 | [Report comparison](../../../src/Meridian.Reporting/ReportSnapshotDiffEngine.cs), `Diff` | Numeric and structural changes between rendered grids, with warnings for differing grids, columns and duplicate row keys. This does not explain every financial cause of a restatement. |
| E8 | [Cash ladder engine](../../../src/Meridian.Instruments/AssetOperations/PortfolioCashLadderEngine.cs), `PortfolioCashLadderInputs`, `ScenarioCatalog` | Contractual projection contributions, starting cash and capital activity; explicit assumptions, source notices and decision blockers. Its supported scenarios and limitations must be respected. |
| E9 | [Cash ladder comparison](../../../src/Meridian.Ui.Shared/Services/PortfolioCashLadderReadService.Comparison.cs), `GetCashLadderComparisonAsync` | Prior-date cash provider requirement, historical-terms capability disclosure, currency comparison and notes about current positions. It does not establish a universal historical portfolio twin. |
| E10 | [Strategy revision assessment](../../../src/Meridian.Strategies/Services/StrategyRevisionAssessmentService.cs), `GetAsync`, `AuthorityStatement` | Retained run and approval evidence attached to exact strategy versions, with unresolved attribution exposed. Reading evidence does not grant promotion or trading authority. |
| E11 | [Reconciliation root causes](../../../src/Meridian.Strategies/Services/ReconciliationRootCauseReport.cs), `Build` | Governed cause-code summaries, active case counts, recurring lineage and repeat counterparties. A new generic exception dashboard would duplicate existing foundations. |
| E12 | [Accounting comparison tests](../../../tests/Meridian.Tests/Ui/PostedPeriodComparisonTests.cs) | Existing fixtures cover fiscal interval semantics, missing baselines, normal-balance signs, exact decimals, dimensions, ownership and incompatible policy/currency. The selected slice must preserve them. |

Source references describe the declared baseline. The implementation branch may add behavior to
these files; review the baseline commit when assessing the initial gap. This review builds on
[the December 6 product review](lot-direction-product-review-2026-12-06.md), which already proposed
balance explanations, evidence navigation and native-currency liquidity. This assessment deepens
those ideas into a selected end-to-end workflow; it does not claim their discovery is new.

## 3. Evidence-backed investigative findings

These are bounded investigative passes, not a claim that every provider, instrument, report and
workflow has been audited. An extension opportunity is distinct from a confirmed defect.

| Pass | Finding and product implication | Evidence and limitation |
| --- | --- | --- |
| Accounting investigation | The comparison already establishes a financial population but leaves the operator to reconstruct a row's drivers. Add explanation at that row. | E1–E4. The selected implementation covers posted amounts, not market-value or total-return attribution. |
| Financial semantics | Period activity and cumulative balances answer different questions. A common visual label cannot erase the distinction. | E1, E3, E4, E12. Explain current-minus-prior activity separately from a prior-close-to-current-close bridge. |
| Identity and scope | Tenant, company, book, basis, dimensions and dates are product-critical inputs. A plausible total for the wrong scope is unusable. | E1, E2, E5. Carry exact selected identity into explanation and proof. |
| Source evidence | Existing journal proof can detect missing or ambiguous support. Reuse it; do not infer verification from metadata or source-type labels. | E5 and the [accounting context](../../ai/context/accounting-context.md). The new arithmetic cannot certify underlying evidence. |
| Historical reproducibility | Retained source receipts exist in reporting. Broader analysis needs stable input identities and explicit knowledge dates. | E1, E6, E9. Exporting an explanation does not automatically retain all external evidence bytes. |
| Reporting | Grid differences exist, but a difference and its contributing financial events are separate layers. | E7. A later restatement workflow needs compatible certified populations, not just matching row labels. |
| Treasury and obligations | Existing ladders and scenario assumptions provide a credible next integration seam. Supported holdings and historical terms remain material boundaries. | E8, E9. Do not silently turn current holdings into historical observations or sum currencies at an implied FX rate. |
| Strategy and research | Version-aware run evidence already exists. Improve comparability and investigation before adding another strategy workspace. | E10. Backtest evidence is not predictive certainty or execution permission. |
| Execution authority | Existing accounting endpoints can follow retained fill/order identifiers to journal records. This is an evidence relationship, not approval to send orders. | E2, `MapExecutionJournalLineageEndpoint`. Fill lookup is only as complete as retained lineage. |
| Reconciliation operations | Cause codes and recurrence already have a service. A useful extension connects a case to the precise observations and resulting financial impact. | E11. A cause code entered by a reviewer is not automatic proof of causality. |
| User experience | The existing comparison, table, deep links and evidence inspector support progressive investigation without root navigation changes. | E3, E5. Browser implementation and WPF parity are separate delivery facts; shared contracts prevent a financial fork. |
| Development economics | A narrow explanation composes mature reads and proof. A new universal simulation/state system would duplicate authority and delay usable value. | E1–E6, [ownership contract](../../documentation-ownership.md), [solo-developer workflow](../../ai/solo-developer-workflow.md). Cost estimates below are judgments. |

## 4. Competitive differentiation assessment

The following official sources were accessed on **2026-12-09**. No reliable publication/revision
date was visible in the retrieved pages; dates are **undated, accessed 2026-12-09**. Vendor claims
establish advertised/documented capabilities, not independently measured outcomes. Failure to find
a feature in these pages is not evidence that a competitor lacks it.

| Source | Documented strength | Meridian implication |
| --- | --- | --- |
| [C1: IBKR Risk Navigator](https://www.interactivebrokers.com/campus/trading-lessons/introduction-to-ibkrs-risk-navigator/) | Saved hypothetical portfolios, risk and margin metrics, scenarios and instrument drilldown. | A what-if portfolio alone is not distinctive. Evaluate a specific settlement/accounting consequence workflow. |
| [C2: Addepar Navigator](https://addepar.com/product-overview/navigator) | Portfolio projections, private-market calls/distributions, liquidity and visible assumptions. | General cash-flow forecasting is competitive territory. Focus on supported obligations and inspectable provenance for the target user. |
| [C3: Addepar Audit](https://developers.addepar.com/docs/audit) | Change histories for attributes, transactions, valuations and permissions, with application/API access. | Audit trails are established capability. Explanation evidence must go beyond a generic change log. |
| [C4: OpenGamma Validate](https://opengamma.com/validate/) | Position, margin and financing validation, statement normalization and investigation workflows. | Trust and financing validation are not novel categories. Cross-domain scope and user accessibility need validation. |
| [C5: OpenGamma Forecast](https://opengamma.com/forecast/) | Future margin and liquidity requirements under portfolio and market changes. | Broad capital optimization has strong competition and continuing model/provider maintenance. |
| [C6: Clearwater investment lifecycle](https://cwan.com/platform/investment-lifecycle/) | Connected portfolio, execution, risk, performance, multi-basis accounting and reconciliation. | Integrated breadth is not a unique promise. Meridian must prove a useful workflow for its intended segment. |
| [C7: Portfolio Performance calculation](https://help.portfolio-performance.info/en/reference/view/reports/performance/calculation/) | Opening-to-closing value bridge, gains, income, fees, taxes, FX and transfers with detail panels. | A waterfall or categorized bridge alone does not distinguish an explanation engine. |
| [C8: LEAN reality modeling](https://www.quantconnect.com/docs/v2/writing-algorithms/reality-modeling/key-concepts) | Configurable fill, fee, settlement, buying-power, option and financing assumptions. | Reuse an existing domain seam; another general simulator is a weak first investment. |
| [C9: Addepar Addison](https://addepar.com/product-overview/addison) | Advertises portfolio questions grounded in the current portfolio/view, including performance-driver questions. | A conversational explanation interface alone is not a credible differentiation claim. Validate the scoped quantitative investigation and its unresolved evidence. |
| [C10: QuantConnect reconciliation](https://www.quantconnect.com/docs/v2/writing-algorithms/live-trading/reconciliation) | Documents divergences from fee/fill models, data revisions, stale observations and execution assumptions. | The problem is credible, but research/live explanation requires retained comparable inputs and explicit model limitations. |

**Differentiation hypothesis:** an operator can move from a scoped financial difference to exact
contributions, unresolved amounts, evidence and a reproducible export inside an existing workflow,
while retaining deployment control. The product must demonstrate this advantage in task comparisons.
This review does not establish competitors' prices, deployment restrictions, total cost, or inability
to deliver equivalent functionality.

No third-party implementation is required for the selected batch. Future reuse must inspect exact
versions and obligations: [LEAN's license](https://github.com/QuantConnect/Lean/blob/master/LICENSE)
is Apache 2.0; [Strata licensing](https://strata.opengamma.io/licensing/) documents Apache 2.0 plus
additional notices and dependency terms; [Portfolio Performance's license](https://github.com/portfolio-performance/portfolio/blob/master/LICENSE)
is EPL 1.0. Product research does not authorize copying code or importing incompatible obligations.

## 5. Product opportunity portfolio and scoring method

Scores are **prioritization judgments**, not empirical demand, expected returns, probabilities, or
validated customer preferences. The portfolio is screened for a credible user task and an incremental
implementation path. Scores close together should be treated as the same priority band.

Each dimension uses 1–5: 1 weak/unestablished, 3 credible but conditional, 5 strong for the bounded
workflow. `U` is financial/operational usefulness and consequence (25%); `R` recurring task frequency
(15%); `D` differentiated workflow hypothesis (15%); `A` reuse and architectural strengthening
(20%); `F` feasibility including coverage, dependencies and maintenance (15%); `V` ability to verify
value with independent synthetic expectations (10%). Score = `5U + 3R + 3D + 4A + 3F + 2V`.
Frequency estimates refer to the proposed persona. No interview or usage dataset establishes them.

Cost bands are relative delivery judgments, not calendar commitments: **S** focused extension of an
existing read workflow; **M** several existing subsystems plus bounded persistence or UX; **L** broad
coverage, model or provider work. Retained-data analysis can have low live-provider dependency while
still depending on the quality and coverage of imported observations.

| ID | Opportunity and concrete user outcome | U/R/D/A/F/V | Score | Cost / principal prerequisite |
| --- | --- | --- | --- | --- |
| P01 | Posted balance explanation: account for a changed amount and inspect unresolved contributions. | 5/5/4/5/5/5 | 97 | S–M; existing comparison and journal proof, E1–E5. Selected. |
| P02 | Scoped financial contradictions: inspect incompatible identities, dates, quantities or bases across retained observations. | 5/5/4/5/4/5 | 94 | M; comparable populations and deterministic rules, E1/E5/E11. |
| P03 | Reconciliation-to-source investigation: reach exact source observations and return with case context intact. | 5/5/3/5/4/5 | 91 | S–M; existing case lineage and proof, E5/E11. |
| P04 | Forward obligations timeline: identify the first supported funding shortfall from dated obligations and settlements. | 5/5/4/5/3/5 | 91 | M–L; complete native-currency cash/holdings/obligations, E8/E9. |
| P05 | Independent contract verification: compare contractual schedules and amounts to independently derived expectations. | 5/4/4/5/3/5 | 88 | M–L; governed terms, conventions and comparator scope, E8. |
| P06 | Correction impact rehearsal: identify which prior results a proposed term or identity correction would change. | 5/4/5/4/3/5 | 87 | M–L; versioned terms, retained populations, isolated replay, E5/E6/E9. |
| P07 | Comparable research runs: explain differences in retained inputs, assumptions and outcomes before ranking strategies. | 4/4/4/5/4/5 | 86 | M; version/run evidence and explicit comparison rules, E10. |
| P08 | Usable-capital explanation: separate available, restricted and unsettled amounts by account and currency. | 5/5/3/4/3/5 | 84 | M; sourced restrictions and settlement state, E8/E9. |
| P09 | Bounded trade funding preview: compare one proposed action with the same baseline obligations and reserves. | 5/4/4/4/3/5 | 84 | M–L; P04/P08 and explicit trade assumptions. |
| P10 | Report restatement explanation: connect a changed report amount to changed retained records and residuals. | 4/4/4/5/3/5 | 83 | M; comparable certified snapshots and row identity, E6/E7. |
| P11 | Evidence expiry preview: identify which conclusions become unsupported when an observation ages or evidence is withdrawn. | 4/5/4/4/3/5 | 82 | M; explicit freshness/validity rules and dependencies, E5/E6. |
| P12 | Reproduction capsule: export inputs, scope and assumptions needed to reproduce one bounded investigation. | 4/4/4/4/4/5 | 82 | S–M; retained input availability and disclosure rules, E4/E6. |
| P13 | Model-input comparability gate: explain why two calculations may or may not be compared. | 4/4/3/5/3/5 | 80 | M; units, scope, dates, methods and coverage, E1/E9/E10. |
| P14 | Decision sensitivity ranking: show which assumption most changes a supported decision. | 4/4/4/4/3/5 | 79 | M; bounded scenario contract and independent expectations, E8. |
| P15 | Recurring-break investigation: connect recurring case causes to the source population and material financial exposure. | 4/4/3/4/4/5 | 79 | S–M; extend existing cause summaries, E11. |
| P16 | Durable acquisition recovery: show the last proven checkpoint and resume only missing source segments. | 4/4/3/4/4/5 | 79 | M; provider/storage evidence; [prior review](lot-direction-product-review-2026-12-06.md). |
| P17 | Execution outcome explanation: distinguish intent, acknowledgment, fills, settlement and posted accounting. | 5/4/3/4/2/5 | 78 | M–L; complete broker event coverage and retained identifiers, E2. |
| P18 | Provider disagreement consequences: show how competing retained observations change one financial conclusion. | 4/4/4/4/2/5 | 76 | M–L; comparable observation bases and scenario isolation, E5/E13 below. |
| P19 | Thesis-to-outcome record: compare a versioned investment assumption with a bounded realized result. | 4/3/4/4/3/5 | 76 | M; deliberate user capture and outcome attribution, E10. |
| P20 | Accounting-basis bridge: explain a supported difference between two independently retained accounting bases. | 4/3/3/5/3/5 | 77 | M; separate policies and traceable adjustments, E1/E4. |
| P21 | Governed first-data onboarding: import one account/instrument population with explicit mapping review. | 4/4/2/4/3/5 | 73 | M; import coverage and retained review; [prior review](lot-direction-product-review-2026-12-06.md). |
| P22 | Evidence-first analytical notebook export: give a researcher authorized, scoped inputs without duplicating financial logic. | 3/4/3/4/3/5 | 71 | M; stable read APIs and export scope, E2/E6. |
| P23 | Point-in-time research universe evidence: disclose missing delistings, revisions and observation coverage. | 4/3/3/4/2/5 | 70 | L; historical provider coverage and retained universe identity; [charter](../meridian-design-document.md). |
| P24 | Permission and readiness explanation: explain which prerequisite blocks a specific proposed action. | 4/4/2/4/2/5 | 70 | M; authoritative policy outcomes, E2/E10. |
| P25 | Close blocker prioritization: open the exact evidence or action responsible for a blocked close task. | 3/4/2/4/4/5 | 71 | S–M; existing close/read workflow; [accounting context](../../ai/context/accounting-context.md). |

E13 for P18 is the [accounting context](../../ai/context/accounting-context.md): raw-price provenance,
bounded calendar/session completeness, and refusal to promote unverified market observations into
accounting authority. Provider adapters were not comprehensively re-audited in this assessment.
P18 is a proposed cross-domain use of retained disagreements, not a claim of a newly verified adapter defect.

## 6. Priorities, rationale and requested rankings

### Why the ten leading opportunities score highly

1. **P01, 97 — posted balance explanation.** A changed balance is a recurring close/investigation
   question, and an unsupported explanation can affect reporting or corrections. Competition is
   strong, so differentiation is the scoped proof-and-residual workflow, not attribution itself.
   Switching cost is low because the user starts in the existing comparison. Coverage is limited to
   posted records; no live provider is required. Maintenance is bounded by grouping retained activity
   declarations without inferring economic truth. Synthetic postings establish exact expected results. E1–E5 make architectural reuse unusually
   strong. The score falls if users still need extensive manual lookup after opening the explanation.
2. **P02, 94 — scoped contradictions.** Identity, currency and timing mistakes can propagate across
   daily operations. Existing reconciliation products reduce novelty, but precise conflicts across
   Meridian's shared domains are a credible extension. A read-only case has low switching cost.
   Coverage must establish comparability; provider differences can be legitimate. Rule maintenance
   and false-positive investigation prevent a feasibility score of 5. Seeded contradictions and
   legitimate differences give strong independent tests. Reuse E1/E5/E11 rather than creating another
   case store. Reject rules that cannot name the conflict and a practical resolution path.
3. **P03, 91 — source investigation.** Operators repeatedly navigate from a discrepancy to records;
   mistakes or lost scope can cause an incorrect resolution. Competitors have established workflows,
   hence the lower differentiation score. The existing case and proof interfaces lower adoption and
   maintenance cost. Required coverage is stable retained source identity, not a new live feed.
   Synthetic missing/deleted/foreign-source cases demonstrate value. E5/E11 support implementation.
   A useful test is whether the operator reaches the exact observation and returns without re-keying scope.
4. **P04, 91 — obligations timeline.** Funding timing can matter every trading day, with serious
   consequences even when portfolio value is positive. Competitors forecast liquidity; the hypothesis
   is a transparent union of supported obligations and account state. Trying a read-only timeline is
   easier than replacing a treasury system. Cash, restrictions, positions, settlements and calendars
   must be complete. Provider freshness and instrument maintenance lower feasibility. Independent dated
   cash examples are strong demonstrations. E8/E9 provide reuse, but their existing limitations must
   remain explicit. A shortfall claim is blocked when required populations are unknown.
5. **P05, 88 — contract verification.** Wrong schedules and conventions can misstate income, prices
   and obligations. Review frequency varies by instrument intake and changes. Independent libraries
   and vendor validations already exist. A contextual comparison has modest switching cost; adoption
   depends on mapping coverage and clear unsupported statuses. Terms and calendar dependencies are
   substantial, and maintaining an independent derivation is costly. Hand-calculated coupon, stub and
   settlement cases are strong evidence. Reuse canonical terms and E8; do not pass the same derived
   cash flows to two engines and call the result independent.
6. **P06, 87 — correction rehearsal.** Corrections are less frequent than daily reads but can affect
   many downstream results. The distinctive hypothesis is seeing consequences before a governed change.
   Side-by-side rehearsal lowers switching cost; broad history requirements raise delivery cost.
   Historical versions, immutable populations and deterministic replay are required. Dependencies are
   mainly retained data; maintaining cross-domain impact mappings is significant. Seeded term changes
   have exact expected effects. E5/E6/E9 provide partial foundations. Never apply a rehearsal to the
   authoritative book, and do not call an untraced downstream result unaffected.
7. **P07, 86 — comparable research.** Comparing strategies is recurrent, and misleading assumptions
   can cause poor promotion decisions. Backtesting platforms are mature. Differentiation requires
   concrete input and evidence differences, not another performance table. Existing run context lowers
   switching cost. Required coverage includes artifact, dataset, parameters and execution assumptions;
   live feeds are unnecessary for retained runs. Maintenance follows runtime/model changes. Controlled
   runs can expose a known changed assumption. E10 is a strong seam. Predictive skill remains unproven
   even when all replay checks pass.
8. **P08, 84 — usable capital.** Cash availability matters frequently and can be financially severe.
   Broker and treasury tools already address it, limiting differentiation. A native-currency read
   can complement current systems with low migration cost. Restrictions, settlement receipts and
   observation age are indispensable; incomplete provider coverage and changing financing terms
   lower feasibility. Synthetic restricted/unsettled examples are decisive. E8/E9 offer partial reuse.
   Total cash or NAV must never be relabeled spendable capital without the required evidence.
9. **P09, 84 — bounded funding preview.** The user asks whether one contemplated action creates a
   shortfall. The consequence is meaningful, while frequency depends on trading activity. Established
   what-if tools reduce novelty. An isolated preview is easy to try; modeling all asset classes is not.
   Inputs include trade/settlement assumptions and P04/P08 populations. Broker-specific fees or margin
   create maintenance and external dependencies. A fixed-price, single-currency synthetic trade gives
   an independent proof. Reuse the obligations baseline; prohibit posting or order dispatch from the
   calculation. Expand only after users can explain the assumptions and constraint.
10. **P10, 83 — restatement explanation.** Less frequent than daily cash review, but consequential
    for financial reporting. Institutional products offer sophisticated reporting. The hypothesis is
    navigating one changed line through compatible frozen populations and explicit residuals. Existing
    reporting context lowers switching cost; old snapshot coverage limits usefulness. Live feeds are
    unnecessary if inputs are retained. Row mapping, basis and snapshot-version maintenance justify
    medium cost. Synthetic prior/revised artifacts can establish expected differences. E6/E7 are strong
    foundations, but numeric grid differences do not establish economic causation.

### Rationale for capabilities prominent in the other rankings

These opportunities rank highly under a particular lens while scoring below the aggregate leaders.
The rationales apply the same qualitative factors and evidence boundaries as the top ten. Scores
remain prioritization judgments rather than empirical demand estimates.

**P11, 82 — evidence expiry preview.** Observation refreshes are assumed frequent, and expired
support can undermine financially consequential conclusions. Existing audit and validation offerings
(C3/C4) make novelty conditional. Contextual warnings have low switching cost, but require dependencies
between conclusions and evidence, observation dates and governed validity rules. Dependency on live
providers is low for retained evidence; maintaining expiry policies and downstream mappings is
substantial. Synthetic withdrawal and expiry cases can establish exactly which conclusions become
unsupported. E5/E6 provide reuse. The 82 score reflects strong expected frequency and testability,
tempered by incomplete dependency coverage and maintenance.

**P12, 82 — reproducible investigation export.** Investigation handoffs recur, and irreproducible
results can obstruct review or prompt incorrect corrections. Existing accounting and audit
capabilities (C3/C6) limit novelty claims. An export fits the current workflow with low switching cost.
It requires retained inputs, exact scope, versions and authorized evidence access; live feeds are
unnecessary when that population is complete. Format evolution and disclosure rules create continuing
maintenance. An independent reviewer can reconstruct synthetic totals from the package. E4/E6 provide
reuse. The 82 score rewards feasibility and testability while recognizing indirect financial benefit
and conditional input coverage.

**P13, 80 — model-input comparability gate.** Comparisons recur in research and financial review;
incompatible units, dates or policies can mislead decisions despite plausible totals. Existing
scenario and modeling products (C1/C8) mean a comparison gate needs a concrete workflow advantage.
Contextual checks have low switching cost, but require metadata completeness across participating
models. Retained comparisons need few live provider calls; rule maintenance grows with models and
conventions. Synthetic equivalent and deliberately incompatible inputs give independent acceptance
expectations. E1/E9/E10 make architectural reuse particularly strong. The 80 score reflects that
strength, offset by compatibility maintenance and an unproven differentiation hypothesis.

**P14, 79 — decision sensitivity ranking.** Assumption testing supports repeated portfolio decisions,
with consequences depending on whether an assumption changes the chosen action. C1/C2/C5 already
document scenario capabilities. A contextual comparison is easy to try, but needs a complete supported
baseline, explicit variable ranges and comparable outputs. Provider dependence rises when fees,
financing or market inputs must refresh; each model adds maintenance. A synthetic change in one
variable can establish an independently expected financial difference. E8 provides a reusable
projection seam. The 79 score rewards useful, testable decision support but falls below the leaders
because coverage and model maintenance remain substantial.

**P15, 79 — recurring-break investigation.** Recurring breaks can consume repeated investigation
effort and conceal material exposures. Existing validation workflows (C4) limit differentiation.
Extending current cases has low switching cost and modest dependency on live providers, provided
case identity, declared causes and source amounts are retained. Taxonomy changes and unreliable cause
labels require maintenance; recurrence does not prove a common economic cause. Synthetic repeated
cases can verify grouping, material amounts and source navigation without duplicate processing. E11
already supplies recurrence summaries. The 79 score reflects fast reuse and testability, with lower
novelty and additional work needed to join cases to financial exposure.

**P17, 78 — execution outcome explanation.** Questions about execution state are assumed frequent
for active traders, and confusing acknowledgments, fills, settlement and posting can have severe
consequences. Competition from integrated platforms (C6) limits differentiation. A read-only timeline
lowers switching cost, but trustworthy adoption requires complete identifiers, status history and
correction coverage. Different broker semantics create substantial external dependency and continuing
maintenance. Synthetic partial fills, cancellations and late corrections can establish supported
state expectations independently. E2 provides a lineage seam. The 78 score retains high usefulness
and testability, while feasibility is only 2 because incomplete counterparty evidence can invalidate
the explanation.

**P18, 76 — provider disagreement consequences.** Provider disagreements can recur when retained
observations are reconciled, but severity depends on whether they change a financial conclusion.
Existing validation offerings (C4) make differentiation a hypothesis about consequences. A preview
connected to retained evidence has low switching cost. It requires matched instrument identity,
price basis, dates and coverage; provider semantics and refresh availability remain external
dependencies, with substantial adapter maintenance. Synthetic alternative prices can produce
independently known valuation differences. E5/E13 supply partial foundations. The 76 score reflects
promising differentiation and testability, limited by high coverage burden and feasibility 2.

**P19, 76 — thesis-to-outcome record.** Thesis review may improve later decisions, but depends on
users recording assumptions and revisiting outcomes; expected frequency is lower than daily
operations. Existing investment and research workflows (C6/C8) make differentiation unproven.
Deliberate capture creates more switching effort than a read-only investigation. Evidence must
include dated thesis versions, assumptions and attributable outcomes. Retained results reduce
dependency on live providers, while source coverage and attribution rules add maintenance. Synthetic
original and realized records can test faithful comparison without establishing causation. E10
offers reusable version evidence. The 76 score reflects platform potential, discounted for adoption
friction, conditional frequency and incomplete attribution.

**P25, 71 — close blocker prioritization.** Close blockers recur, and missed reviews can affect
reporting, but navigation prioritization creates indirect financial value. C6 documents established
accounting integration, so novelty remains weak. Existing close context keeps switching cost and
dependency on live providers low. Useful ranking requires reliable blocker states, ownership,
materiality and evidence links; changing workflows and stale links still need maintenance. Synthetic
blocked tasks can verify the correct next action and permission boundary. Existing accounting
guidance provides a practical path. The 71 score favors a fast, testable increment but assigns
usefulness 3 and differentiation 2 because it improves an established workflow.

### Nine requested rankings

Entries are ordered within each row. These are different views of the same portfolio; “most
differentiated” means strongest hypotheses within Meridian's portfolio, not proven market novelty.

| Lens | Ordered opportunities |
| --- | --- |
| Ten highest-value | P01 balance explanation; P02 scoped contradictions; P03 source investigation; P04 obligations; P05 contract verification; P06 correction rehearsal; P07 comparable research; P08 usable capital; P09 funding preview; P10 restatement explanation. |
| Ten most differentiated | P06 correction rehearsal; P02 scoped contradictions; P18 disagreement consequences; P11 evidence expiry; P12 reproduction capsule; P09 funding preview; P05 contract verification; P19 thesis-to-outcome; P14 sensitivity; P10 restatement explanation. |
| Five fastest meaningful increments | P01 balance explanation; P03 source investigation; P15 recurring-break drilldown; P25 close blocker navigation; P12 bounded export. These rankings assume the cited existing read seams remain usable. |
| Five strongest uses of existing infrastructure | P01 comparison/proof; P03 case/proof; P07 retained run/version evidence; P10 certified snapshots/diff; P04 contractual projections/cash ladder. |
| Five strongest decision improvements | P09 funding preview; P04 obligations; P08 usable capital; P07 comparable research; P14 sensitivity ranking. |
| Five strongest mistake-prevention candidates | P02 contradictions; P05 independent contracts; P08 usable capital; P13 comparability gates; P17 execution-state explanation. |
| Five strongest unconventional concepts | P06 correction rehearsal; P11 evidence expiry preview; P14 assumption sensitivity ranking; P18 consequences of competing observations; P12 reproduction capsule. |
| Five greatest long-term platform contributions | P12 reproducible evidence inputs; P02 shared comparable observations; P06 correction impact lineage; P13 model comparability; P19 decision-to-outcome continuity. |
| Three flagship candidates | Financial Explanation Engine (P01/P10); bounded Financial Decision Laboratory (P04/P08/P09); Financial Trust Workbench with contradiction investigation (P02/P03/P05). |

## 7. Flagship concepts and product hypotheses

### Flagship 1: Financial Explanation Engine

- **Target user and problem:** an investment operator, accountant or small-team portfolio manager
  investigating a changed financial amount. Current comparison shows the difference but requires
  manual reconstruction of its contributing records (E1–E4).
- **Primary workflow:** select the account and comparable periods, inspect classified contributions,
  retain the unexplained portion, open posting evidence, export the explanation, and take a separately
  governed next action if a correction is needed.
- **Why an existing product may be insufficient for this target user:** C6/C7 show that attribution
  already exists. The testable gap is whether the user's present toolchain combines their specific
  scoped records and evidence with less manual assembly. This is an inference to validate, not a
  claim that competing products lack explanation.
- **Why Meridian is positioned:** E1–E5 already provide source populations, scope, exact decimals,
  comparison context and proof. The increment combines them without a new financial state store.
- **Minimum demonstration:** the synthetic USD 1,000 + 100 + 20 case in Section 13, including missing
  classification, evidence disclosure, a population-change refusal and an export.
- **Longer vision:** supported income, financing, valuation and restatement bridges that share retained
  identities and expose residuals. Different measures keep their own financial semantics.
- **Adoption barriers:** incomplete metadata, poor source coverage, confusing normal-balance signs,
  and users mistaking an arithmetic reconciliation for verified economics.
- **Evidence for or against:** observed completion of seeded investigations; correct identification
  of unknown amounts; independent reconstruction from exports; measured manual joins and task time
  against the user's current workflow. Failure to distinguish incomplete evidence falsifies the UX
  hypothesis even if the arithmetic is correct.

### Flagship 2: Bounded Financial Decision Laboratory

- **Target user and problem:** a portfolio manager or treasury operator asking whether a contemplated
  purchase can settle while meeting known obligations and a chosen cash reserve.
- **Primary workflow:** select one retained account baseline, inspect coverage, enter a supported
  hypothetical trade, compare dated cash consequences, inspect the binding constraint, and retain
  assumptions. Execution stays in the existing governed workflow.
- **Existing alternatives:** C1/C2/C5 already support scenario or liquidity analysis. The hypothesis
  is that Meridian can expose the relevant accounting, restriction and settlement evidence in the
  user's existing context. Product comparison must establish the advantage.
- **Meridian fit:** E8/E9 provide projections and explicit scenario boundaries; E1/E5 provide scoped
  posted state and evidence. Complete restriction and settlement populations remain prerequisites.
- **Minimum demonstration:** USD 100,000 starting cash, USD 30,000 restricted, USD 80,000 purchase
  settling day 1, USD 2,000 receipt day 2 and USD 60,000 sale settling day 3. Independently calculated
  unrestricted balances are 70,000, -10,000, -8,000 and 52,000 under stated assumptions.
- **Longer vision:** carefully supported financing, reinvestment and liability scenarios, with
  sensitivity and evidence differences. A scenario is never a booking or an order.
- **Adoption barriers:** coverage, user confidence in dates, changing provider terms and the effort
  of maintaining assumptions. Do not replace unknown restrictions with zero.
- **Validation evidence:** users identify the first shortfall date, amount and driving obligations;
  missing-source fixtures block conclusions; counterfactual runs leave every authoritative record
  unchanged. No monetary savings can be inferred from this synthetic example.

### Flagship 3: Financial Trust Workbench with contradiction investigation

- **Target user and problem:** an operator resolving incompatible financial observations before
  using them in a report, model or decision.
- **Primary workflow:** open a scoped conflict, compare the two records' identity, dates, currency,
  basis and coverage; inspect a deterministic rule and materiality; follow source evidence; route any
  correction through its existing authority.
- **Existing alternatives:** C3/C4/C6 establish audit, reconciliation and verification competition.
  The hypothesis is a low-friction cross-domain investigation with transparent unsupported states,
  not a unique invention of financial validation.
- **Meridian fit:** canonical financial contracts, E5 proof, E11 cases and the comparison boundaries
  in E1 can be combined. New generic anomaly infrastructure is unnecessary for initial rules.
- **Minimum demonstration:** detect wrong instrument identity, functional currency and as-of date in
  synthetic records, while accepting legitimate differences in basis and timing. Show the evidence
  required to resolve each result.
- **Longer vision:** independent contractual checks, correction rehearsal and impact-aware case
  prioritization. Findings retain uncertainty until a qualified resolution exists.
- **Adoption barriers:** false positives, alert fatigue, incomplete data, and expectations that a
  discrepancy identifies which party is wrong automatically.
- **Validation evidence:** seeded fault detection and false-positive results on deliberately valid
  differences; observed investigation time; ability to distinguish a confirmed rule violation from
  an unresolved comparison. Agreement between engines alone is insufficient.

### Disposition of the other illustrative candidates

| Candidate | Decision |
| --- | --- |
| Financial Digital Twin | Use a bounded versioned snapshot within a demonstrated workflow. Defer a universal financial replica until source coverage and historical reconstruction are proven. |
| Capital Efficiency Workbench | First establish P08 usable capital and P04 obligations. Broad optimization needs maintained counterparty models and constraints. |
| Investment Decision Lifecycle Intelligence | Retain P19 as a later hypothesis built on E10; adoption requires users to record assumptions and revisit outcomes. |
| Forward Financial Obligations Intelligence | High-value P04 and a prerequisite for the bounded laboratory; not selected while broader source coverage is unresolved. |
| Original capability | Correction rehearsal and evidence-expiry preview are credible discovery candidates, but their dependency footprint makes P01 the stronger first delivery. |

Reject a generic financial chatbot without a bounded correctness contract, universal real-time
coverage claims, autonomous cross-broker optimization, a second accounting/Security Master system,
and visually novel dashboards without a consequential user task. Reject any proposal whose value
depends on guessing unavailable amounts or whose minimum demonstration cannot establish an expected result.

## 8. Selected implementation batch

Implement P01 as one vertical slice: **select a posted account variance → explain its contributors →
inspect the source postings and existing proof → export the bounded result**. This joins authoritative
ledger populations, shared financial contracts, FinancialOperations calculation, browser comparison,
canonical instrument identity and evidence navigation.

The batch serves both existing comparison measures. For movements, it explains the difference in
account activity between the selected intervals. For closing balances, it bridges the prior
cumulative balance to the current cumulative balance. Common historical postings cancel when
appropriate; they are not new current-period income. The same scope, policy and cutoff apply throughout.

Selection favors frequent financial investigation, serious consequences of misleading explanations,
an independently demonstrable result, and strong reuse. Its advantage over a broad simulator is that
the required source population and entry point already exist. Active overlap must be recorded in the
PR against the exact heads inspected; this assessment does not treat open proposals as merged behavior.

## 9. Product design and supported user workflow

| Workflow element | Required behavior |
| --- | --- |
| Objective | Explain a selected posted account change and identify what remains unsupported. |
| Inputs/configuration | Existing book, period, optional completed baseline, accounting basis, functional currency, dimensions and as-of cutoff. No live-provider credentials are required for synthetic acceptance. |
| Financial assumptions | Natural-balance convention; posted-source population only; explicit activity-versus-closing measure; grouping by retained nonblank `ActivityType`. No inferred economic cause from descriptions. |
| Existing evidence | Posted journal and line identities, canonical security identity where retained, source metadata, period membership and evidence references. |
| Analysis | Validate selected population and row identity; derive signed contributions; group declared activity classifications; retain unknown contribution and arithmetic residual separately. |
| Result | Prior/current amount, total change, declared categories, unclassified contribution/count, arithmetic residual, evidence status and precise scope. |
| Interpretation | Distinguish source facts, derived arithmetic, classification and independently inspected evidence. Arithmetic reconciliation is not verification. |
| Drilldown | Select a contributor, inspect posting details, open its existing journal/proof route, and return to the comparison context. |
| Export | Include exact amounts, selected row/scope, fiscal windows, cutoff, population identity, contributors and limitations. Export does not certify or post a result. |
| Next action | Investigate unknown classification, inspect missing support, refresh a changed population, or use an existing governed correction workflow. |
| Errors | Preserve unavailable, incompatible, permission-denied, stale-population and calculation-failure outcomes. Never replace them with an empty successful explanation. |
| Interaction | Use existing tables, status text and controls; maintain keyboard focus, accessible names and visible non-color-only statuses. No new root navigation or application workspace. |

Loading and retry must retain the requested scope. Changing book, period, measure, baseline,
dimensions or cutoff clears the old explanation. A late response from an old request cannot populate
the new context. Partial classifications remain visible even when unknown contributions offset to zero.
Unsupported explanation payloads should leave the original comparison readable and explain the limit.

## 10. Architecture decisions

| Decision | Rationale and boundary |
| --- | --- |
| Reuse `PostedPeriodComparisonService` source admission | Avoid independently querying a different population for the explanation. Preserve its ownership, fiscal, basis, policy, currency and cutoff rules. |
| Place financial explanation in FinancialOperations | Keep deterministic financial aggregation and classification outside browser code; expose additive shared DTOs through the existing read seam. |
| Bind to selected account and expected population fingerprint | A stale displayed comparison must not silently receive an explanation of newer postings. Require an explicit refresh if source identity changes. |
| Preserve journal/line and canonical security identities | Symbol and description are presentation fields, not sufficient financial identity. No competing Security Master or text-based causal inference. |
| Reuse the ledger's normal-balance calculation | Asset/expense and liability/equity/revenue signs follow the same authoritative financial convention as comparison. |
| Keep classification and evidence separate | A retained nonblank `ActivityType` is a source declaration used for grouping, not a validated economic taxonomy. Evidence references and arithmetic equality do not independently verify economics. |
| Use existing journal proof navigation | Reuse Number Passport and amount-provenance services; do not build a second evidence authority. |
| No new persistent financial store, migration or external dependency | The slice is a read projection of existing records. Later retained analyses must follow existing snapshot/evidence contracts if justified. |
| Shared contract, browser implementation | Both UI lanes can consume shared behavior. WPF feature parity is a separate follow-up unless implemented and validated explicitly. |

## 11. Financial correctness requirements

The invariant is **current amount − prior amount = sum of included signed contributions + arithmetic
residual**. Classified and unclassified contributions must remain separable. A zero arithmetic
residual means the included population ties; it does not establish complete external evidence,
correct classification, correct original economics, or independent verification.

- Preserve account normal-balance direction, decimal precision, explicit currency and unit. Display
  rounding must not alter underlying exact amounts or export values.
- Preserve tenant, company, book, account, dimensions, canonical security identity, basis and policy.
  Do not merge two instruments because they share a symbol or displayed account label.
- Respect effective dates, posting-period membership and recorded/knowledge cutoff as distinct facts.
  A later observation must not leak into an earlier supported cut.
- Common cumulative postings cancel in closing-balance comparisons. Activity compares the selected
  interval populations; it does not imply a beginning cash balance or projected obligation.
- Unknown classification is visible with a count and gross contributions even when its net is zero.
  Missing evidence is separately visible and cannot be cured by a declared category label.
- Reject or explicitly withhold duplicate/conflicting identities, changing populations, unsupported
  policies, mismatched currencies, absent baselines and invalid selected rows.
- Keep market values, accounting carrying values and posted account activity distinct. This slice
  does not calculate NAV, total return, predictive risk, spendable capital or economic causality.
- Reads, exports and recommendations must not post journals, approve corrections, mutate lots,
  place orders, transfer money or bypass existing permissions.
- Equivalent supported inputs must produce equivalent financial results and source identity.
  A changed retained assumption or source population must be distinguishable in provenance.

In the additive explanation contract, `Ready` describes arithmetic and retained activity
classification only. `EvidenceVerification` remains `NotPerformed`. `MissingEvidenceCount` counts
contributing entries with no applicable retained evidence references; it does not check whether a referenced
artifact exists, is accessible, is current or proves the economics. Those questions stay with journal
proof. Counts describe the change's contributors, excluding unchanged inherited lines that cancel;
they are not a certification of every record supporting the current balance.

## 12. Implementation results

Source inspection during this branch confirms the new
[explanation engine](../../../src/Meridian.FinancialOperations/Ledger/PostedBalanceExplanationEngine.cs),
[source binding](../../../src/Meridian.FinancialOperations/Ledger/PostedBalanceExplanationEngine.Sources.cs),
[shared account identity](../../../src/Meridian.FinancialOperations/Ledger/PostedComparisonAccountIdentity.cs)
and [additive explanation DTOs](../../../src/Meridian.Contracts/Ledger/PostedBalanceExplanationDtos.cs).
The [engine scenarios](../../../tests/Meridian.Tests/Ui/PostedBalanceExplanationEngineTests.cs) and
[service scenarios](../../../tests/Meridian.Tests/Ui/PostedBalanceExplanationServiceTests.cs) include
the core residual/unknown case and equal-amount changed-provenance refusal. This paragraph records
source inspection only; execution evidence and the final user workflow belong to the receipt below.

The implementation branch is `codex/financial-intelligence-workflow`, based on the baseline above.
[Draft PR #4102](https://github.com/rodoHasArrived/Meridian-main/pull/4102) contains the implementation,
subsequent corrections and current hosted receipts. Its first published head was
`1460f7a230eae54705edb4ec381e047221cd0e8e`; its file tree matched the locally validated commit
`082004b6de47b066dfe139edc5349bee2cb9f132` exactly. The shell had no push credentials, so the connected
GitHub integration published the same tree after the normal tracked pre-push hook passed. All 56
uploaded file hashes and the complete tree were verified. The review stays in draft and does not
promote roadmap acceptance or release status.

| Implemented surface | Result and boundary |
| --- | --- |
| Shared financial contracts | Additive explanation, contributor, driver and verification DTOs; optional canonical `SecurityId` on retained account projections. Existing comparison callers remain supported. |
| FinancialOperations | Deterministic explanation from the already admitted raw and projected journal populations, including normal-balance signs, inherited-line cancellation, exact decimal amounts, classification gaps and a separate residual. Rejects conflicting identities, invalid source scope, unbalanced journals and overflow. |
| Shared comparison service | Optional paired `explainAccountKey` and `expectedPopulationHash` selectors. Population fingerprint v2 includes retained provenance, so equal-amount source changes invalidate a stale displayed explanation. No independent financial query or write path is added. |
| Existing authorized HTTP route | The period-comparison endpoint retains tenant/company/book access checks and exact decimal JSON. Unsupported selectors, malformed requests and unavailable populations remain explicit. |
| Browser Accounting workflow | An **Explain change** action opens the contextual panel, with bridge, source-declared driver groups, contributor inspection, existing journal navigation, complete JSON export, keyboard focus and stale-population recovery. Both existing comparison measures are supported. |
| Adjacent posted trial-balance detail | Explicitly labels selected-period movement, excludes opening balances and respects normal debit/credit direction. A negative cash movement is not labeled a payable; the cumulative closing amount remains in its comparison. |
| Response admission | The browser checks returned scope, original account identity, entry identities, counts and exact-decimal consistency before display. It does not substitute its own financial result or claim independent verification. |
| Export | Receipt schema `meridian.posted-balance-explanation-receipt`, version 1, retains the request, complete supported response and evidence limitations. A screen filter does not truncate the exported population. |
| Regression and acceptance sources | Engine, service and real-route HTTP fixtures; exact-decimal API admission tests; component workflow tests; a reproducible full-browser synthetic HTTP-edge workflow. Execution status is separate in Section 14. |
| Documentation | This 25-opportunity assessment, the [domain contract](../../domain/posted-balance-explanation.md), [operator procedure](../../operators/posted-balance-explanations.md), source READMEs and reviewed fingerprints. |

The engine version is `posted-balance-explanation-v2`. The maximum supported explanation contains
2,000 contributing entries; excess scope returns unavailable without a partial numeric result.
There is no new database, migration, package dependency, accounting model, Security Master, live
provider call, root navigation area or WPF presentation. The shared service is available for a later
WPF workflow, but this branch does not claim WPF feature parity.

A separate AI review identified three response-admission weaknesses: contradictory arithmetic or
classification, insufficient binding to legacy/original account identity, and duplicate or wrong-side
entry identities. All three were corrected and received regression fixtures. Static re-review found
the reported issues resolved. This review is not independent human approval or a substitute for
hosted compilation and financial test execution.

## 13. Synthetic end-to-end demonstration

**All accounts, postings, amounts and sources in this demonstration are synthetic.** It is a
development fixture and an independently calculated expected result, not a customer outcome.

### Integrated workflow: explain the change in an investment cash account

The endpoint and browser fixtures also use a larger synthetic investment example. Prior closing
cash is **USD 100,000**. A coupon adds **2,500**, a security sale settlement adds **40,000**, a
security purchase settlement uses **70,000**, custody fees use **150**, and an unclassified receipt
adds **350**. Every journal has a balancing contra entry. The selected cash row remains one book,
financial account, functional currency and accounting basis; related security postings retain their
own canonical instrument identities.

The independently worked bridge is `100,000 + 2,500 + 40,000 - 70,000 - 150 + 350 = 72,700`.
Classified change is **-27,650**, unclassified change **350**, total change **-27,300**, and residual
**0**. There are five contributing cash postings, four with activity labels and one without a
retained source reference. The common opening posting cancels from the change. These are fixture
counts, not measured user-efficiency improvements.

The user opens the existing Trial balance closing comparison, selects **Explain change** for Cash,
checks the bridge, filters the sale contributor, inspects its retained source reference and opens
the existing journal. The complete JSON receipt preserves all five contributors even after a
screen filter. A changed source population requires refreshing the comparison. The useful insight
is that the booked cash reduction is predominantly the purchase settlement, while the **USD 350**
receipt still requires investigation. It must not be relabeled as verified income or available cash.

The [operator procedure](../../operators/posted-balance-explanations.md) contains the full worked
example. Automated execution results are recorded in Section 14; the browser uses synthetic HTTP
responses while the endpoint tests exercise the real host route and calculation with an in-memory
journal store. Neither constitutes a connected customer deployment.

### Core investigation: cash increased, but the explanation is incomplete

The operator sees a USD cash account rise from **1,000 to 1,120** between completed comparison
cuts and needs to determine whether the full increase is supported as income before using the
explanation in a close review. One book, entity, financial account, currency and accounting basis
are selected. Every synthetic journal has a balancing contra entry.

| Posting | Cash effect | Contra entry | Retained classification/evidence assumption |
| --- | ---: | --- | --- |
| Opening funded state | +1,000 | Credit capital 1,000 | Present in both cumulative populations; not a new income contribution. |
| Declared income receipt | +100 | Credit income 100 | Retained `ActivityType = CouponIncome`, with a support reference. The category is a source assertion; a reference alone does not mean verified evidence. |
| Receipt requiring investigation | +20 | Credit suspense 20 | Missing `ActivityType` and missing supporting evidence. The posting remains an authoritative posted fact. |

Independent arithmetic: `1,000 + 100 + 20 = 1,120`; total change `120`; classified change `100`;
unclassified change `20`; arithmetic residual `120 − 100 − 20 = 0`. The result reconciles
arithmetically but remains **incomplete as an explanation**. The operator must not call the full
USD 120 income merely because cash increased. Selecting the USD 20 contributor identifies the
posting to investigate through the existing proof route. Independent verification remains
`NotPerformed`, including when retained references are present. The source does not infer a category
from description text or turn a nonblank activity declaration into independently validated economics.

Supported workflow: open the existing closing-balance comparison; choose the cash row's explanation;
inspect classified and unknown amounts; open contributor details and journal proof; export the result
with scope, cutoff and source identity. Refresh after a source change instead of silently explaining
a new population. No authoritative record changes during any step.

### Adversarial and complementary examples

| Case | Independent expectation |
| --- | --- |
| Unknown +20 and unknown -20 | Net unknown amount is zero; two unknown contributions remain. Explanation stays incomplete. |
| Known source, absent support | Classification can be complete while evidence remains unverified/missing. No verified badge. |
| Liability increases from 50 to 80 through credits | Natural-balance change is +30, not -30. |
| Prior revenue movement 150, current movement 200 | Revenue activity change is +50. It is not a cash balance or a cash receipt by itself. |
| Prior expense movement 30, current movement 50 | Expense activity change is +20. Do not combine it with the revenue account's normal-balance delta as an unexplained total-return measure. |
| Amount 9,007,199,254,740,993.01 and additional 0.02 | Exact result 9,007,199,254,740,993.03 survives the explanation response/export and exact amount-proof values; this does not establish exact rendering in the inherited numeric journal grid. |
| Same symbol, different canonical instruments or dimensions | Contributions retain separate identities; no accidental cross-instrument explanation. |
| Source changes after the comparison is displayed | Expected population guard refuses the stale explanation; user refreshes and sees the new identity. |

The conventional workflow is to export current/prior balances, export relevant journals, match the
scope and period, group source records, calculate a bridge, investigate unsupported entries, and
retain the result. Meridian's intended improvement is to combine these steps around the selected
account. **No time saving, monetary saving, step reduction or adoption metric has been measured.**
Measure manual joins, copied amounts, reconstruction time, unknown-item detection and reproduction
accuracy during operator acceptance. The fixture itself establishes arithmetic expectations only.

## 14. Validation results and product acceptance

### Local development evidence

| Check | Observed result |
| --- | --- |
| Release compilation of `Meridian.Contracts` and `Meridian.FinancialOperations` | Passed, including the new contracts and engine. Existing warnings remain; this is not a full host build. |
| Six focused browser and design-system suites | 154 tests passed: API admission 40, explanation component 18, existing comparison 10, posted-ledger adapter 43, Trial Balance screen 16 and design-system ratchets 27. Includes exact financial payloads, source identity, missing metadata, export behavior and correct period-movement direction. The standalone vocabulary ratchet reports zero ad hoc placeholders. The 18 component tests passed again after confirming that explicitly labeled driver CSV exports are available while full JSON retains every admitted entry. |
| Changed frontend file ESLint and workstation governance | Passed. |
| Rendered synthetic HTTP-edge browser workflow | Passed at 1440×900 and 1366×768 using Playwright and headless Chromium 158. Verified keyboard focus, exact bridge, separate period-movement and cumulative-closing labels, driver filter, retained source inspection, full JSON export, journal navigation, stale refusal/recovery and no financial write requests or uncaught page exceptions. Automated WCAG A/AA checks on the explanation panel found zero violations after correcting a warning-text contrast issue. This uses the actual browser application with synthetic HTTP responses, not a deployed financial backend. |
| Separate AI review | Three concrete response-admission findings corrected and covered by tests; static follow-up found them resolved. No independent human acceptance has occurred. |
| Source README and roadmap registry validators | Passed with zero errors and warnings. The source module registry passed its JSON schema; generated README block precheck found no issues. |
| Documentation structure and DocFX source/configuration checks | Passed; documentation structure retained 635 existing warnings. New document local links passed. |
| `git diff --check`, file-size, inline SHA-256 and test-skip ratchets | Passed at the inspected development state; final publication checks remain separate. |
| Opportunity-score arithmetic and assessment structure | All 25 scores match the disclosed formula; all 18 assessment sections are present. These checks do not validate demand. |
| Maintained documentation generation | `buildctl.py regen --fix --docs-only` converged successfully. Required generators and the core documentation-automation profile passed. The optional Docker UML renderer was unavailable; browser compilation remains a separate lane. |
| Static contract/schema checks | `generate-contract-manifest.py --check` found zero changed outputs; migration inventory checked 13 modules and 221 migration files with zero errors. Physical catalog, policies and migration manifests were unchanged. |
| Normal publication hooks | Thirteen C#/VB files passed the pre-commit formatting hook. `push-readiness --base origin/main --run-pre-push` passed the tracked hook and matched the exact regenerated tree. It separately flagged 204 transitive database-gated tests as unavailable locally. |
| Reviewed generated-output freshness | Passed after the reviewed generated outputs were committed. The preceding pre-commit `verify-docs` attempt correctly stopped at this check while those outputs were still uncommitted; that attempt is not described as a full-lane pass. |

### Capacity blockers and unverified lanes

The full `Meridian.Tests` Release build could not complete `Meridian.Ui.Shared` in this environment.
Serial attempts ended with compiler exit 137 or an explicit Roslyn out-of-memory error. A later
bounded attempt was interrupted and has no final result. The new backend and HTTP test sources have
therefore **not executed locally**; local expected scenarios are not reported as passes. The full dashboard
`npm run build` likewise reached TypeScript checking and was killed with exit 137, including a bounded
1.5 GiB Node attempt. Focused browser tests and the rendered workflow do not establish full TypeScript
or production-bundle success.

`buildctl validation-status --summary` reported no lock or active validation process after cleanup;
MSBuild/compiler servers were shut down. Repository `AGENTS.md`, Agent Workflow item 7, permits
pushing the branch and using the GitHub-hosted **Targeted Test** workflow when local capacity remains
unreliable. The intended focused .NET filter is
`FullyQualifiedName~PostedBalanceExplanation|FullyQualifiedName~PostedPeriodComparison` in
`tests/Meridian.Tests/Meridian.Tests.csproj`. Hosted checks remain the authoritative integration result.
The [PR checks](https://github.com/rodoHasArrived/Meridian-main/pull/4102/checks) are the current
hosted receipt. Local capacity failures are not a claim about those subsequent hosted outcomes.

Full-solution, Windows WPF, PostgreSQL-backed business integration and live-provider checks were not
run locally. Independent human acceptance remains outstanding. No physical database schema or
persistent store changed. Hosted compilation, schema and Golden Path results are recorded separately
below and must remain bound to their tested revision.

Two inherited documentation findings remain distinct from this change. Global source-hash validation
identified 22 unrelated stale/missing module fingerprints, which were preserved rather than refreshed
without review. The internal-link check finds an existing `../readme.md` target in immutable
`docs/testing/evidence/wal-checksum-2026-10-07/components/native/doc_benchmarks.md`; the same link exists
at the baseline. Neither global check is described as passing. Only the five reviewed source modules
are eligible for this branch's fingerprint refresh.

### Initial hosted receipt and correction

The initial hosted revision paired branch head `1460f7a230eae54705edb4ec381e047221cd0e8e` with
GitHub's PR merge commit `d6718d17e07e1ae7a1297fe0da7984b9c6ec5a0d` against the baseline above.
[Schema-control verification](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48379926038/job/148574820955)
passed, including 137 tooling tests and disposable PostgreSQL verification. This proves the
schema/contract lane, not the explanation calculation.

The first Meridian CI browser and .NET asset-preparation jobs found three TypeScript errors in the
new tests: an overly broad mock type, an optional request-options value and an untyped accessibility
matcher. These were corrected without removing assertions or changing production behavior. The
three focused frontend suites then passed again, 67/67, with changed-file ESLint and diff checks.
The initial .NET job stopped before C# compilation/test execution, and is not evidence for those
tests. Follow the current PR's head and check results for the subsequent full compilation and financial
regression receipt. An unexecuted or failed lane remains an acceptance requirement.

The separate [Golden Path pilot job](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48379926081/job/148574823626)
did compile FinancialOperations, Ui.Shared and the main test assembly, including the new C# test
sources, on that initial merge revision. Its selected pilot harness ran 10 tests with zero failures
or skips. That establishes hosted C# compilation and pilot-harness execution; its filter did not
execute the new explanation-specific financial regressions.

### Subsequent hosted receipt

Head `0fa0a8429c0c85101b4caaf27ffb39fd75df8b16`, tested as merge revision
`817780d1141fe790087a52ca86cfab4ac1bd2f91`, cleared the initial TypeScript diagnostics.
Its [documentation and workflow lane](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802934/job/148581875586)
passed; the workflow-script suite recorded 2,848 tests, zero failures/errors and 17 skips. Thirteen
doc-rule advisory findings were printed, so the lane's success is not a claim that every individual
advisory rule passed. The [schema-control run](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802248)
also passed.

The [Golden Path pilot](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802289/job/148581512669)
passed 10/10 tests, with Browser W4 also passing. The
[seeded demo smoke](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802368/job/148581512006)
passed 26/26 tests and built its browser assets. The
[screenshot workflow](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802497/job/148581512415)
validated 98/98 route captures at the exact head. These checks are distinct from the selected
explanation's financial regression cases and synthetic rendered investigation.

The [full browser lane](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802934/job/148581876146)
then found six ad hoc missing-value strings in the new panel under the existing design-system
vocabulary ratchet. They were replaced with the shared value-state label without changing the
ratchet or weakening financial unavailable/unverified states. Rendered review also identified an
adjacent period-only movement mislabeled as a balance/payable; the scoped display correction keeps
amounts unchanged and distinguishes movement from cumulative closing balance. Follow the draft PR's
current revision for the correction's full hosted browser result. No failed lane is treated as passed.

The [hosted .NET job](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802934/job/148581876240)
compiled the C# test projects and executed all **47 new explanation cases successfully**: 20 engine,
14 service and 13 real-route HTTP cases, with zero failures or skips in those three classes. This
receipt was checked against the actual TRX in artifact `16327041216`, whose archive digest matched
the hosted upload. The entire roster recorded 42,359 passed, one failed and five skipped. Its sole
failure identified the two new explanation table IDs missing from the host's saved-view permission
map. The correction registers both under the existing posted-comparison read permissions and adds
two explicit permission-regression cases. The failed full roster remains unaccepted until rerun;
the 47 financial passes are bound to the revision above.

The [service-backed integration gate](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48381802934/job/148581876168)
passed **1,892 tests**, with zero failures or skips: 197 tax-lot/journal cases, 1,664 remaining main
integration cases, 21 direct-lending cases, eight demo cases and two rehearsal cases. These use
disposable hosted infrastructure, not live financial accounts. The corrected revision's required
checks and independent human acceptance remain separate requirements.

Required behavioral coverage includes the independent examples above; both measures; dimensions,
currency and basis separation; canonical identity; missing classification/evidence; unknown offsetting
postings; stale population; cancellation; unsupported configuration; failed reads; reproducibility;
large/fractional/negative amounts; and the full comparison-to-proof/export user workflow. Verify no
journal, lot, approval or execution writes occur through explanation routes.

Automated verification is distinct from human acceptance. Before broader use, the product owner
and an independent human reviewer must confirm financial interpretation, understandable incomplete
states, useful source navigation, permission behavior, and appropriate operational scope. A passing
suite does not establish production readiness or live-provider compatibility. Required hosted checks
remain authoritative for integration and merge readiness.

### Verified prior-head receipt and follow-up review

The follow-up independently re-read the actual hosted status for head
`e0b09c57acbdfc46975c0dac6e93446f5bb35368`, merge revision
`fb0129defee25831087d195fd629642b18517129`, on 2026-12-09. It supersedes the failed earlier
attempts above for that exact source revision, not for later edits.

| Lane | Exact prior-head evidence |
| --- | --- |
| [Meridian CI](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48387892903) | All four lanes and quality/integration gates passed. The retained .NET receipt records 42,362 passed, zero failed and five skipped; 47 explanation cases and two permission cases passed. |
| Browser and integration within that run | Retained receipts record 8,294 browser tests and 1,892 service-backed integration tests passed. Strict TypeScript and production browser build passed. These counts are lane-specific, not an additive unique-test count. |
| [Schema control](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48387892925) | Passed; no migration introduced by this slice. |
| [Golden Path](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48387893201), [Demo Smoke](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48387892881), [screenshots](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48387892864) | Passed. The receipts record 10 pilot and 82 W4 cases, 26 demo cases, and 98 route captures respectively. |
| [Pipeline budget](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48387892902) | Passed. |

Windows Desktop Build, CodeQL and draft/event-policy skipped companion lanes are not passes.
Separate Generated Repair run `48387887300` failed before job startup; no source failure or bypass
is inferred from that unexplained startup result. Prior local resource limits remain accurately
recorded above. Human acceptance remains outstanding.

The follow-up source and workflow review identified four concrete improvements within this same
vertical slice:

1. Bind projected dimensions to the canonical retained-line resolver, preserving line-specific
   metadata precedence and legacy journal metadata. A changed projection must not explain a
   different dimensional account.
2. Refuse applicable evidence retained or reviewed after the selected knowledge cutoff. Keep the
   original comparison readable and report the explanation as unavailable.
3. Count an amount-bound evidence reference only for its exact fund/book/period/journal/line/side.
   Evidence supporting a revenue counterpart cannot fill a cash line's evidence gap. General
   journal-level references remain unverified pointers.
4. Retain the resolved account, baseline, cutoff, measure and population through journal proof and
   return. Revalidate on return; a stale source population requires explicit refresh. Current proof
   evaluation remains distinct from the historical comparison's cutoff. Restore a nondefault
   accounting basis in the parent ledger screen; intentional book, period or basis changes start
   a new investigation instead of silently retaining the previous explanation's scope.

Main advanced after the original baseline with Polygon options work, PR #4103, and then the
skills/evaluation guidance update, PR #4104. Neither replaces this explanation workflow. Both are
integrated into this draft. Source README, generated-contract and documentation-health conflicts
are reconciled through the maintained workflow. The second main integration changes no financial
implementation or browser behavior. Neither earlier passes nor a clean merge certify the follow-up;
its own validation is reported separately in the draft PR.

### Follow-up development receipt

The evidence below applies to the reviewed follow-up working tree, including the integrated main
revision above. The draft PR binds its final publication and hosted results to an exact commit.

| Check | Observed follow-up result |
| --- | --- |
| Contracts Release compilation | Passed with zero errors; existing warnings remain. |
| FinancialOperations Release compilation | Passed with zero errors and 401 existing/transitive warnings after relocating the isolated checkout to resolve a full scratch volume. The initial disk-capacity failure is not a pass. |
| Ui.Shared Release compilation | Blocked by compiler exit 137 after 3 minutes 50 seconds. The new 15 C# regression cases have not executed locally. `validation-status` reported no active lock/process and build servers were shut down; the repository's documented hosted fallback applies. |
| Full browser / maintained generation attempts | Workstation governance and canonical design-system asset checks passed; TypeScript compilation was killed with exit 137 in both the full-generation and isolated bounded-heap attempts, before a production bundle was produced. The full generation and first documentation-only retry also terminated without completion receipts under memory pressure. Those attempts are not successful maintained generation; final regeneration and publication checks are recorded in the PR. |
| Focused explanation/comparison/journal/parent browser tests | Final follow-up run: 68 passed in four files, zero failed, with one worker and a 768 MiB Node heap (11.42 seconds). Seven parent-screen cases cover a real GAAP journal round trip, deliberate basis/book/period changes, same-value stale-guard preservation, and missing/unsupported return basis. Changed-file ESLint, script syntax and diff checks passed. |
| Rendered synthetic browser investigation | Final-source rerun passed at 1440×900 and 1366×768. It exercised the actual amount-proof dialog, pinned return and changed-population refusal, alongside complete export while filtered. Eight explanation requests, two amount-proof requests, zero financial writes, zero uncaught exceptions and zero automated WCAG A/AA panel violations were observed. Root visually inspected the final panel. The earlier target crash and a local dependency-location failure remain failed attempts; neither was counted as a pass. This is a synthetic HTTP-edge workflow, not a deployed backend or human acceptance. |
| Separate AI review | Backend evidence/dimension review found no remaining material issue. Browser review found nondefault basis restoration missing in the parent screen; its correction uses the existing route binding. The expanded tests also exposed report-default and URL-write-back timing races, which were corrected before the final passing run. Earlier failed attempts remain failed; this is not independent human approval. |
| Assessment audit | All 25 scores independently recalculated; all nine ranking counts and all three flagship criteria verified. The inherited journal-grid numeric precision boundary is disclosed below. |
| Source README, roadmap and migration inventory | README and roadmap validators passed with zero errors/warnings. Schema inventory checked 13 modules and 221 migration files with zero errors; this slice adds no physical migration. |
| Maintained documentation generation | The subsequent `buildctl.py regen --fix --docs-only` completed and converged in two passes with no protection violations. Every required step, including the core automation profile, passed. Only the optional Docker UML renderer was unavailable. Browser production compilation remains separately blocked locally. Final committed-tree freshness and publication hooks are recorded in the PR. |
| Full local documentation lane | `bash scripts/ci.sh --lane verify-docs` completed successfully against tree `e126dcc179dff1feadb2935595e0435bfa75a979`. Its optional environment-dependent skips and advisory Docker UML failure remain distinct from required-check success. |
| Timestamp presentation correction | The hosted design-system ratchet rejected a raw ISO cutoff in the new journal notice. The notice now uses the existing `formatDateTimeLabel`; the exact machine-readable return scope remains unchanged. Journal-detail and design-system-ratchet tests: 42 passed in two files, zero failed; narrow ESLint and diff checks passed. The ratchet baseline was not changed. |
| Current PR overlap | All nine other open PR file lists were inspected. Shared application projects or authored registry/history surfaces overlap #4058, #4080, #4082, #4083, #4087, #4093 and #4101. No inspected PR replaces the selected workflow. #4104 and #4094 have generated-document overlap only. |

Only the five source/README modules reviewed for this slice receive refreshed source fingerprints.
At the follow-up main revision, 19 unrelated stale modules remain; the earlier count of 22 belongs
to the initial baseline. Neither count is a claim of a passing global source-hash check.

### Follow-up hosted correction receipt

Published head `86304b04d7358f35ebf1c3d61a229478998945f1`, tested merge
`d936d5af3e0934d9dc123409344674938aaa98b8`, contains the reviewed financial follow-up and
integrated main `232c2e6338f30124b9357388ac4027bdfe4565e0`. Its
[Meridian CI run](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48406961141)
found two actionable presentation/test-fixture issues before the correction recorded above:

- Strict TypeScript passed. The browser suite stopped at the raw-ISO presentation ratchet after
  2,388 tests passed and one failed; that partial run is not a full browser pass. Production build
  was not reached.
- The docs/source/AI step and workflow syntax checks passed. The subsequent broad Python script
  collection ran 2,909 tests with one failure and 17 skips: three `TemporaryDirectory` calls in
  `test_simple_skill_eval_runner.py` and `test_skill_package_audit.py`, introduced by main PR #4104,
  omitted the established `ignore_cleanup_errors=True` fixture convention. The correction adds
  that option at the three call sites without changing the enforcing rule, behavioral expectations,
  or workflow policy. The two affected modules and the enforcing cleanup module then passed all
  47 focused local tests, with zero failures.
- Release compilation and all 27 .NET test-project roster entries passed. The service-backed
  integration gate passed 1,892 tests with zero failures or skips, and its evidence was validated
  against test merge `d936d5af3e0934d9dc123409344674938aaa98b8`, run `48406961141`, attempt 1.
- [Schema control](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48406961109),
  [Golden Path](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48406965557),
  [Demo Smoke](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48406961218), and
  [98 route captures](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48406961184)
  passed at that revision. WPF acceptance was skipped, not passed.

The correction changes timestamp display and Python test-fixture cleanup only; the financial C#
is unchanged from that tested revision. The draft PR records detailed retained test receipts and
the corrected publication's exact head. No earlier pass or partial run certifies a later source
revision. Required checks remain in force.

## 15. Known limitations

The selected slice explains posted-record differences, not every economic cause. Historical posted
records may have incomplete classification or evidence. A retained cutoff cannot reconstruct data
that was never captured. Referenced evidence may require separate access and verification. Exact
arithmetic cannot establish that original source transactions or accounting policies were correct.
The initial engine supports at most 2,000 contributing entries per selected explanation. Exceeding
that limit returns unavailable with no numeric explanation, rather than a truncated apparent total;
the operator must narrow the scope. Unchanged inherited entries are counted separately.

No new forecast, recommendation engine, external reconciliation provider, accounting policy,
execution authority or automatic correction is introduced. No tax, statutory or regulatory conclusion
follows from the explanation. Classification quality depends on retained activity declarations;
nonblank declarations can still be wrong. Legacy records with no declaration remain explicit unknowns
until governed source correction or a separately reviewed classification workflow supplies one.

WPF feature parity, representative Windows accessibility/scaling, very large historical populations,
real operating data quality and user demand need their own evidence. Where the implementation receipt
does not establish a validation result, it remains unverified. Product acceptance and production
certification are separate from this branch's development completion.

The existing journal-detail debit/credit display still receives numeric fields, which can round
values beyond JavaScript's exact numeric range. The selected explanation, its complete JSON export
and the amount-proof passport retain exact decimal strings. Following a journal link does not
upgrade that inherited display contract or make its current evidence a historical-cutoff proof.
Migrating the existing journal display contract is a separate, explicitly scoped follow-up.

## 16. Product hypotheses requiring validation

| Hypothesis | Proposed observation/experiment | Evidence that would weaken or reject it |
| --- | --- | --- |
| Operators investigate these differences often enough to justify the workflow. | Observe representative close and daily investigation tasks; count occurrences without extrapolating from one user. | Rare use, or existing exports solve the task with little effort. |
| Contextual explanation reduces reconstruction effort. | Compare the same synthetic cases in the current workflow and the new workflow; measure time and manual joins. | No improvement, or explanation requires more interpretation than the source records. |
| Users understand residual, classification and evidence distinctions. | Ask users to identify which claims are supported in complete, missing-evidence and offsetting-unknown cases. | Users call an arithmetically tied result independently verified. |
| The source proof route resolves the relevant question. | Observe contributor-to-journal/proof navigation and return to the exact comparison. | Missing scope, inaccessible references or repeated manual searching. |
| Retained source coverage is sufficient for useful explanations. | Measure classified and evidence-supported populations separately on permissioned representative data. | Most material amounts remain unknown; prioritize source quality before broader narrative features. |
| Export supports independent reconstruction. | A second reviewer rebuilds expected totals from the exported scope and contributors without querying a newer population. | Required inputs are missing or the result cannot be reproduced. |
| Meridian's workflow merits adoption beside current tools. | Side-by-side task comparison with users' actual alternatives; record setup and switching effort. | Equivalent results are easier in existing tools, or required import/setup is disproportionate. |

These experiments are proposals. No participant counts, outcome targets, savings or demand claims
are presented as observed. Set acceptance thresholds with the product owner before collecting results.

## 17. Independent review requirements

Classify this change as **Level 2** because a misleading financial explanation can affect decisions
even when the endpoint is read-only. A separate AI review should examine population identity, signs,
cutoffs, classification, evidence states, precision and authority. It does not replace the independent
human review explicitly required by the task. Keep the pull request in draft; do not merge without
that review and separate authorization.

Human review should establish that declared source categories are presented as assertions, unknowns cannot
disappear through netting, journal proof receives the intended identity/scope, both comparison measures
read correctly, and exports retain assumptions and limitations. The reviewer should independently
calculate the core synthetic cases, including a case where arithmetic ties but explanation is incomplete.
The product owner retains scope and acceptance decisions; the task does not imply a fictional review team.

Review active PR overlap before publication and record relevant heads in the PR. Preserve repository
validation, posting controls and protected-branch rules. No live financial account, real transaction,
fund transfer or authoritative record mutation is part of this initiative.

## 18. Outcome-based roadmap and subsequent batches

This is a **proposed sequence**, not a parallel status registry. Register selected follow-up work in
the existing roadmap only after the owner chooses it. Advancement depends on demonstrated outcomes,
not feature count or predetermined dates.

| Phase and proposed batch | User outcome / measurable acceptance | Reused prerequisites and stop condition |
| --- | --- | --- |
| 1 — Explain one posted change (selected P01) | Operator reconstructs the selected delta, identifies every unknown item, reaches posting proof and exports the bounded result. | E1–E5. Stop on wrong scope, concealed unknowns, unexplained arithmetic or implied verification. |
| 2 — Complete the investigation (P03/P12/P15) | Operator follows a reconciliation case to retained observations and another reviewer reproduces the investigation. Measure manual joins and missing evidence separately. | Selected scope/population identity, E5/E6/E11. Do not create another case store or evidence authority. |
| 3 — Anticipate obligations (P04/P08) | Operator identifies the first supported native-currency funding gap and its obligations; missing cash/restriction/settlement populations block conclusions. | E8/E9, canonical identity, observation boundaries, complete source populations. No cross-currency availability without sourced conversion policy. |
| 4 — Evaluate a bounded action (P09/P14) | Operator compares one hypothetical trade with the same baseline and can name the assumption/constraint that changes the decision. | Phase 3, isolated scenario inputs and independent calculations. No authoritative writes or broker dispatch. |
| 5 — Verify and rehearse changes (P02/P05/P06/P11) | Operator distinguishes valid differences from contradictions, verifies a supported contract and previews a correction's affected results. | Comparable inputs, retained terms/calendars, proof and replay. Defer any unsupported instrument or untraced impact. |
| 6 — Learn across outcomes (P07/P10/P19) | User explains changed research/report results and compares retained original assumptions with supported outcomes. | Certified snapshots, strategy artifacts, common evidence identity. Do not imply causal attribution or predictive skill from association. |

The reusable financial infrastructure is deliberately small: canonical identity; scoped and dated
source populations; explicit comparability/completeness; exact arithmetic; retained assumptions;
evidence navigation; and reproducible exports. Each subsequent capability should compose these
through existing owners. Build a new abstraction only when a concrete next workflow demonstrates
that existing contracts cannot express the required meaning.
