# Product Review and Decision History

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-11-01

Use this index for dated reviews, brainstorms, design inputs, and acceptance records. Return to
[Product](README.md) for product direction and current status sources. Findings describe the source
and evidence available to each author; they do not establish current delivery or release readiness.

## Planning and Acceptance Records

- [Which observations were compared? (2026-12-21)](reviews/observation-inputs/README.md) covers provider evidence, cross-domain journeys, product priorities and acceptance checks.

- [Retained strategy run losses and evidence across the workstation (2026-12-13)](reviews/run-window-investigation-2026-12-13.md) covers the shared-window research comparison, financial interpretation and remaining product opportunities.
- [Single-principal attestation policy proposal (2026-11-02)](history/single-principal-attestation-policy-proposal-2026-11-02.md) and [synthetic acceptance matrix](history/single-principal-attestation-acceptance-matrix-2026-11-02.md) are draft decision inputs for `W14-ATTEST-001`, registered by merged PR #3358. They compare eligibility and exclusions, preserve existing approval controls, and leave owner adoption and independent Security/Accounting review outstanding; they implement no exception or metric.
- [Product Plans](plans/README.md#next-work-determinations) owns the latest prioritization pointer
  and retained next-work determinations, including [2026-10-02](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-02.md)
  and [2026-09-27](plans/next-work-determination-2026-09-27.md).
- Earlier determinations: [2026-09-23](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-09-23.md)
  and [2026-09-20](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-09-20.md).
- [2026-08-29 W9 Operator Acceptance Record](history/w9-operator-acceptance-2026-08-29.md) records the
  acceptance and reassessment chronology. Follow its evidence and the roadmap registry for each
  decision's bounded scope.
- [W9-DEMO-002 Closure Record (2026-09-16)](history/w9-demo-002-closure-2026-09-16.md) preserves the
  lane-owned evidence behind `DEC-W9-DONE-001`.
- [First-Order Improvement Slate](plans/product-roadmap-priorities-2026-07.md),
  [W9 Close-Out Delivery Plan](plans/w9-close-out-delivery-plan-2026-08.md), and
  [Depth Slate](plans/w10-depth-slate-2026-07.md) preserve delivery rationale. These plans do not
  replace registry status or release evidence.

## Financial connectivity reviews

| Review | Scope at the time of review |
|---|---|
| [External financial connectivity review: rate publishers and price files without a connector (2026-12-24)](reviews/financial-connectivity/financial-connectivity-review-2026-12-24-configured-rate-and-file-sources.md) | Interest-rate fixings from a configured publisher, a stated publisher of record for contractual fixings, and a checked CSV import for bond quotes, fixings, factors and ratings; continues the 22 December review |
| [External financial connectivity review: what changed at the broker between syncs (2026-12-22)](reviews/financial-connectivity/financial-connectivity-review-2026-12-22-broker-account-changes.md) | A retained history of each linked broker account's reported condition, and stale marking on the entitlement report; continues the 21 December review |
| [External financial connectivity review: what is borrowed, and how much room is left (2026-12-21)](reviews/financial-connectivity/financial-connectivity-review-2026-12-21-broker-financing-capacity.md) | Broker financing figures the adapters read but account sync dropped; continues the 14 December review |
| [External financial connectivity review: what a connection can do, by whose word (2026-12-14)](reviews/financial-connectivity/financial-connectivity-review-2026-12-14-declared-account-capabilities.md) | Account capabilities declared by adapters instead of assumed from the connection type; continues the 13 December review |
| [Which broker observations can support a performance figure? (2026-12-14)](reviews/financial-connectivity/financial-connectivity-review-2026-12-14-brokerage-sync.md) | Missing versus zero broker cash observations and the read workflow built on them; follows the transfer evidence review |
| [External financial connectivity review: one institution, several connections (2026-12-13)](reviews/financial-connectivity/financial-connectivity-review-2026-12-13-institution-relationships.md) | Grouping connections by institution and the same-institution rule left open by the 7 December review |
| [Which bank evidence supports a transfer? (2026-12-13)](reviews/financial-connectivity/financial-connectivity-review-2026-12-13-transfer-evidence.md) | Bank revision selection, disclosed conflicts and discovery limits in transfer tracing |
| [Deposit balance evidence (2026-12-10)](reviews/financial-connectivity/financial-connectivity-review-2026-12-10-plaid-balance-evidence.md) | Plaid deposit balance admission rules, four integration paths and treasury and reconciliation priorities |
| [Servicer identity (2026-12-10)](reviews/financial-connectivity/financial-connectivity-review-2026-12-10-servicer-identity.md) | Loan identification and conflicting Security Master references |
| [External financial connectivity review: the order terms a broker connection accepts](reviews/financial-connectivity/financial-connectivity-review-2026-12-07-broker-order-terms.md) | Orders outside a brokerage gateway's declared order types, time in force, session, fractional or short-sale terms refused before dispatch; declared terms in preview and on the order ticket; ranked follow-ups |
| [External financial connectivity review: public reference-rate publishers](reviews/financial-connectivity/financial-connectivity-review-2026-12-07-reference-rates.md) | New York Fed rate fixings and ECB exchange fixings as credential-free sources, loan index fixings compared with and recorded from the publisher, FX rate-set quotes filled from a dated reference fixing; ranked follow-ups |
| [External financial connectivity review: what a connection can do](reviews/financial-connectivity/financial-connectivity-review-2026-12-07.md) | One capability rule for router and operator report, order execution refused on read-only connections, unsupported REST paging refused; ranked follow-ups |
| [External financial connectivity review: transfers between accounts](reviews/financial-connectivity/financial-connectivity-review-2026-12-06-cash-in-transit.md) | Cash in transit between a fund's own accounts, loan identification on servicer statements, and the opportunities ranked behind them |
| [External financial connectivity review: treasury cash basis](reviews/financial-connectivity/financial-connectivity-review-2026-12-06.md) | Per-currency external cash, unobserved accounts and reported pending settlement; ranked follow-ups |
| [External financial connectivity review](reviews/financial-connectivity/financial-connectivity-review-2026-12-05.md) | Account-scoped statement intake, ranked integration opportunities and financial review questions |
| [Statement selection (2026-12-05)](reviews/financial-connectivity/financial-connectivity-review-2026-12-05-statement-selection.md) | Account-scoped statement selection for reconciliation |

## Dated Review and Design Annotations

The annotations below are preserved from the product landing page. Terms such as "landed," "open,"
and "remains" describe those dated reviews and their named addenda. Follow the original document
for commit anchors, qualifications, and later addenda; recheck current source before turning a
finding into implementation work.

- [Feature completeness: exercise notices from record to scenario (2026-12-24)](reviews/feature-completeness-exercise-notices-2026-12-24.md) lists 20 unfinished or misleading capabilities and records why the exercise-notice workflow was completed first. Changes no roadmap status.
- [Recurring Opportunity Review (2026-12-23)](reviews/recurring-opportunity-review-2026-12-23.md) checks the 2026-12-03 recommendations against current code, ranks four new findings from rarely changed projects led by the live-promotion gate accepting untraceable walk-forward evidence, and repeats the shared decision-record proposal with new evidence. Changes no roadmap status.
- [Keeping scenarios and comparing choices (2026-12-24)](reviews/holdings-scenario-records-2026-12-24.md) records which hypothetical results can be kept and checked, ranks 26 opportunities and explains why kept scenarios and side-by-side trades were built. Changes no roadmap status.
- [Replaying a past period on current holdings (2026-12-23)](reviews/holdings-period-replay-2026-12-23.md) compares the three loss studies, ranks 26 opportunities and records why the period replay was built. Changes no roadmap status.
- [Holdings scenario and forward-looking analysis (2026-12-22)](reviews/holdings-scenario-2026-12-22.md) maps what each scenario tool covers, ranks 24 opportunities and records why option-aware repricing of current holdings was built first. Changes no roadmap status.
- [Feature completeness: scheduling fund fees and changing their terms (2026-12-24)](reviews/feature-completeness-2026-12-24.md) lists 20 capabilities and records why fee schedules, and a safe way to end them, were completed first.
- [Feature completeness: reconciling any general ledger by file (2026-12-22)](reviews/feature-completeness-2026-12-22.md) lists 22 unfinished or unreachable capabilities and records why the trial-balance file workflow was completed first.
- [Holdings loss study and product opportunities (2026-12-21)](reviews/holdings-loss-study-2026-12-21.md) maps current capabilities, ranks 28 opportunities and records why portfolio loss evidence was built first. Changes no roadmap status.
- [From financing totals to retained events (2026-12-13)](reviews/financing-events-2026-12-13.md) traces the statement investigation, ranks seven proposals and records the product and workflow review.
- [Bank statement authority in transfer tracing (2026-12-13)](reviews/financial-connectivity/financial-connectivity-review-2026-12-13-transfer-evidence.md) examines corrected wires, competing batches and the next account and financing controls.
- [From a quality exception to comparable evidence (2026-12-12)](reviews/provider-investigation-2026-12-12.md) covers provider comparison, historical ticker scope, the product capability map and follow-up experiments.
- [Feature completeness (2026-12-21)](reviews/feature-completeness-2026-12-21.md) lists API-only, placeholder and test-only capabilities, and the loan servicing workflow completed from it.
- [Priced bond opportunity screen (2026-12-22)](reviews/bond-opportunity-screen-2026-12-22.md) finds that bonds could be screened on terms but not on what they yield, ranks sixteen opportunities, and selects priced criteria, provider disagreement, retained studies with explained rechecks, and hand-off to the bond comparison. Changes no roadmap status.
- [Investment discovery and research origination (2026-12-17)](reviews/investment-discovery-review-2026-12-17.md) reviews the current financial-data boundaries, open overlap and twenty research opportunities. Changes no roadmap status.
- [Investment discovery and bond research origination (2026-12-10)](reviews/bond-opportunity-origination-2026-12-10.md)
  assesses 19 opportunities and traces a retained bond screen and comparison workflow against the
  December 10 baseline.
- [Financial Intelligence Opportunities (2026-12-09)](reviews/financial-intelligence-opportunities-2026-12-09.md) —
  dated assessment at `8a26ac6e` with 25 scored opportunities, competitive evidence, three flagship
  hypotheses and an outcome-based proposed roadmap. Selects a posted-balance explanation inside
  the existing Accounting comparison, preserving source scope, unknown contributions and journal
  proof. Implementation and validation receipts are bounded in the assessment; changes no registry status.
- [Investment Discovery Review, research readiness (2026-12-13)](reviews/investment-discovery-review-2026-12-13.md) checks whether each member of a frozen research population has stored history that supports a backtest window, and lets the population backtest leave out, with reasons, the members whose history cannot. Changes no status.
- [Investment Discovery Review, third batch (2026-12-12)](reviews/investment-discovery-review-2026-12-12.md) adds daily monitoring of saved screens with an explained run history, an operator inbox item for unreviewed shortlist changes, and an optional source cross-check kept with a frozen population. Changes no status.
- [Investment Discovery Review, second batch (2026-12-08)](reviews/investment-discovery-review-2026-12-08.md) checks whether a discovery shortlist depends on the provider read and relates candidates to current holdings by Security Master identity, with issuer concentration. Changes no status.
- [Investment Discovery Review (2026-12-07)](reviews/investment-discovery-review-2026-12-07.md) records what investment information Meridian actually holds, ranks nineteen discovery opportunities, and selects point-in-time screens, explained rankings, saved screens and frozen research populations that feed the Strategy Builder universe scan. Changes no status.
- [Lot Direction and Product Development Review (2026-12-06)](reviews/lot-direction-product-review-2026-12-06.md) traces financial workflows and compares seven development priorities. Its selected increment separates personal long and short lot estimates.
- [Recurring Opportunity Review (2026-12-03)](reviews/recurring-opportunity-review-2026-12-03.md) —
  novelty-checked review against the prior 30–90 days of reviews, weighted toward quiet projects
  (Risk, Audit, Workflow, Mcp, DataIntegration, archive integrity). Recommends one shared
  governed-action record before more audit stores land, fixing a no-op WPF gap-repair action,
  promoting reporting lifecycle axes into the shared seam ahead of WPF parity, and archive dedup;
  finds pre-trade risk enforcement healthy across the new broker paths. A same-day addendum
  corrects that verdict (rule semantics, #3921), notes that the follow-up plan narrows the
  reporting item, and adds one finding: the cash ladder's holdings source is unconnected.
  Changes no status
- [Design charter Version 1.8 modernization (2026-12-08)](meridian-design-document.md#08-adversarial-findings-version-18-review) —
  evidence-based review of charter Version 1.7 against registry and source at `cd586881`. Adds
  Section 0 (identity tiers, lifecycle, maturity map, strategic alternatives, decision principles,
  invariants) and restructures the charter into seven parts with dated history moved to
  [the charter version history](history/design-charter-version-history.md); finds seventeen registry rows missing from and eight statuses stale in Section 5.3,
  and flags unregistered asset-liability, cash-flow-scenario, and contract-economics foundations
  near deferred lanes, which the owner then bounded as `W10-ALM-001`, `W10-CFSCEN-001`, and
  `W10-ARRANGE-001` (`DEC-FOUNDATION-BOUND-001`) alongside `DEC-DECIDE-ACT-PROVE-001`. Changes no
  other status
- [Adversarial Value-Proposition Review (2026-11-01)](reviews/value-proposition-review-2026-11-01.md) —
  adversarial review of a proposed expansion of the end-user value proposition, checked against
  charter Version 1.6, the roadmap registry, ADR-019, and source at `86a1689f`. It finds that most
  proposed capabilities already exist or are registered, that the proposed bond MVP's hardest step
  (coupon-accrual posting) is written and tested but has no production caller, that the proposed
  workbench already exists with a browser-local lot record beside the ledger, and that two-principal
  approval rules conflict with the single-operator v1 envelope. Its second refinement became charter
  Version 1.7 under `DEC-VALUE-PROPOSITION-001`; it registers no row and changes no status
- [Reporting Operating Model (2026-09)](reviews/reporting-operating-model-2026-09.md) — refined
  reporting semantics: the `Report`/`Edition`/`Publication` object split, the four-destination
  consolidation inside the existing Reporting root, the scope contract with separated effective
  and recorded time, change classification by meaning, four independent status dimensions, and
  the release-candidate publication boundary. Grounded in current `src/Meridian.Reporting`
  source evidence with a named gap list, six open decisions, and six acceptance tests
  (`W4-RPT-001`, `W9-REPORT-005`); changes no behaviour and sets no roadmap status. Its
  Section 2a reconciles the document against the landed
  [Reporting Workstation Model](../architecture/reporting-workstation-model.md): the four
  lifecycle axes, change-since-review and per-class gate policies now exist in the browser
  workstation's TypeScript modules, so the remaining gap is promoting them into the shared
  contract seam, and the two documents' competing navigation models are left as an open decision
- [Adversarial Program Review (2026-08-25, archived)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/product/adversarial-program-review-2026-08-25.md) —
  independent whole-program adverse review; re-tests the 2026-08-24 open items against the 39
  commits landed since, then extends into cross-catalog consistency between the authorization
  model, the shared API surface, and the client surface. Findings are anchored at `e232ece1`;
  the document's addendum records that PR #2824 has since wired the posted-journal trial balance
  and P&L into `AccountingPostedLedgerSection`, so **that half is no longer current state**. A
  third addendum records `main` at `3eb6961a` (PR #2828) and rechecks five open items that remain
  unchanged; the second addendum's citations stay in the `bb43e0e6` frame its heading declares.
  That second addendum records `main` at `bb43e0e6`: the `ViewLedgerReports`/`ManageLedgerReports` split
  landed and the posted-ledger panel no longer depends on `ManageDirectLending`, and the run-scoped
  explorer was retired from Accounting to `/strategy/run-ledger`. What remains open is
  assigned-fund scoping (the new tenant filter is cross-tenant and fail-open, and the client sends
  no fund id), one run-scoped binding under `/accounting/accounts/detail`, the missing
  `ViewCompliance` read grant (which must also be subtracted from the `Developer` role, defined as
  `Admin` minus a list), the compliance read surfaces that need server work beyond that grant —
  `controls/attestation` evaluates none of the four controls it names, neither read route is
  tenant-scoped, and the chain records policy evaluations rather than actions (the evaluate route
  never dispatches, and the caller supplies the object identity and both state snapshots) — the option contract multiplier that reaches the two aggregate
  exposure projections but none of the paper transaction, valuation, persistence or margin paths
  — nor the Trading screen's own exposure and P&L arithmetic, which the book-side fix does not
  reach — and an estimated 29%
  of route constants (250 of 862) referenced by no client layer — a reference-based measure the
  review itself qualifies as an estimate with error in both directions, not a settled count. The
  denominator is itself imperfect: at least two catalog constants are registered by no server
  route and reach the browser through the generated mirror, and the review states plainly that
  the scale of that class is unmeasured. A fourth addendum records `main` at `7d675f40`
  (PR #2831) and rechecks no claims at all: it measures which of the 79 files the review cites are
  byte-identical between the anchor and that tree — **59 are**, including all three carrying the
  headline finding — so those citations resolve in both frames unchanged, and the same four counts
  held one merge earlier at `8c0c6e36`. `main` has advanced nine times since the anchor and all
  nine are merged in here, but **only three of the nine have a claim-level addendum**; the fourth
  states that limit rather than covering it over.
  **Completeness caveat:** the 41-round adversarial loop
  behind this document stopped when the reviewer hit a usage limit, not on convergence — the last
  three rounds produced two new codebase defects and two self-inflicted contradictions — so every
  claim in it has been checked but the set of claims is not exhausted
- [Adversarial Program Review (2026-08-24)](reviews/adversarial-program-review-2026-08-24.md) —
  independent whole-program adverse review; re-tests every headline finding of the 2026-08-18
  pass against the 218 commits landed since, verifies the three built-but-dead flagship fixes
  and the authorization burn-down as genuinely wired, documents the instance-vs-class
  remediation pattern with `file:line` evidence, and re-ranks improvement areas by end-user
  value uplift
- [Adversarial Program Review (2026-08-18)](reviews/adversarial-program-review-2026-08-18.md) — follow-up
  independent whole-program adverse review that re-tests all 25 headline findings of the
  2026-08-10 pass against the ~321 commits landed since, documents the built-but-unwired
  remediation pattern with `file:line` evidence, and re-ranks improvement areas by end-user
  value uplift
- [Adversarial Program Review (2026-08)](reviews/adversarial-program-review-2026-08.md) — independent
  whole-program adverse review of end-user functionality with `file:line` evidence; re-tests the
  2026-07 review's headline, documents acceptance-vs-wired drift, and ranks improvement areas by
  end-user value uplift
- [Adversarial Review 2026-08 Remediation Plan](plans/adversarial-review-2026-08-remediation-plan.md) —
  every finding from that review as a tracked todo with a code-ready implementation plan
  (evidence, change, verification, effort, dependencies) across thirteen sequenced workstreams;
  a working plan, not a status source
- [Production-Readiness Backlog (2026-08)](plans/production-readiness-backlog-2026-08.md) — the
  ten-item production-readiness ordering of that estate, re-verified against source on
  2026-08-18 with corrections for stale claims and one new blocker finding (fixed-income
  booking); records the three built-but-dead fixes landed on the same branch
- [Adversarial Program Review (2026-07)](reviews/adversarial-program-review-2026-07.md) — prior
  independent review pass that motivated the activation-over-expansion and truth-discipline
  doctrines; see its [2026-07-26 follow-up](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/assessments/adversarial-program-review-2026-07-26.md) (removed from the tree by the 2026-09-11 archive cleanup; the link is its last version)
- [Brainstorm Register and Consolidated Opportunity Backlog (2026-12-15)](brainstorms/README.md) —
  consolidates the seven dated brainstorms below into one register: delivered ideas, open
  opportunities by theme with source state at `1773916f`, cross-cutting patterns, guardrails and
  a suggested sequence. The originals below were removed from the tree; their links are pinned
  to their last version
- [High-Value Code Brainstorm (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/high-value-code-brainstorm-2026-07.md) — market-researched
  prioritization snapshot; use the roadmap registry, not this dated sequencing, for live status
- [Data Provider & Accounting Code Brainstorm (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/data-provider-accounting-brainstorm-2026-07.md) —
  code-grounded improvement lanes for the provider and accounting subsystems with a dated status
  table tracking which lanes have since shipped
- [Portfolio Cash Ladder Blueprint (2026-07)](../engineering/blueprints/portfolio-cash-ladder-blueprint-2026-07.md) —
  code-ready design for the wave-8 portfolio cash-flow forecasting and liquidity ladder engine,
  aggregating per-security projection runs into scenario-aware, per-currency cash ladders; the
  first vertical slice has landed and the persisted-run phases remain open
- [Quote-stream Fan-out Blueprint (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/web-ui-stream-fan-out-blueprint-2026-07.md) —
  delivered design for event-driven SSE fan-out, per-session stream caps, and companion-pane
  stream sharing (PRs A–C shipped); archived once delivered
- [Report-run Status Stream Blueprint (2026-07)](../engineering/blueprints/web-ui-report-run-stream-blueprint-2026-07.md) —
  delivered design for the `report-run:<id>` stream and the generic `StreamBroadcaster<TPayload>`;
  supersedes the fan-out blueprint's `workspace` / `inbox` topic proposal
- The [Plans and Blueprints Register](../engineering/blueprints/README.md) routes to each plan
  or its owning collection and records shared migration ordinals, precision, route prefixes and
  cross-blueprint contracts.
- [Browser Workstation UI Improvements Brainstorm (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/web-ui-improvements-brainstorm-2026-07.md) —
  nine grounded browser-workstation UX ideas with effort/impact triage, platform-bet analysis,
  and sequencing
- [Browser Workstation UI Improvements Implementation Plan (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/4760503791611d0ee72ec71fc3de55b73f2fa4eb/docs/engineering/plans/web-ui-improvements-implementation-plan-2026-07.md) —
  superseded by the [November UX review](../engineering/plans/web-workstation-ux-review-plan-2026-11.md). The July plan preserves the original phase mapping.
- [Excel Onboarding Workbook & Provider Connection UX Brainstorm (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/excel-onboarding-workbook-brainstorm-2026-07.md) —
  five grounded ideas for populating security-master, entity, ledger, and account data via a
  prepared Excel workbook (download → fill → upload → review → governed commit) and tying
  provider connection setup to the imported instrument universe
- [Functionality Deepening Brainstorm (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/functionality-deepening-brainstorm-2026-07.md) —
  eleven code-grounded ideas for deepening existing subsystems (risk, alerting, promotion
  governance, reconciliation matching, approvals, close evidence, backfill, marks, order
  lifecycle), anchored to a depth survey of declared-but-dead seams and sequenced around the
  W9 slate
- [Settings & Preferences Configurability Brainstorm (2026-11-16)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/settings-preferences-brainstorm-2026-11-16.md) —
  inventory of browser, WPF, server-side, and file-only settings, seven ideas (server-side
  operator preferences, shared browser/WPF preference contract, notifications panel, saved
  shortcuts, workstation bundle export, searchable settings, versioned config profiles), and
  guardrails keeping credentials and financial settings host-level
- [Fund capital architecture and development opportunities (2026-12-11)](brainstorms/fund-capital-discovery.md) covers native-currency investor activity, ownership evidence and the W12 capital lifecycle.
- [Strategy, Order Management & Governed Execution Brainstorm (2026-12-03)](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/strategy-oms-governance-brainstorm-2026-12-03.md) —
  fifteen ideas plus four cross-cutting items across strategy formulation, OMS, and governed
  execution, centred on routing cross-provider data trust into backtest preflight, order
  admission, and live strategy pauses; grounded in `W13-STRAT-001`, `W13-OMS-001`, `W9-SAFETY-007`
- [Strategy, Order Management & Governed Execution Review (2026-12-06)](reviews/strategy-oms-governance-review-2026-12-06.md) —
  status of the 2026-12-03 ideas at `85e7388e`, two gaps that brainstorm missed (nothing combines
  strategies before the order boundary; measured execution cost has no screen), the Strategy
  Builder batch implemented alongside it (combination study, period study, data sources on a
  run), and the ranked remainder
- [Strategy, Order Management & Governed Execution Review (2026-12-20)](reviews/strategy-oms-governance-review-2026-12-20.md) —
  status of the 2026-12-06 remainder at `4e42bf11`, a confirmed defect (the browser's live
  promotion checklist lacked one required item, so no Paper -> Live approval sent from the browser
  could succeed), the batch implemented alongside it (random-timing comparison, approval
  readiness, orders awaiting broker evidence), and the ranked remainder
- [Strategy, Order Management & Governed Execution Review (2026-12-21)](reviews/strategy-oms-governance-review-2026-12-21.md) —
  findings at `7572e5d5`, the batch implemented alongside it (variants tried on a saved definition
  are counted into the sweep's selection evidence; an admitted order retains each risk rule's
  outcome and figures), why a capital-claim preview was deferred, and the ranked remainder

- [Retained strategy position evidence review (2026-12-11)](reviews/strategy-position-evidence-2026-12-11.md) — ten product journeys, six ranked proposals and the decision to explain financial field changes in run comparisons.

## Archived Product Material

The 2026-09-11 archive cleanup removed the following material from the working tree. These links
are pinned to its last retained commit and are historical sources only:

- [Design charter v0.25](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/design/meridian-design-document-v0.25.md)
- [Current Direction and Status](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/current-direction-and-status.md)
- [Evidence-Backed Investment Operations Plan](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/evidence-backed-investment-operations-plan.md)
- [Feature Inventory](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/status/FEATURE_INVENTORY.md)
- [Target End Product](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/status/TARGET_END_PRODUCT.md)
- [Pre-cleanup plans index](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/README.md)
- [Pre-cleanup archive index](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/README.md)

For material archived after that cleanup, use the current [Archived Plans](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/README.md).
The [Status index](../status/README.md) explains the remaining automation-owned and compatibility
paths. Current product status belongs in the [Roadmap Registry](../roadmap/README.md).
