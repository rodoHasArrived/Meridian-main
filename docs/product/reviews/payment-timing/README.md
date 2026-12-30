# Which payments can the account absorb?

**Level 2 product assessment · 29 December 2026 · Draft for independent review**

The strongest immediate use of Meridian's retained financial history is to challenge a proposed action before it changes the books. A USD 60,000 payment in our synthetic account fits the base case and fails a receipt delay despite identical ending cash. The principal can inspect the limiting day, test waiting, or evaluate a split without creating another transaction. This branch implements that test and the accompanying balance replay in the existing account asset-liability panel.

[Sixty scored opportunities](portfolio.md) · [Method, demonstration and review](verification.md) · [Previous investigation](../../financial-workflow-investigation.md)

## Baseline and boundaries

Started codex/decision-evidence from fetched origin/main 9cdaf29fe0a25b480a112dbed6d2c05f1ee4121a (#5037). This is a dated discovery record. The [product direction](../../README.md) puts reconciled holdings, entity books, decision records and then bounded execution first. The [program registry](../../../roadmap/data/program-state.yml) includes W10 bond, reconciliation, performance, provenance and close work. This assessment makes no delivery commitments. [ADR 017](../../../adr/017-modular-operational-monolith.md) supports reuse of domain-owned read models. ADR 025's schedule kernel is proposed. This slice consumes dates already calculated by the owning engine.

Recent merges #5037, #5036 and #5035 add ALM funding dates, exact decimal parsing reuse and single read-only broker balance acceptance. The prior [portfolio](../../financial-opportunities.md) already envisioned forward reserve capacity and the [receipt study](../../receipt-dependency-review.md) considers missing receipts. This work asks the inverse question under multiple paths and reconciles their entire series. Existing funding resilience and retained receipt omission tests should remain alongside it. Current issue search found historical position metadata, typed schedule validation, W10-PERF, W10-SEAM, W10-RECON, W10-MARK, W10-PROV and WPF parity open. At discovery, draft work included approval and cash-flow recovery, coverage-sized loan repayments and strategy monitoring comparisons. Open private asset and strategy governance changes were also relevant. None was treated as merged. Recheck their status before planning adjacent work.

Evidence keys in the portfolio map to these inspected source locations under `src/Meridian.`. These are static implementation observations unless the verification record names a test.

| Key | Existing code and what it establishes | Limit |
|---|---|---|
| A | Instruments/FixedIncome/AssetLiabilityEngine.cs, Ladder and RetainedFunding. Groups signed cash by day, computes native reserve gaps and individual receipt dependence | Completeness concerns modeled flows. It does not prove bank availability |
| F | Contracts/FixedIncome/RetainedFundingDtos.cs and AssetLiabilityDtos.cs, Ui.Shared/Endpoints/BondWorkflowEndpoints.cs ExactDecimalConverter, Ui/dashboard/src/components/meridian/retained-funding.tsx and funding-stress-evidence.tsx | String amounts and individual stress movements exist. A reader still has to compare dates across separate tables at baseline |
| S | Ui.Shared/Services/PortfolioCashLadderReadService.cs LoadPositionsAsync and Instruments/AssetOperations/PortfolioCashLadderEngine.cs use held Security Master IDs, quantities and projection records | No unit-quantity fallback. PortfolioRecords/Accounts/AccountBondHoldingsSource.cs rejects unscoped reads. No default registration for portfolio holdings or capital schedules found |
| C | Instruments/AssetOperations/AccountCashForecastEngine.V2.cs BuildV2 joins actuals, expectations, revisions and gross allocations. Ui.Shared/Services/PortfolioLedgerCashBalanceProvider.cs reads actual ledger views | Consolidated cash can cross book boundaries. An account forecast requires its own accepted evidence |
| L | Storage/Ledger/LedgerEconomicEventCoverageService.cs GetAsync and ListEntityBooksAsync, Ledger/OpenLotReliefService.cs | A coverage result is insufficient authority to relieve a lot or post |
| D | Infrastructure/Adapters/Core/GapAnalysis/DataQualityMonitor.cs CalculateScoreAsync and GetCachedInputEvidence, Storage/Maintenance/MarketDataRetentionSweep.cs | Provider quality and retained history do not guarantee a usable quote at a specific decision time |
| B | Backtesting/WalkForward/WalkForwardService.cs BuildWindows and RunAsync | Held-out windows do not eliminate selection bias from repeated research |
| T | Strategies/Services/InvestmentThesisService.cs StateAsync, ReviseAsync, LinkCandidateAsync and GetForRunAsync | Run linkage alone leaves fills and booked outcomes unresolved |
| E | Execution/Adapters/OmsGovernedExecutionOrderGateway.cs Mode and ValidateOrderAsync, Ui.Shared/Services/BrokeragePortfolioSyncService.AccountState.cs | Broker capabilities and paper state cannot establish live fills |
| G | Execution/Services/PaperSessionPersistenceService.OrderRouting.cs and the governed gateway | Keep approval, risk and simulated intent distinct |
| R | FinancialOperations/Reconciliation/Financing/BorrowFeeChecker.cs AddChargedFee and Check, Ui.Shared/Services/BrokerFinancingCapacity.cs | Comparing charges to the same provider is a consistency check |
| K | Ui.Shared/Services/CollateralExposureService.cs ExposureSnapshot and ThresholdSeverity | Exposure does not prove collateral release rights |
| N | Reporting/NavAttributionService.cs AttributeAsync, NavComponent and NavBreakdown | Preserve unexplained return and distinguish carrying amounts from marks |
| O | Optimization/CashFlowMatching/CashFlowMatchingOptimizer.cs MatchingInstrument and MatchingLiability | Caller supplies per-unit economics. A feasible allocation covers only declared constraints |

Desktop Wpf/Services/CashFinancingReadService.cs adapts treasury into seven-day projections. No desktop parity claim. Existing tests under tests/Meridian.Tests include FixedIncome/AssetLiabilityFundingStressTests, AssetOperations/PortfolioCashLadderLiquidityTests and Integration/ProviderGoldenPathTransactionLedgerReconciliationTests. The account analysis and retained funding React tests exercise different boundaries from those engine tests.

## Independent discovery passes

### A · Decisions and user needs

These are job hypotheses. Each institutional comparison describes a class of tool a user might otherwise assemble or license. Only the manual comparison burden is demonstrated here. No pricing, interview evidence or market-wide absence is assumed.

| User | Recurring decision and fragile handoff | Question and candidate automation | Institutional comparator |
|---|---|---|---|
| Individual investor | Move cash after checking a broker total and bills by hand | What can leave without a later shortfall? Test 1 | Cash forecast |
| Active trader | Size partial fills across tickets and settlement dates | Which remaining fill breaks reserve? Bound 10 | OMS simulator |
| Quant researcher | Copy test folds into a notebook, leaking positions | Where does settlement cross a fold? Mark 19 | Research pipeline |
| Portfolio manager | Reconcile targets and borrow bills manually | Does carry consume the target? Solve 5 | Net attribution |
| Investment accountant | Match accruals to bank nets by amount | Which withholding explains the difference? Trace 24 | Investment subledger |
| Financial analyst | Check revised data against old notes | When was the thesis first contradicted? Replay 25 | Point-in-time research |
| Treasury professional | Copy stress paths into daily sheets | Can an instalment move earlier? Compare 1 | Treasury management |
| Risk manager | Recalculate mandate weights after price disputes | Does a denominator change cause a breach? Bound 47 | Risk engine |
| Investment operations | Compare only final custody balances | Which two errors offset? Replay 14 | Position reconciliation |
| Insurance investment team | Align reset notices with payment schedules manually | Which fixing matters first? Rank 12 | Liability modeling |
| Family office | Inspect separate account and pledge reports | Is collateral reused? Deduplicate 15 within legal scope | Collateral control |
| Independent manager | Reconcile amended tickets to approved size | Which amendment changed intent? Aggregate 23 | Compliance monitoring |
| Financial developer | Copy a simulated ledger into tests | Where did cash diverge? Assert 52 | Multi-engine replay |
| Auditor | Reassemble expired policy files and order logs | Which version applied? Resolve 29 | Evidence archive |

### B · Alternatives and competitive test

[Arcesium](https://www.arcesium.com/opterra/treasury-management) already connects cash, financing and collateral. [Clearwater](https://go.clearwateranalytics.com/rs/672-XRS-516/images/Income%20Forecasting%20in%20Clearwater%20%282%29.pdf?version=0) describes forecasting from accounting inputs. [Aladdin](https://www.blackrock.com/aladdin/discover/blog/whole-portfolio-management-public-private-markets) addresses consistent exposure across public and private markets. Their breadth makes integration alone a weak sales claim. [IBKR](https://www.interactivebrokers.com/support/faq/content/risk-navigator-alternative-margin-calculator-1163244166) illustrates a strong hypothetical margin workflow. [Portfolio Performance](https://help.portfolio-performance.info/en/getting-started/measure-performance/) exposes calculation drill-down. [FactSet](https://insight.factset.com/hubfs/Resources/White%20Papers/%20Attributing_Return_for_FI_Portfolios_WP.pdf?t=1500058540652) provides a fixed-income attribution reference.

The testable niche is a principal who owns the input history and needs to challenge an account decision locally without replacing an existing broker or accounting system. A specialized quote or order tool would need dated liabilities, provenance and scoped custody inputs to reproduce this particular replay. Institutional suites may already support similar analyses. Compare time to reproduce the limiting date, unmatched inputs and hand-entered cells in the user's actual alternative before inferring a switching advantage. No evidence supports subscription savings or exclusive capability.

### C–T · Separate findings before ranking

| Pass | Evidence and inference | Product test or rejection |
|---|---|---|
| C Hidden data | A retains reserve-relative observations even on days with zero funding requirement | Remove a positive trough in 2. Peak-only checks miss it |
| D Combinations | S and L recover unit continuity, D and G can expire decisions, B and E expose settlement leakage | Each join changes a conclusion even when individual reports pass. Require shared dates and IDs |
| E Decisions | A and F support payment, sale and call cases. Financing, tax and collateral require separate terms | Start with a payment, then test post-fee size in 42. Reject a universal buy verdict |
| F Counterfactuals | T and B retain revisions and windows | Freeze knowledge, quotes, feasible alternatives and fees before 60. Label ex-post comparisons |
| G Discovery | A and R bound cash and quote validity. D and B bound usable experiment windows | For 51 compare incremental interest less recall cost. For 34 divide new admissible windows by licensed cost. Reject absent rights and zero denominators |
| H Attribution | N and L permit components linked to journal evidence | Parent change less signed children remains explicit residual. Revalue one input at a time in 6 and disclose order dependence |
| I Memory | T revisions and C corrections are stronger than notes | Store previous evidence, policy and corrective result by version in 56. Never auto-apply precedent |
| J Foresight | A dates, S terms and G approvals have different clocks | Merge by account and date with contractual, projected and contingent lanes. Alert only when a deadline changes 12 or 39 |
| K Trust | D scoring cannot certify a specific input. F retains amounts | State exact agreement, missing coverage and unresolved origin separately. Reject a universal trust grade |
| L Mobility | K exposure, R capacity and C cash carry different permissions | Restrict 15 and 50 to documented owner, currency, netting set, delay and eligibility. No inferred transfers |
| M Continuity | T links a thesis to a run. E and L require additional links | Carry immutable thesis revision, run, approval, order amendment, fill, settlement, journal and attribution IDs. Measure orphan rate at every step in 23 |
| N Compression | F displays one scenario at a time | In the demo avoid transcribing five base and five stress observations to compare two paths. No elapsed-time claim |
| O Configuration | A already accepts named stresses | Reuse bounded scenarios and one amount/date pair. Avoid arbitrary executable rules |
| P Local operation | A retained responses can be recomputed in browser memory | Test replay after disconnect once loaded. Snapshot access and licensing still gate retrieval. No full offline-host claim |
| Q First value | Current account panel accepts structured obligations, opening cash and stress JSON | Old runs lack movement evidence. Explain unavailable states. Pilot 21 before adding another workspace |
| R Compounding value | S identity, T revisions and L continuity become more valuable together | Track how many decisions can be reproduced after terms change and old identifiers retire. Stop if retention gaps dominate |
| S Reuse | Existing [acquisition work](../../../engineering/open-source-acquisition-2026-12-22.md) evaluates QLNet. [QuantLib](https://github.com/lballabio/QuantLib/blob/master/ql/cashflows/cashflows.cpp) offers cash-flow machinery and [OR-Tools](https://developers.google.com/optimization/cp/cp_solver) requires integer CP-SAT constraints | Reuse existing decimal primitives here. For 26 verify unit scaling, licenses and independent feasibility first |
| T Unconventional tests | [QuantConnect](https://www.quantconnect.com/docs/v2/writing-algorithms/reality-modeling/key-concepts) models execution frictions, [NautilusTrader](https://nautilustrader.io/docs/latest/concepts/execution/reconciliation/) documents venue reconciliation and [OpenBB](https://docs.openbb.co/odp/v4/python/extensions/providers) separates provider extensions | Combine release clocks and research windows for 22 and 54, reverse a margin call in 43 or find a minimal breach witness in 59. Reject magic inferred causes |

## Selection and commercial assessment

IDs refer to the [portfolio](portfolio.md). Overall ranks use the weighted total. Other shortlists prioritize the named attribute with qualitative tie breaks for data access, frequency and severity.

| Lens | IDs in order |
|---|---|
| Highest weighted value | 1, 2, 14, 24, 3, 8, 7, 52, 6, 12 |
| Differentiation | 1, 14, 24, 3, 7, 52, 5, 9, 10, 59 |
| Fast delivery | 2, 53, 21, 36, 11 |
| Existing infrastructure | 1, 2, 6, 21, 53 |
| Decisions | 1, 10, 5, 42, 55 |
| Error prevention | 8, 14, 24, 2, 3 |
| Unconventional | 59, 9, 43, 22, 60 |
| Long-term platform | 14, 7, 52, 8, 60 |
| Flagship hypotheses | 1 with 2, 14, 24 |

Why the leaders score well, and what could invalidate them

| ID | Judgment |
|---|---|
| 1 | Frequent cash allocation, high downside and an existing exact path make a short local demonstration possible. Coverage stops at the horizon |
| 2 | A cheap independent reconstruction detects otherwise invisible omissions. Matching inputs can still share errors |
| 14 | Checkpoint reconciliation directly supports the principal's first outcome. Its reach depends on dated custody history |
| 24 | Recurring net-income breaks cross three strong domains. Allocation ambiguity lowers feasibility |
| 3 | Reversals can undo an apparently resolved obligation. Bank-specific linkage increases upkeep |
| 8 | Carrying the wrong instrument forward can corrupt every subsequent lot. Requires versioned mapping |
| 7 | One correction can affect many recipients. Maintaining output manifests adds ongoing cost |
| 52 | Deterministic checkpoints can serve every strategy. A trustworthy simulation adapter is expensive |
| 6 | Reusing dated paths makes revision effects demonstrable. Separating interacting shocks still needs judgment |
| 12 | Concentrates time-sensitive review on near obligations. Missing rate bounds limit usefulness |

### Flagship tests and outcome roadmap

**First, payment timing (1 and 2).** The principal or treasurer currently compares isolated tables or rebuilds a spreadsheet to decide whether to defer a payment. The sheet must preserve stress dates, units and the exact version of the input history. The smallest useful trial is this branch's one account, one currency, one payment and all available stresses. Later connect confirmed account restrictions, funding quotes and approved alternative dates. An operator must be able to find the binding flow, explain the split and reject missing evidence on a blinded example. Compare errors and elapsed time against the existing sheet. Stop expansion if users mistake a conditional margin for authority or cannot obtain complete paths.

**Next, custody continuity (14 with 8 and 3).** An operations owner comparing end balances can miss a wrong intermediate position. Start with one account, two accepted statements and a signed movement list. Match canonical units by effective date, replay to each checkpoint and expose unknown differences. A terminal quote or final position export alone cannot supply this history. Meridian can combine S, C and L. Obtain historical identifiers and reliable statement cutoffs first. Pass when the operator locates seeded offsetting errors and no synthetic split becomes a trade. Expand to correction histories and report recalls only after measuring false positives on replay.

**Then, income evidence (24 with 11 and 17).** An accountant needs to distinguish a missing coupon from tax, lending substitution or late settlement. A bank net by itself is ambiguous. Join one scheduled coupon, one scoped allocation, deductions and journal legs. Use the same canonical checkpoint IDs as 14. Test gross 100, tax 15, net 85, partial receipts and reversals. Require exact residuals, no duplicate posting and operator agreement about which evidence is missing. Expand to cross-basis and servicer records once allocation coverage is measurable. Ambiguous references and tax policy require human review.

These phases are conditional experiments. First prove usefulness for one installation. An institution with an integrated treasury stack may see little reason to switch. A smaller office that already retains most inputs can trial replay alongside its existing systems without migrating custody. Measure onboarding failures, retained-path coverage, manual joins and incorrect interpretations before making a commercial claim. Long-term experiments in 7, 52 and 60 share immutable inputs, known-at versions and replay manifests. Defer them if retention, licensing or deterministic event identity fails.
