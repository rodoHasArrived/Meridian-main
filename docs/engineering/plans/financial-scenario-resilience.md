# Financial scenario resilience: assessment and implementation

**Reviewed:** 2026-12-10 (America/Phoenix)

**Baseline:** `86f5f6e35c6281f28326c695341e28d215d7ac28`

**Branch:** `codex/financial-scenario-resilience`

**Classification:** Level 2 financial/architectural; draft and independent human review required

**Roadmap:** `W10-STRESS-001`; adjacent `W10-ALM-001`, `W10-CFSCEN-001`, `W10-ARRANGE-001`, `W8-WPF-PARITY-001`

## Executive assessment

Meridian has substantial bounded prospective analysis. It already prices bond scenarios, models
margin and financing stress, produces contractual cashflow alternatives, forecasts native-currency
cash and compares assets with declared liabilities. Historical strategy simulation and pretrade
risk are separate capabilities. None establishes a universal forward-looking portfolio model.

The strongest immediate investment decision gap is an integration gap: instrument repricing can
combine rate and credit shocks, while the account portfolio orchestrator exposes only separate
shocks. This batch connects that existing calculation to portfolio comparison, coverage,
interaction explanation and retained browser inspection. It adds no second pricing, portfolio,
cash or accounting engine.

The investigation produced independent risk, treasury and instrument-economics passes, a portfolio
of opportunities in [the companion assessment](financial-scenario-opportunities.md), and the
four complementary delivery items below. Source inspection outside the selected scope is not
represented as executed acceptance. Product benefits are expected usefulness, not measured
productivity, investment performance or risk reduction.

## Baseline, access and concurrent work

`git fetch origin main` established the recorded baseline. The task began with a clean, isolated
checkout. Other existing Meridian checkouts and their uncommitted work were preserved. The branch
follows the repository's `codex/` convention and targets `main`; no protected branch is modified.

Instructions read included `CLAUDE.md`, `AGENTS.md`, the solo-developer workflow, MDIF constitution,
domain dictionary, source ownership, work modes, handoff format, contribution/PR requirements and
`meridian-test-writer`. Work mode is Deep Review. All data used for development is synthetic.

Recent merged context includes QLNet schedule verification (#4082), shared treasury projections
(#4112), missing/additional retained backfill sessions (#4113), retained OMS fill economics (#4115),
dated ALM reserve breaches/incomplete holdings (#4142), and runtime capability evidence (#4133).
During work, main advanced through #4110 (shared backtest construction) to
`0287feb1e95186c862bcff6c7ab9c9ddb8df788c` through #4122 (closing-order lookup allocations).
Both changes' runtime files are outside this batch; generated documentation may overlap regeneration.
The implementation branch was advanced to that main commit before publication without conflicts
or changes to the selected working-tree edits. The recorded original investigation baseline remains
explicit rather than being silently replaced.

The initial complete overlap scan inspected 34 open PRs, including all four pages of #4108.
The final pre-publication refresh found 36; new #4147 overlaps Contracts/Ui through a separate
capital-posting workpaper, and #4148 does not overlap the selected projects or runtime files.
Exact runtime-file overlap is #4121 (`fee0181433491b3da5072d75d7e6738d88bc3ddd`), which adds screening
context to bond comparisons in three shared files. This batch changes portfolio-risk symbols,
preserving those comparison owners. #4143 owns short-maintenance/currency-safe margin work;
#4139 owns loan opening-principal fees. Neither is duplicated. Other active work includes provider
observation integrity, Security Master, fund equity and accounting configuration. Full overlaps
and the final head check belong in the PR evidence.

Relevant issues include #3129 (shared economics/schedule contracts), #2612 (remaining financial
service rule consolidation), and #3509 (accessible chart annotations). They are dependencies or
adjacent work, not claims that this batch closes them.

## Financial information and calculation ownership

| Owner | Evidence / principal symbols | Analytical role and boundary |
| --- | --- | --- |
| Security Master / ReferenceData | `ISecurityMasterQueryService`, `ISecurityCurveStore`, `BondReferenceDto` | Canonical security, versioned economics and retained curve identity; no new identity authority here. |
| Accepted account holdings | `IAccountBondHoldingsSource`, `BondPortfolioHoldingQuote.Bind`, `BondHoldingNormalization` | Accepted full snapshot, signed face, factor, currency and normalized invoice evidence; neither a new lot nor an order. |
| Bond economics | `BondWorkflowService`, `BondWorkflowPricing`, `BondWorkflowProjection` | Existing full repricing, future floating resets, discounting, quote-spread calibration and limitations. |
| Portfolio stress orchestration | `BondPortfolioRiskService` | Resolves baseline, requests scenarios, preserves missing exposures, groups comparable values. |
| Margin risk | `LinearAccountStressModel`, `MarginStressScenarioService` | Linear reported-position changes, constant-principal financing, modeled headroom and analytic reverse threshold. |
| Cash projection | `AccountCashForecastEngine`, `PortfolioCashLadderEngine` | Native-currency expected/actual flows, residual receipts, dated FX and liquidity ladder; not spendable-cash authority. |
| Asset-liability analysis | `AssetLiabilityAnalysisService`, `AssetLiabilityEngine` | Reuses bond assets and declared liability profiles, native economic surplus and funding ladder; no actuarial or regulatory-capital invention. |
| Contractual scenarios | `ContractualCashFlowEngine`, `FileContractualCashFlowRunStore` | Bounded exercise, prepayment and fixing scenarios; frozen input/output packets with separate replay. |
| Historical research | Backtesting / interop runners | Historical strategy and execution evaluation; distinct from historical shocks on today's holdings. |
| Accounting | FinancialOperations, Ledger and Storage.Accounting | Governed candidates, immutable journals and accounting recognition; no scenario result posts or restates a balance. |
| Retained bond workspace | `BondWorkspaceSnapshotStore` | Scope-partitioned, content-verified, write-once request/result envelopes; retrieval is not independent model certification. |
| Application | `LedgerEndpoints.BondWorkflows`, `AccountBondTools`, `AccountBondRiskResult` | Authorized API and browser consumers of shared calculated results. WPF uses shared contracts where present; new authoring parity remains open. |

The architecture reuses the existing modular monolith and follows the direction
ReferenceData → Instruments → FinancialOperations → Ledger/Storage. No dependency is reversed.
Economic PV, carrying value, available cash, financing principal, margin capacity and regulatory
capital retain separate meanings.

## Capability matrix at the reviewed baseline

“Implemented” below means code and consumer paths were inspected. Execution proof is limited to
the validation section, rather than implied for this entire inventory.

| Capability | Maturity | Important qualification |
| --- | --- | --- |
| Named account margin scenarios | Implemented browser/API | Up to eight scenarios, linear scope; source completeness and instrument classification remain limited. |
| Leveraged equity and simple financing stress | Implemented | Holds reported principal constant; no assumed continued credit availability. |
| Reverse margin threshold | Implemented bounded analytic model | Uniform shock, not broker liquidation behavior; symbol overrides are not the inverse solution. |
| Separate bond rate/spread/curve scenarios | Implemented account workflow | Baseline selected terms/curves/quote; credit risk requires calibrated quote evidence. |
| Combined bond factors and portfolio attribution | Gap addressed by this batch | Opt-in joint full revaluation, paired native summaries and explicit interaction. |
| Fixed/floating/overnight/indexed bond models | Implemented with capability limits | Existing instrument-specific rules remain; new independent joint fixture covers zero-coupon fixed income. |
| Contractual multi-period paths | Implemented bounded | Deterministic contractual flows, exercise/prepayment assumptions, no probabilistic behavioral forecast. |
| Native cash and partial collections | Backend implemented, browser partial | Existing account-oversight browser omits native ladders/residual fields. |
| ALM economic and dated funding analysis | Implemented bounded | #4142 already adds reserve breach dates; no new ALM engine is justified. |
| General derivative portfolio stress | Not demonstrated | Existing option strategy calculator is not an account-wide nonlinear stress service. |
| Explicit default/recovery cash scenarios | Opportunity | Must separate contractual loss, market repricing and accounting recognition. |
| Historical shocks on current holdings | Not demonstrated in inspected paths | Backtesting and retained observations are reusable dependencies, not proof of this workflow. |
| Current-portfolio Monte Carlo | Not demonstrated | Distribution, calibration, dependence and convergence obligations would be new. |
| Proposed portfolio/financing alternatives | Partial adjacent previews | Pretrade preview exists; portfolio cash-funded alternative stress remains a separate bounded design. |
| Retained scenario history/reproduction | Mixed | Margin and contractual runs have richer verification; account bond risk reopens by run ID. |
| Cross-account capital resilience | Opportunity | Requires consistent scope, timing, currencies, obligations and collateral eligibility. |

## Operating concepts and lifecycle

The selected workflow uses existing types rather than one new service for every concept:

- **Baseline:** accepted holding batch/hash plus economic/knowledge/settlement cutoffs, quote evidence,
  terms version and resolved curve/model pins.
- **Scenario definition:** retained `BondPortfolioRiskRequest`, with typed basis-point shocks and
  an explicit combined option. Editing creates a new run identity in the browser.
- **Market shock:** deterministic rate/spread shifts, not observed market revisions.
- **Execution/result:** existing POST and immutable `BondPortfolioRiskSnapshotDto`.
- **Horizon:** instantaneous repricing at the supplied context. Future contractual cashflows are
  revalued; there is no simulated elapsed investment horizon.
- **Threshold/mitigation:** existing margin and ALM owners retain their boundaries. This batch
  adds neither threshold policy nor executable mitigation.

| Lifecycle stage | Existing or delivered behavior | Remaining limit / failure evidence |
| --- | --- | --- |
| Question and scope | Account/book bond-risk panel | Other asset families use their current owners; no universal portfolio selection. |
| Baseline | Accepted holdings + exact cutoffs + selected pricing request | Source dates and model coverage must be inspected; unmodeled rows stay visible. |
| Author assumptions | Rate/spread bp, steepening pillars and joint checkbox | Negative adverse-shock inputs or values over 10,000 bp are refused. |
| Validate economics | Existing terms/quote/curve admission | Missing calibration/coverage returns unavailable scenario values. |
| Execute | Existing pricing service, cancellation between stages | No interrupted partial analysis is returned for retention. |
| Inspect | Native scenario table, per-position evidence, partial coverage | Known partial totals are not complete NAV. |
| Explain/compare | Rate-only, spread-only and joint with interaction | Covered populations may differ; no causal or unique allocation claim. |
| Retain | Existing write-once request/result envelope | Changed content under an existing ID is rejected. |
| Reopen/revise | Saved assumptions restored; new edits get a new run | No list/history interface or exact-old-baseline new-scenario selection added. |
| Prepare action | Existing separately governed investment workflows | Scenario success grants no order, borrowing, posting or policy authority. |

The browser replaces manual summation of instrument scenario rows and manual factor-residual
calculation for this supported workflow. No measured time saving is claimed. Arbitrary statistical
research and external actuarial liability models remain appropriate notebook/external workflows,
with retained inputs and explicit interoperability preferred over duplicating them prematurely.

## Representative scenario challenges

The table records 14 materially different investigation scenarios. Existing tests cited by owner
were inspected, not necessarily executed in this batch. New real-pricing and HTTP regression
fixtures are implemented; execution proof is limited to the verified results recorded below.

| Question and inputs | Independent expectation / invariant | Current evidence and remaining boundary |
| --- | --- | --- |
| USD 150,000 equity assets, 50,000 debt, −20% assets | Assets 120,000; equity 70,000; debt 50,000; equity loss 30% | `LinearAccountStressModelTests` already covers this bounded model. |
| Principal 200,000, annual rate 5% → 7.5%, 365/365 | Expense 10,000 → 15,000; additional 5,000 | Existing financing stress; no principal reduction or double expense. |
| Bond PV 1,000,000, modified duration 5, +100bp | First-order approximation −50,000 | An approximation, distinct from selected full repricing. |
| Five-year zero PV 1,000,000, +100bp rates/+50bp spread | Joint PV 927,743.486328553; interaction +1,204.149799506 | New real-pricing fixture; exact 1,825-day ACT/365 and continuous shifts. |
| Two contributions PV100 at two/ten years, −25/+25bp pillars | 198.032243288773 total under continuous shifts | Existing keyed/steepening pricing; not a parallel-duration equivalent. |
| Observed floating reset3%, future forecast4%, +100bp, cap4.5% | On100,000/one-year periods:3,000 observed and4,500 future | Existing reset/cap owner; no new independent joint floating oracle claimed. |
| USD100,000/EUR50,000 cash, payments USD30,000/EUR60,000 | USD70,000 and EUR−10,000; no implicit FX netting | Native backend exists; browser exposure is a Next item. |
| Opening20,000, day1−50,000, day5+40,000 | Trough−30,000 despite week-end10,000 | Shared cash ladder detects intra-bucket breach; inspectable trough amount/date remains narrower follow-up. |
| Gross coupon100, net receipt40, withholding5 | Gross received45; contractual residual55; cash95 if residual arrives | Native collection engine exists; no second counting of expected100. |
| Overdue100 with40 received; declared hypothetical delay | Residual60 is not confirmed available cash | Evidenced receipt revision exists; hypothetical overlay needs separate assumption contract. |
| Margin assets150,000/debt50,000/maintenance30% | Threshold assets71,428.5714, decline52.380952% | Existing simplified inverse; no broker house-rule prediction. |
| Standard European call100 strike, spot100→120, sigma20%, T1, r0, zero dividend yield | Call7.965567455406→22.147298810578; not +20% option price | Strategy kernel exists; general options stress needs units/multipliers/dividend and exercise bounds. |
| Valid USD bond plus missing identity/face/curve/quote | Unsupported source remains identified; missing amount stays null; covered-only totals labeled partial | New service, pricing and API negative paths. |
| Retain analysis, revise source, cancel or deny a new request | Original bytes/assumptions survive; unauthorized or cancelled requests create no financial state | New retention/HTTP/scope and cancellation tests; no live financial action. |

Credit default/recovery, provider disagreement, proposed allocations and hedging were also assessed
as opportunities. Their missing assumptions were not filled with invented recoveries, correlations,
accounting treatments or liquidity.

## Selected implementation contract and completion matrix

| Item | Delivered behavior / owner | Acceptance evidence | Status |
| --- | --- | --- | --- |
| Combine rate and spread stress | Additive opt-in request; existing `BondPortfolioRiskService` requests both shifts together | Independent real zero-coupon values, shorts, zero shocks, calibration/curve refusal | Implemented; validation recorded below |
| Aggregate comparable native outcomes | `BondPortfolioScenarioAnalysisBuilder` pairs covered baseline/scenario rows and retains excluded source identities | USD/EUR separation, unequal coverage, null versus zero, source conflicts | Implemented |
| Explain nonlinear interaction | Position and joint-row `RateSpreadAttribution`; all required operands must exist | Exact arithmetic reconciliation and independently calculated interaction | Implemented |
| Retain and inspect executed assumptions | Existing snapshot/API; new `AccountBondRiskResult`, restored request, scope-change cancellation | Real HTTP save/reopen/revision/conflict tests; browser tests/rendered workflow | Implemented; browser HTTP fixture boundary disclosed |

A necessary publication prerequisite was selected after repeated generation termination under
local memory pressure. The maintained generator snapshots approximately 298 MB in 16,785 files.
Its unchanged immutable file payloads can be reused after exact byte equality instead of retaining
multiple copies. This is a bounded build-tool optimization, not a new financial capability. The
allowed-output policy, protected-content restoration, fixed-point convergence, required checks and
tree stamp retain their existing behavior. The focused generator/delivery suite passed 37 tests,
including three new regressions for exact-byte changes and bounded allocations. Independent review
found no weakened protection. For four retained snapshots of an 8 MiB synthetic payload, traced
retained allocations fell from 33,558,144 to 8,391,303 bytes; a controlled two-producer generation
peak fell from 25,177,889 to 12,593,821 bytes. These are Python allocation measurements, not whole-
process RSS or a substitute for the full repository generation result.

Financial methods, required inputs, arithmetic, compatibility and operator instructions are in
[Bond workflows](../../operators/bond-workflows.md#compare-simultaneous-rate-and-spread-stress).
The implementation preserves signed face, factor and currency; immutable actual holdings; null
versus zero; explicit source/model coverage; constant original quote calibration across comparable
scenarios; and no new authority to act financially.

The final applicability review made scheduled-cashflow scope explicit in retained result
limitations. `BondWorkflowService` computes PV before its separate exercise-yield diagnostics;
those diagnostics do not adjust scenario PV. Changes in call, put and prepayment behavior are
not modeled, and the result is not option-adjusted. Calculation coverage does not establish
comprehensive risk coverage for instruments with those exposures.

No migration is required. Optional properties preserve missing legacy JSON. Opt-out requests
retain four scenarios. Old results are retrieved unchanged and are not silently enriched or
repriced with the new composition methodology. Rollback restores the prior application while
leaving retained packets intact; older clients will not display new optional metadata. A schema-
closed external client must allow the additive fields before consuming them.

## Validation and review evidence

The following local evidence was obtained before the initial draft publication. Hosted compilation
and .NET execution remain required; no unexecuted regression is reported as passing.

| Command / boundary | Observed result |
| --- | --- |
| `dotnet restore tests/Meridian.Tests/Meridian.Tests.csproj -p:EnableWindowsTargeting=true -m:1 --verbosity minimal` | Completed for the 45-project graph. |
| `dotnet build tests/Meridian.Tests/Meridian.Tests.csproj -c Release --no-restore -m:1 -p:UseSharedCompilation=false -p:EnableWindowsTargeting=true` | Blocked before tests: Contracts compiler exited 137; the first attempt also encountered local disk exhaustion. |
| Bounded serial `dotnet build src/Meridian.Contracts/Meridian.Contracts.csproj -c Release --no-restore -m:1 -p:UseSharedCompilation=false` | After reclaiming only this task's failed temporary fetch and shutting down build servers: a 1 GiB managed heap reported out-of-memory; 1.5 GiB with `DOTNET_GCConserveMemory=9` and 2 GiB limits still exited 137. No C# pass or test count claimed. |
| `node ./scripts/run-vitest-stable.mjs --run src/components/meridian/account-bond-tools.test.tsx src/components/meridian/account-bond-risk-result.test.tsx` (dashboard directory) | 21 discovered, 21 passed, 0 failed, 0 skipped in the final focused run. |
| Focused ESLint on the five changed browser files | Passed without diagnostics. |
| `NODE_OPTIONS=--max-old-space-size=2048 npm --prefix src/Meridian.Ui/dashboard run build` | Generated-contract/design-system checks and workstation governance passed; TypeScript compilation was killed with exit 137 before the Vite build. Full browser build is not claimed. |
| Rendered `AccountBondTools` with production styles and actual HTTP adapter | Keyboard authoring, request strings, USD/EUR separation, missing CAD values, interaction, editing and new/legacy reopening passed at 1366×768 and 900×1000; no browser errors or page overflow. Controlled synthetic responses verify interaction and rendering, not server calculations or storage. |
| Solution-mode `dotnet format whitespace Meridian.sln --verify-no-changes --no-restore --include <six changed C# files>` | Blocked by named-pipe socket permission. The repository hook's folder-mode equivalent is checked separately. |
| `dotnet format whitespace . --folder --verify-no-changes --include <six changed C# files>` | Passed after correcting formatting in the new HTTP test fixture. |
| `python build/scripts/docs/validate-roadmap-registry.py --summary` | 0 errors, 0 warnings. |
| `python3 -m unittest tests/scripts/test_run_maintained_generation.py tests/scripts/test_generated_output_delivery.py` | 37 passed, 0 failed, 0 skipped; includes allocation, exact-content, protected restoration, convergence, symlink and mode checks. |
| `python build/scripts/ci/check-file-size.py`; `check-inline-sha256.py`; `check-test-skip-register.py` | All three fast ratchets passed; no baseline was relaxed. |
| `python build/python/cli/buildctl.py regen --fix --docs-only` after immutable-byte reuse | Completed and converged; all required producers and 31 core documentation checks passed. The existing optional UML renderer could not run because Docker is absent. Generation protections remained enabled. |

The browser fixture makes one analytical POST and three retained-result GETs. It invokes no holdings
acceptance or financial action endpoint. The independent HTTP tests use the real authorized route,
bond pricing, portfolio orchestration and file snapshot store; their execution status must be read
from hosted results, not inferred from the browser fixture.

The local resource fallback follows `CLAUDE.md` and `AGENTS.md` Agent Workflow item 7:
`buildctl.py validation-status --summary` and `dotnet build-server shutdown` were run before bounded
retries; repository guidance permits publishing a draft for hosted validation when local proof
remains unreliable. `gh` has no authenticated session here, so manual Targeted Test dispatch is
unavailable through that CLI. Normal draft-PR CI remains the integration authority. No hook,
ratchet, branch rule or required hosted check is bypassed.

Full `buildctl.py regen --fix` was also terminated at its browser build. Documentation regeneration
uses its supported `--docs-only` profile, which explicitly leaves browser validation in that lane;
the browser build limitation remains outstanding rather than being converted into a passing check.
The roadmap generator also proposed the new `W10-STRESS-001` row in the protected charter status
table. That single generated row was separately reviewed and retained; handwritten charter prose,
the generation protection policy and all permissions remain unchanged.

The separate automated review inspected financial units, source pinning, calibration, coverage,
attribution, retention, authorization, cancellation and browser scope isolation. It found no
unresolved material defect in that reviewed slice. It independently recomputed the five-year
oracle with 45-digit Python `Decimal.exp`; this is not independent human approval.
Published-tree hook results and hosted CI status are recorded in the draft PR, keeping this local
evidence checkpoint distinct from later integration results.

## What remains unchanged

Retain the current quote/invoice normalizer; Security Master/curve ownership; full instrument
pricing and version dispatch; contractual cashflow engine; ALM liability discount basis;
native-currency treasury rules; margin principal/maintenance distinctions; write-once bond
workspace storage; ledger immutability and accounting policy; and separate execution admission.
These provide most of the selected capability and have independent consumers.

## Deferred and rejected alternatives

- A new universal simulation engine is rejected for this batch: existing owners already support
  the selected calculation and would otherwise be duplicated.
- Full derivative stress, probability distributions, defaults/recoveries and regulatory capital
  are deferred until their inputs, units, models and validation are defensible.
- Historical current-portfolio replay is deferred pending factor comparability and retained data
  mapping. Historical strategy results are not a substitute.
- Cash-delay scenarios remain separate from actual/evidenced receipt-date changes. Native cash
  UI and currency-minor-unit precision deserve a focused next batch.
- New bond-run history/compare/verify APIs and WPF authoring are deferred to keep this PR reviewable.
- Automatically generating financial actions from scenario results is excluded by design.

## Recommended next batch and open decisions

The strongest next batch is **native liquidity visibility and hypothetical receipt-delay
comparison**: first expose existing currency ladders, allocations and residuals; resolve versioned
currency rounding; then add explicit hypothetical timing overlays on a frozen baseline using the
same ladder owner. Demonstrate USD/EUR shortfalls, partial receipts, delays beyond the horizon,
trough date/amount, retained alternatives and unchanged source cash.

Foundations after that are baseline-quality disclosure and reusable retained baselines; strategic
capabilities are financing obligations joined to cash, proposed position alternatives and historical
factor replay. European option scenarios and calibrated Monte Carlo remain experiments. Open
financial decisions include supported credit/default assumptions, callable/OAS methodology,
cross-currency conversion and transfers, available-cash restrictions, collateral eligibility,
financing cash dates and the permissible meaning of a risk-threshold recommendation.

Independent human review is required. Do not merge. No production financial records were modified,
no real financial accounts were connected, no live financial transactions were performed, and no
hypothetical result was used to authorize actual financial activity.
