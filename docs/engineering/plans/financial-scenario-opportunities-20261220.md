# Financial scenario opportunity assessment — 2026-12-20

**Status:** Dated discovery and implementation-selection evidence; not a replacement roadmap

**Owner:** Risk / financial scenario engineering

**Reviewed:** 2026-12-20

**Time zone:** America/Phoenix

**Baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`

**Classification:** Level 2; independent human financial review required

This assessment accompanies [retained margin scenario exploration](retained-margin-scenario-exploration.md).
The earlier [financial scenario resilience](financial-scenario-resilience.md),
[margin cures and proposals](margin-stress-cure-and-proposals.md) and
[opportunity assessment](financial-scenario-opportunities.md) remain dated historical evidence.
The roadmap registry still owns delivery status. Source inspection in this document is not a
claim that every existing model was executed during this task; executed checks are recorded in
the accompanying implementation report.

## Executive assessment and selection

Meridian has useful bounded forward-looking models, including linear account stress, financing
sensitivity, reverse margin thresholds, hypothetical mitigations, scheduled bond revaluation and
multi-period asset-liability funding stress. Historical strategy backtesting is a separate
capability. A universal simulation engine would duplicate the existing calculation owners.

The selected gap is a complete analytical workflow: change assumptions against an old retained
margin baseline, retain a distinct revision, and compare explicitly selected scenarios only when
their economic inputs and evidence are identical. Before this change, `RunAsync` always resolves
the latest evidence; `GetAsync` retrieves an old result and `VerifyAsync` re-evaluates its original
assumptions. Neither operation lets an analyst author new assumptions on that old baseline.

This batch joins opportunities O01–O04 and the retention protection in O05. It deliberately keeps
model v3 arithmetic unchanged. Remaining correctness priorities are stronger instrument
applicability and clearer source completeness; freezing a baseline does not certify its quality.

## Baseline, governance and active work

The isolated checkout was clean before task changes. `origin/main` was fetched and matched
`ead94e5918cab13d6f59a82480c7d6f9a6380a7e`. Work uses
`codex/financial-scenario-resilience-20261220`; unrelated checkouts were preserved. The task uses
Deep Review, current `CLAUDE.md`/`AGENTS.md`, the repository test-writer skill, MDIF, ADR-017's
modular-monolith ownership, the shared API boundary and Level 2 human review requirements.

Open PR inspection preceded selection. The initial inventory included #4479 (cash-ladder
shortfall/settlement evidence), #4470 (capital-call funding), #4410 (retained contractual
optionality), #4428 (PIK/break-even), #4377 (revolving facilities), #4408 (economic comparisons),
#4427 (commission economics), #4466/#4469 (execution/research eligibility), #4382 (close evidence),
#4443 (WPF evidence), #4448 (dashboard controls), #4396 (cleanup), and #4480/#4383 (provider
reference work). Changed filenames were inspected; the selected Risk scenario files were not
owned by those lanes. Shared Contracts, Ui.Shared and dashboard projects still need integration
review. Liquidity and contractual-expansion work was excluded because closely related work is
already active. The publication report records the final overlap refresh.

Open issue searches for stress, margin and scenario terms found no dedicated open stress issue.
Relevant adjacent issues were #2612 (shared FundAccount/domain-rule ownership), #3509 (keyboard
and screen-reader access to chart/comparison evidence), and #2642 (shared close-readiness
authority). This implementation reuses existing account ownership, accessible tables/native
controls and shared APIs; it does not close or redefine those broader issues.

Recently integrated foundations include #4352 (margin cures/proposals), #4347 (ALM funding
stress), #4151 (combined bond stress), #4415 (put/rate sensitivity), #4229/#4328 (economic scenario
CLI), #4342 (MCP portfolio/cash reads), and #4423 (desktop margin integration). Existing roadmap
scopes `W10-STRESS-001`, `W10-ALM-001`, `W10-CFSCEN-001` and `W8-WPF-PARITY-001` remain distinct;
this batch does not declare their broader acceptance criteria complete.

## Financial ownership and capability matrix

Paths below are relative to `src/`. “Implemented” means inspected source and adjacent tests;
runtime evidence is separately enumerated in the implementation report.

| Capability / owner | Authoritative inputs and existing consumers | Demonstrated method / maturity | Boundary or missing join |
| --- | --- | --- | --- |
| Account observations — `Meridian.Ui.Shared/Services/MarginControlCenterReadService.cs`, `MarginControlStressBaselineSource.cs` | Retained statement artifact and its account/position records; Margin Control browser and WPF | Chooses latest retained artifact per provider/account, retains evidence path and account AsOf | Per-account observations are not a synchronized portfolio snapshot; activity quality and restrictions are richer in the source read model than the stress DTO |
| Linear stress — `Meridian.Risk/Scenarios/LinearAccountStressModel.cs` | Reported equity, cash, loan and signed position values | Model v3: uniform/symbol relative price shocks, modeled maintenance, constant-loan simple interest ACT/360 or ACT/365, reverse thresholds and cures | OCC options, foreign-currency and unvalued rows remain unsupported; generic non-OCC classification can admit economically unsuitable instruments |
| Proposed changes — `Meridian.Risk/Scenarios/MarginStressProposalModel.cs` | Copies of stress baselines, explicit deposits/withdrawals/additions/reductions | Same scenarios evaluated against hypothetical proposed state | No transaction costs, taxes or slippage; assumed borrowing is not availability; no order or money authority |
| Retention/orchestration — `Meridian.Risk/Scenarios/MarginStressScenarioService.cs`, `MarginStressRunStore.cs` | Server-side full baselines, assumptions, results and owners | Run/list/get/verify; model identity and input fingerprints; analysis-only files | New batch adds fixed-baseline revision and strict comparison; local consistency is not externally anchored audit proof |
| Bond revaluation — `Meridian.Instruments/FixedIncome/BondWorkflowService.cs`, `Meridian.Contracts/FixedIncome/BondWorkflowPricing.cs` | Security version, contractual schedule, curve/calendar pins, accepted holdings/quotes | Scheduled cashflow revaluation, rate/spread basis-point shifts and observed versus forecast floating resets | Not automatic option-adjusted exercise valuation; accepted face, price basis and currency must reconcile |
| Bond portfolio stress — `Meridian.Instruments/FixedIncome/BondPortfolioWorkflowServices.cs`, `BondPortfolioScenarioAnalysisBuilder.cs` | Supported accepted holdings and existing bond workflow | Joint rate/spread scenario, matched native-currency covered populations, factor contributions and interaction residual | Full replay needs retained source terms/curves/population; do not call excluded holdings zero |
| ALM — `Meridian.Instruments/FixedIncome/AssetLiabilityAnalysisService.cs`, `AssetLiabilityEngine.cs` | Accepted assets, explicit liability profiles/borrower arrangements, opening liquidity | v4 native-currency funding ladders, surplus/DV01, parallel/steepening/key-rate stresses, reinvestment, receipt delays/default receipt removal/liability stresses | Economic surplus is not accounting equity or regulatory capital; no cross-currency funding, endogenous exercise or guaranteed refinancing |
| Contract projection — `Meridian.Contracts/CashFlows/Arrangements/` | Versioned terms, selected option assumptions, curve/calendar pins | Deterministic schedules, call/prepay/put/rate sensitivity and retained evidence | Instrument-level projection; active #4410/#4428/#4377 expand adjacent capabilities |
| Portfolio liquidity — `Meridian.Instruments/AssetOperations/PortfolioCashLadderEngine*.cs`, `Meridian.Ui.Shared/Services/PortfolioCashLadderReadService*.cs` | Positions, cash, capital and contractual projections | Daily minimum, first reserve breach/recovery, maximum funding gap and fixed scenario choices; actual browser/API | Prior-period reconstruction uses current merged positions; not immutable historical portfolio replay; #4479 overlaps |
| Derivatives — `Meridian.Backtesting.Sdk/Strategies/OptionsOverwrite/BlackScholesCalculator.cs`, `Meridian.Instruments/Options/OptionProjectionService.cs` | Strategy spot/volatility inputs; option reference/series/chain data | Bounded European-call BSM/Greeks and solver in strategy context; reference projection elsewhere | No demonstrated general nonlinear portfolio stress or portfolio-margin engine; American/adjusted contracts need distinct review |
| Research/backtesting — `Meridian.Backtesting*` | Historical data and strategy execution assumptions | Historical strategy simulation | Does not establish observed historical shock replay against a retained current portfolio or a calibrated probabilistic forecast |
| Consumers — `Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.MarginStress.cs`, dashboard stress components, `Meridian.Ui.Services/Services/Margin/MarginAnalysisWorkspaces.cs` | Scoped shared API and retained analytical records | Browser author/run/open/verify; desktop one-scenario evaluation/list | New revision/comparison workflow is browser/shared API; desktop presentation parity remains deferred |
| Accounting/execution | Existing domain-owned ledger, posting, portfolio and governed order services | Actual records and action authority remain separate | No journal, order, borrowing, transfer or policy mutation is in the scenario call graph |

## Operating model and lifecycle

Existing DTOs already separate a baseline, scenario definition, execution and result. A retained
run contains full observations and assumptions, model identity and outcomes. An additive source
run ID supplies revision lineage without introducing a mutable universal scenario database.
Market shocks use existing relative-percent price semantics; financing rates and maintenance
requirements are declared assumptions. Existing proposals are copies of baseline state, not
orders. A horizon controls financing expense; this account model is not a simulation path through
time. Reverse thresholds/cures are model outputs and never transaction permission.

| User stage | Current/new workflow and evidence | Failure behavior / authority |
| --- | --- | --- |
| 1–2: Ask a question and choose scope | Margin Control shows accounts; stress covers the complete authorized account selection or complete saved baseline population | Current account selector is not allowed together with a retained source ID |
| 3: Establish baseline | Latest same-artifact account evidence, or server-retained full run baselines | Missing/hidden/corrupt source is refused; no silent fallback to current values |
| 4–5: Author assumptions | Named multi-scenario editor, symbol shocks, maintenance/financing/horizon and optional proposals | Invalid units/ranges/duplicates rejected; saved definitions explicitly restored before revision |
| 6–7: Choose method and validate | Existing model v3 and owner scope; supported instrument treatment remains visible | Unsupported instruments remain identifiable; source-quality completeness is not inferred |
| 8: Execute | Existing Risk model against one selected baseline set, cancellation propagated | No partial scenario set returned as success |
| 9–10: Inspect results and thresholds | Per-position changes, per-account equity/headroom/financing, native totals, limitations/cures | Missing metrics stay unavailable; thresholds are hypothetical |
| 11: Compare alternatives | Explicit reference/candidate runs and scenario names; candidate minus reference | Mismatched model, account population, owner, currency, AsOf, inputs or source evidence suppresses all deltas |
| 12–13: Investigate and mitigate | Existing position contributions, financing effects and proposal comparisons | Whole-scenario deltas are not causal factor attribution; proposed changes remain analytical |
| 14–15: Retain/reopen/revise | New write-once result, optional source lineage, original bytes preserved | Unsupported legacy models remain readable; revised execution requires current compatible model |
| 16: Prepare an action elsewhere | No new link confers authority; existing governed workflows remain owners | A scenario cannot submit an order, transfer, journal, borrowing or production-limit change |

The eliminated manual step is reconstructing old observations and assumptions in an external
spreadsheet solely to compare revised account stress. This is a demonstrated workflow change,
not a measured productivity saving. Rich Monte Carlo research and bespoke institutional capital
models should remain external until inputs, methodology and an appropriate integration contract
justify bringing them into Meridian.

## Independent investigative passes and professional perspectives

Two independent automated discovery lanes examined materially different concerns: financial
models/ownership and user workflow/baseline/retention. Root inspected integration, active PRs,
governance and implementation contracts. A separate skeptical automated review follows
implementation. These activities do not replace independent human financial review.

| Passes | Evidence and disposition |
| --- | --- |
| A/B/U — authoring, baseline, reproducibility | Traced current Run/Get/Verify, saved JSON and browser state. Selected frozen-baseline revision, lineage and comparison |
| C/D/Q — factors, fixed income, attribution | Inspected bond workflow pricing, combined rate/spread builder and ALM. Preserve full scheduled revaluation and explicit interaction residual; portfolio replay packet is Next |
| E/F — derivatives and credit | Inspected strategy BSM, option reference projection and ALM default receipt removal. Nonlinear general portfolio support and principal-based timed recovery require further economic contracts |
| G/H/I/N — aggregation, leverage, margin, inverse stress | Inspected native totals, constant-loan financing, modeled maintenance and exact thresholds/cures. Reuse arithmetic and expose its limits |
| J/K — liquidity and paths | Inspected daily cash-ladder trough and ALM multi-period stress. Avoid duplicating active #4479 and contractual lanes |
| L/M — statistical and historical replay | No general calibrated Monte Carlo or current-portfolio factor-replay owner located in scoped search. Treat as experiments/data-dependent work |
| O/P/R/S — proposals, mitigation, policy, statements | Existing hypothetical proposal model can compare adjustments. Keep risk policy, posting and transaction authorization separate; do not infer accounting recognition |
| T — visualization | Existing result tables answer account/native-currency questions; new side-by-side compatibility-aware comparison is sufficient. A decorative chart would add no validation |
| V/W — model review and operations | Require independent numerical oracles, exact version eligibility, cancellation and create-only retention. No throughput claim without a benchmark |
| X/Y/Z — ownership, innovation and economics | Reuse one scenario service, retained inputs and shared endpoint; identify source-quality-aware stress and provider-sensitive baseline comparison as differentiated next work; use proportionate external documentation principles |

The individual investor and portfolio manager need comparable loss estimates without source
drift. The risk manager needs scope and incomplete-coverage disclosure. Fixed-income and
quantitative analysts need instrument-appropriate valuation and retained calibration inputs.
Treasury and financing specialists need currency-specific funding dates and expense assumptions.
Accountants need economic outcomes separated from recognition; operations needs contingent
obligations distinguished from confirmed cash. Traders need proposal cost/availability assumptions
without new execution authority. Auditors need inspectable model/input lineage. Architects and
solo developers benefit from reusing financial owners. Designers need an explicit saved-baseline
choice and clear incompatibility states. These are design perspectives, not invented interviews
or measured demand.

## Fourteen representative financial challenges

Expected values below are independently derived. Existing tests cited here are evidence of
intended behavior; only checks in the implementation report have verified execution results.

| Challenge / question | Conditions and independent expectation | Evidence / boundary / required acceptance |
| --- | --- | --- |
| 1. Leveraged equity decline | Assets 150,000, loan 50,000, equity 100,000; -20% assets -> 120,000, equity 70,000, 30% equity loss | `LinearAccountStressModelTests`; liability stays 50,000 and no actual mutation |
| 2. Borrowing cost increase | Principal 200,000, simple annual 5% -> 7.5%: 10,000 -> 15,000, delta 5,000 | Existing financing test; actual fees/compounding/refinancing availability excluded |
| 3. Reverse margin threshold | V - 50,000 = 30% V -> V 71,428.57142857; decline 52.38095238% from 150,000 | Existing reverse-threshold test; modeled maintenance, not broker liquidation behavior |
| 4. Rate plus credit widening | One-year zero, initial DF1, face1m; +100bp rate -> 990,049.833749; +200bp spread -> 980,198.673307; combined -> 970,445.533549; interaction +197.026493 | Continuous-discount `BondWorkflowPricing`; existing independent five-year oracle in `BondPortfolioCombinedStressPricingTests`; no option-adjusted claim |
| 5. Curve steepening | Two payments1,000 at one/three ACT365 years; shifts0/+200bp from DF1: PV1,000+1,000 exp(-.02*3)=1,941.764533584 | ALM pillar interpolation/full revaluation; supported schedules only |
| 6. Native funding shortfall | Illustrative independent fixture: USD100k -30k=70k; EUR50k -60k=-10k | Analogous `AssetLiabilityFundingStressTests.Stresses_FundEachCurrencyOnlyFromItsOwnCash` uses USD101k and EUR-15k; both preserve no implicit conversion/transfer |
| 7. Delayed receipt | Opening50, receipt100 day5, payment100 day10 -> minimum50; receipt delayed to day15 -> minimum-50/final50 | Existing delayed-receipt funding stress; only the receipt moves, obligations still due |
| 8. Interim settlement trough | Opening100k, reserve10k, outflow150k day3, inflow150k day6 -> minimum-50k, funding need60k, final100k | `PortfolioCashLadderLiquidityTests.DailyMinimumSurvivesRecoveryAndRebucketing`; #4479 owns adjacent evidence |
| 9. Revised loss on frozen evidence | Original150k/100k/50k; -20% equity70k, -30% equity55k. Later180k/130k/50k latest -30% equity76k | New service and HTTP workflow tests; frozen-source read cannot consult latest; original artifact unchanged |
| 10. Combined price and financing comparison | Original loan50k; 365day ACT365 cost5%=2,500 vs7.5%=3,750. -20%/-30% equity delta-15k; maintenance25% gives headroom delta-11,250; after interest delta-12,500 | New comparison tests; horizon/rate assumptions explicit, no double-counting expense in pre-financing equity |
| 11. Unsupported option and missing loan | Stock10k, option2k, cash8k =>20k equity; stock-10% gives19k with option held unchanged/Partial. Unknown loan keeps financing null | Existing/new tests; incomplete model coverage is not a complete loss estimate, null is not zero |
| 12. Changed provider evidence or ownership | Equal inputs but different evidence path/owner, model, account population or currency | New mismatch tests; no financial deltas; both sides must be currently authorized |
| 13. Legacy/corrupt/interrupted run | Invalid fingerprint/result, old model, malformed JSON, cancellation or concurrent identical run IDs | New validation/retention tests; original readable where valid, no reinterpretation/overwrite/partial success |
| 14. Proposed sale or cash deposit | Existing proposal copies one baseline and applies cash/position change before evaluating same scenarios | `MarginStressCureAndProposalTests`, service proposal tests; no trade execution/collateral movement, costs remain excluded |

Floating-rate assets versus liabilities, borrower recovery, and nonlinear option shocks remain
methodology questions in the opportunity portfolio. They are not relabeled as newly validated
capabilities by these fixtures.

## Opportunity portfolio

Benefit is a reasoned value hypothesis unless demonstrated in the selected workflow. Effort is
relative development/ongoing-maintenance judgment, not a time estimate. Every row identifies a
smallest useful acceptance and a concrete reason to reject or defer it.

| ID / verb-first title / beneficiary | Financial question and evidence | Capability, owner, method and required inputs | Benefit; tradeoff; dependency; effort (dev/maint) | Smallest acceptance / rejection criterion |
| --- | --- | --- | --- | --- |
| O01 Reuse a retained baseline — investor/PM | Did assumptions or later data change my loss? Run always read latest | Risk source-run selector reuses complete saved inputs/owners and model | Controlled counterfactual; validate old records; current version; M/L | Old150k source still yields55k at-30% after refresh; reject hidden latest fallback |
| O02 Compare compatible saved runs — risk reviewer | Which alternative has less equity/headroom? No cross-run contract | Risk pairs explicit scenario names, exact same evidence/population/model; candidate-reference decimal deltas | Explainable alternatives; intentionally strict eligibility; O01; M/L |70k vs55k ->-15k; mismatches emit reasons/no deltas; reject mixed populations |
| O03 Resume saved authoring — analyst | Can I revise every saved assumption without rekeying? Open only showed output | Browser restores scenario rates/horizon/overrides/proposals/note and explicit source choice | Less transcription; asynchronous state risk; O01 API; M/L | Open/use source/edit/retain round trip with current scopes; reject partial restoration or stale responses |
| O04 Preserve run lineage — auditor | Which evidence produced a revision? No parent field | Optional source ID on request/run/summary; immutable runs serve as revisions | Inspectable ancestry with no new scenario DB; model compatibility; L/L | Parent bytes unchanged, omitted legacy field; reject mutation of historical runs |
| O05 Preserve create-only retention — operator | Can simultaneous saves replace a historical result? Check-then-write race | Risk store stages full JSON then atomically creates final file; cancellation checkpoints | Immutable artifacts under concurrency; disk durability boundary; existing AtomicFileWriter; M/L | Two writers same ID yield one complete winner/one refusal; reject partial success or overwrite |
| O06 Retain instrument applicability — financial architect | Is a direct price shock appropriate to this asset? Generic non-OCC fallback | Security Master identity/terms feed explicit Risk eligibility; unknown/nonlinear rows unavailable | Highest remaining correctness value; source-contract/model-version work; M-H/M | Future/option/bond cannot inherit unsupported equity behavior; reject symbol-only inference |
| O07 Expose evidence quality and timing — risk/operations | Does model coverage conceal incomplete sources? Quality not in stress baseline | Retain source certification/activity completeness and timestamp range separately from model coverage | Honest uncertainty; avoid invented freshness limits; source DTO/versioning; M/L | Known partial/stale source visible despite Complete model treatment; reject inferred certification |
| O08 Plot a bounded stress grid — investor/financing | How fast does headroom erode with price/rate moves? Point model exists | Small explicit grid through existing evaluator, same baseline, native units | Interactive threshold exploration; size cap/cache/cancellation; O01; M/L-M | Every cell matches independent fixture; no interpolated certainty or missing-as-zero |
| O09 Complete desktop revision parity — WPF analyst | Can desktop reopen/revise/compare? Workspace only lists/runs | Shared client/workspace uses same endpoints and DTOs; no formulas in WPF | Coequal workflow; Windows runtime gate; O01–O04; M/L | Equivalent scoped frozen revision and comparison; reject duplicated calculator |
| O10 Surface unreadable retained artifacts — operator | Is list absence genuine? Store count currently discarded | Add bounded list diagnostic/count through existing store/service/UI | More reliable evidence discovery; compatibility additive; L/L | Readable results and explicit unreadable count; reject silently treating errors as empty history |
| O11 Export comparison evidence — auditor | Can another reviewer reproduce the pair offline? Runs retained locally | Package original baselines/scenarios/results/model plus chosen pair | Portable review; format/version burden; existing export patterns; M/M | Package identifies exact originals, replay requires no live reads; reject local hash as external audit attestation |
| O12 Retain bond stress inputs — fixed-income analyst | Can results survive curve/security corrections? Pins alone may need mutable stores | Bond owner packages terms, calendars, curves, accepted population and method | Financially useful reproducibility; sizeable retained dependencies; H/M | Reproduce full revaluation after source changes; reject IDs without sufficient inputs |
| O13 Retain liquidity scenario inputs — treasury/auditor | Can I reopen the exact old funding ladder? Prior reconstruction uses current positions | Cash-ladder owner retains cash, positions, obligations and terms | Trustworthy decision history; coordinate #4479 and temporal model; M-H/M | Later positions cannot change retained minimum/date; reject snapshot completeness claims without sources |
| O14 Delay selected contractual receipts — treasury | Which receipt delay creates the funding need? ALM has bounded stress | Explicit overlay over retained cash-ladder events, date/amount identity preserved | Actionable cash timing; projected versus confirmed distinction; O13/#4479; M/M | Independent min/funding-date fixture; reject delayed liabilities treated as free funding |
| O15 Preserve native funding pockets — treasury | Can each currency meet its obligations? Some lane already separates currencies | Reuse native ladders plus explicit account restrictions, no implicit FX | Visible trapped cash; ownership/transfer assumptions; M/M | EUR10k deficit survives USD surplus; reject1:1 netting or shared-collateral inference |
| O16 Add proposal costs — PM/trader | Does mitigation still help after costs? Reported-value model excludes them | Explicit same-currency fees/slippage reduce hypothetical cash once | Better decision preview; no fabricated broker pricing; proposal version; M/L | Declared100 fee reduces equity100 once; reject inferred funding/transaction availability |
| O17 Add timed principal recovery — credit/treasury | What funds arrive after a default? ALM currently removes positive receipts | Principal-based stated recovery percent/date in ALM, separated from market/ledger effects | Funding resilience; principal/right/priority semantics; M/M | Known principal×recovery on explicit day, no short-obligation erasure; reject market-value recovery without basis |
| O18 Link floating asset and debt resets — financing | Does higher income offset higher expense, and when? Owners exist separately | Reuse contractual schedules/curves with observed/forecast reset dates, one currency | Financing-adjusted cash view; authoritative borrower terms; #4377/#4428; H/M | Independently reconcile interest/date/principal components; reject current-rate-for-all-periods shortcut |
| O19 Replay historical factor observations — PM/quant | How would this baseline respond to a past episode? Backtest differs | Retained two-date market-factor observations mapped to approved evaluators | Reproducible stress context; licensing/mapping/history gaps; H/M | Typed factor movement reproduces synthetic oracle; reject fabricated pre-inception observations/probabilities |
| O20 Revalue a bounded option family — options analyst | What is joint spot/IV/expiry exposure? BSM is strategy-specific | Approved shared European vanilla owner, exact multiplier/spot/IV/time/rate | Real nonlinear behavior; American/adjusted economics unresolved; H/M-H | Independent prices/Greeks/expiry boundary and unavailable inputs; reject universal derivative support claim |
| O21 Compare provider-sensitive baselines — data-quality/risk | How much result disagreement arises from source observations? Providers may disagree | Separate-baseline diagnostic workflow showing input difference and outcome sensitivity | Differentiated reconciliation insight; must not use assumption-only compare semantics; M-H/M | Explicitly attribute data differences without declaring a true provider; reject unexplained preferred source |
| O22 Preview correction impact — instrument/research analyst | Would corrected terms alter prior decisions? Historical evidence must remain | Existing Security Master version/correction relationships plus new explicit counterfactual run | Explains corrections without overwriting history; frozen input packages; H/M | Original and correction counterfactual separate, change cause inspectable; reject retroactive rewrite |
| O23 Attach scenario evidence to a review — risk officer | Was the stress considered before approval? Review ownership exists elsewhere | Link retained run/pair as advisory review evidence, no policy/order mutation | Governed decision context; eligibility/expiry policy requires owner decision; M/M | Reviewer sees exact baseline/method/limits; reject automatic trading/limit change |
| O24 Test stochastic model properties — quant | How much do sampling assumptions affect uncertainty? No calibrated owner found | Isolated seeded experiment with declared parameters, analytical moments/convergence | Research learning; data/calibration and model risk high; H/H | Independent moment/quantile checks and limitations; reject product forecast from path count alone |

## Ranked priorities and economics

Strategic importance and implementation order differ: applicability is a stronger remaining
financial-correctness need, but the chosen revision workflow could safely reuse established
models without resolving security-classification policy in this PR.

| Rank / stage | Recommendation | Why now or why deferred | Observable acceptance / principal tradeoff |
| --- | --- | --- | --- |
| 1 — Now | O01–O05 retained revision/comparison workflow | Highest reuse and complete user path; independent arithmetic and existing owners available | Frozen55k vs fresh76k distinguished, original immutable, compatible delta-15k; strict comparison rejects changed baselines |
| 2 — Next | O06/O07 instrument applicability plus source posture | Prevent inappropriate confidence in linear/model coverage | Source quality distinct from supported economics; unknown classes explicitly unavailable; requires versioned compatibility |
| 3 — Next | O12 portable bond stress evidence | Makes full revaluation reviewable after market/security change | Exact held population, terms/curves/calendars survive refresh; storage and replay dependency cost |
| 4 — Next after adjacent PRs | O13–O15 liquidity retention and selected receipt delays | High prospective treasury value; daily trough method already useful | Native minima and first breach reproduce on same retained inputs; coordinate active cash-ladder ownership |
| 5 — Next | O08/O09 bounded stress grid and desktop parity | Broadens consumption without another financial engine | Every point/server result and desktop run shares same baseline; UI size/accessibility/Windows validation cost |
| 6 — Later / Experiment | O19 historical factors, then O20/O24 bounded nonlinear/statistical research | Strategic breadth, but source mapping and calibration are prerequisites | Retained compatible observations and independent numerical properties; no predictive or comprehensive-coverage claim |

O10 is a small operational follow-up suitable with the next retention change; O11 fits portable
evidence work. O16–O18 need explicit cost, principal and reset contracts. O21/O22 are differentiated
research/reconciliation extensions after frozen-input evidence is reliable. O23 requires an
explicit review-policy decision before making evidence mandatory.

### Rejected, narrowed and unchanged

- Reject a new universal engine or separate authoritative portfolio store: existing bounded
  owners already compute the selected questions, and duplication adds reconciliation work.
- Reject summing currencies, derivative notionals or incomplete portfolio intersections as if
  comparable money. Explicit conversion, collateral and funding authority are prerequisites.
- Reject automatic execution from a favorable scenario and automatic impairment recognition
  from a modeled credit loss. Existing execution/accounting authority remains unchanged.
- Narrow saved libraries to immutable run lineage and restored assumptions; no mutable template
  database or generic event language is required for this user workflow.
- Defer Monte Carlo, broad options and historical replay until defensible input/calibration and
  instrument mapping contracts exist. More simulated paths do not validate a model.
- Leave scheduled bond pricing, ALM native-currency separation, existing margin model v3 math,
  reverse/cure/proposal formulas, historical fingerprints, actual-record ownership, review gates
  and live-transaction controls unchanged.

## External design benchmark

The Basel Committee's [Stress testing principles](https://www.bis.org/publications/201810-guidelines-stress-testing-principles)
and [consolidated RMA30 text](https://www.bis.org/committees/bcbs/basel-consolidated-guidelines/module/rma/30)
provide a proportionate benchmark for documented objectives, inspectable assumptions/limitations,
credible challenge and maintained methodology. They do not establish that institutional bank
rules apply to Meridian, that this implementation satisfies regulatory capital requirements, or
that these model outputs predict investment outcomes. This batch uses their documentation and
review discipline without importing institutional infrastructure.

## Recommended next batch and open decisions

Implement source-quality and instrument-applicability evidence together (O06/O07), then add a
small bounded same-baseline sensitivity grid (O08) only for approved economic families. This
should expose source observation age/coverage separately from model support, preserve unmodeled
positions and pin the resulting method/input revision. Read-only research must first establish
how statement positions resolve canonical instruments and how legacy runs remain interpretable.

Open decisions include approved linear instrument families, treatment of incomplete statement
positions, freshness policy ownership, reporting-currency conversion/transfer assumptions,
retained model-version dispatch, recovery principal/rights, option exercise style, financing reset
terms, and required review-evidence policies. These decisions do not block the narrowly scoped
frozen-baseline comparison, whose limitations remain visible.
