# Who owns session transaction costs?

**Status:** draft review record
**Owner:** core-team
**Reviewed:** 2027-01-01

This Level 2 review began at `origin/main` commit `5e0aac67a3fa4e960311f2983a46a8536db45e26`.
Characterization preceded the production edit on `a4a112350bef9ae0bb7c0767342d048ecc3624f4`.
The final base is `ecb0945c27d3e6a6093a9f1e712e168f6403d3bb`. The reporter, its SDK and
the three affected test sources were identical across these upstream revisions.
The characterization suite ran again on the final base before comparing the implementations.
The change supports [W15 decision review](../../roadmap/data/program-state.yml). A reviewer comparing
a strategy's costs with its fills needs to know how much principal had a reported commission.
The same question should have the same answer for the session and for one symbol.

## What the source establishes

Names below identify code at the reviewed revision. The ownership classifications are an
interpretation of the writers, readers and checks in that code. The investigation traced source,
tests and history. It did not inspect deployed books or certify a broker.

| Concept | Writer, record and reader | Why keep the distinction |
|---|---|---|
| Strategy ID, revision, inputs | `ScopedStrategyDesignStore` appends authored history. `StrategyDefinitionStore` retains Builder JSON. `StrategyArtifactRegistry` verifies a content-bound snapshot under `strategies/artifacts`. `StrategyRunStore` projects run case history including `StrategyRunEntry.ParameterSet`. | The document, economic version, retained approval target and run-specific assumptions answer different questions. Changing an author's current document cannot revise a past run. |
| Dataset, provider and revision | `BacktestInputEvidence` checks batch receipts and row evidence. `ReplayBarFingerprint` describes replay inputs. `ResearchProjectService` binds experiment assumptions and checks replay. | Re-fetching a symbol might use revised values. Retain the input cut alongside the result. |
| Instrument and terms | Security Master events and `ISecurityTermsValidTimeReader` separate effective time from knowledge time. `ExecutionReport` retains fill-time sizing and limit terms. | Current instrument defaults cannot safely replace retained terms. See [ADR-027](../../adr/027-single-economic-model-consolidation.md) and [ADR-034](../../adr/034-bitemporal-security-master-terms.md). |
| Portfolio, targets and holdings | `WholeUnitAllocator` proposes lots and cash effects. `PaperTradingPortfolio` tracks paper accounts and lots. `BrokeragePortfolioState` projects broker observations. `AccountBondHoldingsSource` uses accepted snapshots at a cutoff. | Targets confer no ownership. Net display quantities can hide gross exposures. A missing snapshot does not imply a flat position. |
| Cash, credit and position | `SimulatedPortfolio` applies historical assumptions. Paper `AccountState` derives buying power from cash and the margin regime. `CheckMarginStatus` deducts borrowing, includes unsettled changes at stored futures marks and prices other positions from supplied quotes. | Buying power, marked equity, simulated cash and settled account balances are different quantities. |
| Governance and risk | `PromotionService` records decisions in `JsonlPromotionRecordStore`. `StrategyLiveAuthorizationService` controls live grants. `OrderAdmissionPolicy` and `CompositeRiskValidator` evaluate account permissions, risk and reservations. | Promotion does not grant trading authority. Revocation, limits or a kill switch can change between validation and dispatch. |
| Order intent and local state | `OrderIntentJournal` claims terms and retains receipts. `OrderStateTable` tracks local state. `OrderAmendmentBook` keeps uncertain replacement terms. | A replayed intent, permission to send and a broker acknowledgement are separate evidence. |
| Broker order, fill and recovery | `OrderBrokerIdentityIndex` maps aliases. `BrokerOrderRules.fs` and `OrderFillProcessor` interpret advances. `ExecutionJournal`, recovery records and paper session journals support different recovery paths. | A possible send retains uncertainty. A late priced execution can matter after cancellation. A report must never dispatch, retry or post a fill. |
| Posted position and result | `AutomatedTradeFillAccountingService` verifies posting evidence. `StrategyRunReadService.Ledger` distinguishes simulated results, attributed postings and audit fallback. `ReportingLedgerPopulationSnapshot` reconstructs a scoped, ordered cut. | The posted subset, simulated P&L, a broker observation and the reconciled book need separate scope and evidence. |
| Session cost | `PaperSessionPersistenceService` validates fill identity and rebuilds history. `ExecutionEndpoints.Sessions` checks trade visibility and account scope before reading the detached session. `SessionTcaReporter` derives the HTTP report consumed by the browser, WPF and MCP. | The report has no durable balance or permission of its own. Session detail's trading costs also include fees and modeled slippage. TCA commission coverage has a narrower meaning. |

### Where meaning changes

In the composed strategy path, `StrategyDefinition` records the trade, halt and rebalance
rules. Parameter specifications and constraints govern admissible inputs. Compilation binds
expressions to executable rules. A scan's `StrategyBuilderRuleSignal` describes a condition,
while an executable order also requires size, timing and permission. `StrategyArtifact.ComputeId`
binds route, source, parameters, universe, data dependency, realism, risk and route-specific
content. `PromotionService` rejects research-only runs. `LiveTradingEngine` refuses composed
research artifacts for both paper and live execution. On supported paths it checks retained
inputs at activation. The strategy ID alone cannot identify the revision that received approval.

`BacktestEngine` and `SimulatedPortfolio` produce fills, costs and marked results under a
historical timeline. A paper fill can instead survive the loss of a working remainder on
restart. Broker reports require correlation and reconciliation. Session commission analysis
accepts a retained fill tape. It cannot infer a strategy's total return, a posted fee or the
balance an operator can spend.

An intent may be refused or parked for approval. Pending new, accepted, partially filled and
pending cancellation remain working. Filled, cancelled, rejected, expired and paper-interrupted
are terminal for working-order purposes. Replacement can retain competing terms until resolved.
A restart can interrupt a paper remainder without reversing fills. A lost broker acknowledgement
requires reconciliation. The report counts eligible fill increments independently of the
remaining order status. It cannot settle a disputed quantity. In `OrderStatusFacts`,
`AwaitingApproval` is neither working nor terminal. In `ExecutionReportType`,
`CancelRejected` and `ModificationRejected` concern the requested action, while
`ModificationPending` leaves the amendment unresolved. None establishes an executed quantity.

The HTTP read has one projection from the detached session histories to `SessionTcaReport`.
The dashboard and `PaperSessionTcaPresentationBuilder` handle display. MCP's `PaperSessionTools`
requests the same scoped route. Those consumers need stable wire fields, nulls and ordering.
The duplicated computation was inside the report, so there is no new API, CLI command or
presentation service.

A static scan of literal project references in 49 source project files found no cycle.
The conditional `$(ResolvedIbApiProjectPath)` was unresolved. Execution already references
nine projects including Risk and Execution.Sdk. Strategies references Execution and Backtesting
references Strategies. Giving Execution a dependency on Backtesting to share a calculator
would introduce a cycle. The report can use its existing SDK inputs directly.

The distinction between a historical trade and its subsequent cash flows matters here.
The dated principal evidence in #5134 supports contractual projections. The report uses
the face recorded for a trade. Applying today's outstanding factor to that face could
change the apparent cost of a past fill. Neither booked nor available cash from #5141
supplies a commission denominator.

## Equivalence and decision

| Pair | Classification | Evidence or constraint |
|---|---|---|
| Session and symbol commission, side and coverage rules | Equivalent rules, different populations | Both accumulated each reported fee, including a zero or rebate, and its principal. Apply one rule independently to both populations. |
| Median of fill rates and median elapsed time | Equivalent arithmetic only | Preserve independent samples, eligibility and display precision. |
| All-fill and reported-only rates | Intentionally different | All-fill bps use all principal and a decimal quotient scaled and rounded as a double. Coverage uses decimal arithmetic over reported principal and can be null. |
| Principal and quoted price | Intentionally different | A bond at 99 on 1,000 face contributes 990. A 100x contract at 2 contributes 200. Neither quoted price changes for VWAP. |
| Simulation and session orders, fills and cost reports | Intentionally different | `PostSimulationTcaReporter` uses signed simulation quantities and modeled commissions. Session reports have a side, optional commission, multiplier and percentage-of-par evidence. |
| Current design, approved artifact and execution grant | Intentionally different | An edit changes the approval target. An approved artifact can still be blocked at dispatch. |
| Target, paper position, broker observation and accounting lot | Intentionally different | A proposal need never execute. Timing, fill acceptance, attribution and settlement can differ. |
| Intent, acknowledgement, fill and posting | Intentionally different | Refused or uncertain actions may leave partial economic effects. Only the accounting boundary can establish posting. |
| Raw market observation, reconciled data and effective terms | Intentionally different | Provider, version, knowledge time and reconciliation evidence govern which data a past decision could use. |
| Run evidence and retained artifact | Independently retained | Scope, data revision, approval and replay need the original inputs. |
| Older snapshots and explicit fill terms | Historical compatibility | An explicit absent limit overrides fallback. Tied amendments can be ambiguous. Preserve the dated snapshot reader. |
| A rising sequence without a reliable executed total | Unknown | Incremental and cumulative encodings can both fit. Keep the existing inference and test both. Never reuse this analytical heuristic to book a trade. |

### Selected change

At baseline a private normalized fill carried pricing inputs and recalculated principal at
each use. Session totals and symbol totals independently interpreted commissions and sides.
The reporter bucketed every fill again by symbol. It calculated eligible rates twice for
outliers and spelled out the median twice.

Keep order-history normalization, price and quantity conventions and the public projections.
Compute principal and the unrounded fee rate once per eligible normalized fill. Update session
and ordinal symbol totals in tape order, with quoted-price weights only for symbols. Keep the
separate time and rate samples. Summing rounded symbol results back into the session could
change both decimal accumulation and rate denominators. Sorting fills by rate could change the
ordering of tied outliers. Neither shortcut is safe.

| What a developer has to maintain | Before | After |
|---|---|---|
| Normalized fill | 11 constructor inputs, copying order and quote evidence | 5 inputs, retaining the original SDK report plus incremental quantity, principal, applicable limit and creation time |
| Principal for a positive, fee-bearing fill without a limit or outlier | 8 evaluations across costs and outlier checks | 1 during normalization |
| Commission, side and coverage rules | 2 independent loops | 1 private `CostTotals.Add` applied to each population |
| Extra per-symbol storage | A list containing every normalized fill for that symbol | A `SymbolTotals` per ordinal key, including quoted weights |
| Outlier comparison | 2 divisions per eligible fill | 1 division and a temporary list pairing eligible fills with their rates |
| Median arithmetic | 2 implementations | 1 implementation with separate rate and elapsed-time samples |
| Durable owners and wire shapes | Session journal and public report records | Unchanged |

The phase order is deliberate. A prototype that accumulated session and symbol costs together
matched ordinary tapes but changed which error surfaced first on three malformed inputs.
For example, with a missing symbol and an overflowing session rate, a dictionary lookup could
fail before the rate calculation. Complete session arithmetic, establish every symbol key, then
accumulate symbol weights. This preserves the failure sequence without retaining a second set
of fill lists. The new accumulators and rated pairs live only during one synchronous read.

A synthetic USD tape gives 1 contract at 2 and 2 at 4, all at 100x, then a half-contract
sale at 6, plus sales of 1,000 face at 99 and 10 face at 100. Buys total 1,000 and sales
1,300. The 0.20 commission, missing fee, 0.03 rebate, explicit zero and missing fee give
0.17 over 2,300 overall (0.74 bp) and over 1,490 reported (1.14 bp). No FX conversion,
accrual or settlement is inferred. Two buy fills with 2,000 and zero bp improvement give
400 bp weighted by principal. The test fixes timestamps in UTC.

In the synthetic differential run, 4,096 seeded cases covered 40,443 normalized fills.
Each seeded case ran twice per implementation. Thirteen directed probes ran once per version.
All 4,101 serialized reports matched, as did the exception types and messages in five overflow
cases and three null-key cases. The comparison checked UTC and replaced only the generation timestamp
before serialization. The mixed tape and the signed-fee ordering test use independent
expectations. A retry before restart leaves one raw fill and USD 40,090.10 cash from
USD 50,000 less 9,900 principal and 9.90 commission. The scope denial test verifies that
the requester receives no report and the session retains its fill count, ledger count and cash.

No schema, public contract, config, dependency, registration, approval, write, flag or
migration changes. The rollback is a code revert. The same reader can reopen historical
sessions on either version. The review scope includes the [prior fill evidence review](session-fill-evidence-2026-12-11.md)
and [modular ownership](../../adr/017-modular-operational-monolith.md). It introduces no new architectural boundary.

## Opportunities and challenges

These options come from source inspection. The first six are
ranked by the work removed, confidence in the economic meaning and cost of verifying the
boundary. A smaller alternative and a reason to stop are listed for each. Unless called out,
the proposal changes only internals and retains all public and stored shapes. The risk column
covers both money and operational recovery.

| Priority and evidence at baseline | Smallest useful change and larger option | Risk and proof required |
|---|---|---|
| 1. Session TCA, two cost loops and two rate passes | Share fee coverage first. Remove per-symbol tapes and recomputation in the same reporter. | Low operational risk, material analytical risk. Require exact replay and independent mixed-tape examples. |
| 2. `PortfolioMarginModel` repeats shocks twice. It and `RegTMarginModel` repeat signed summation. | Extract the shock calculation. Consider sharing the portfolio loop in `MarginPricing`. | Moderate. Preserve asymmetric shocks before summing, fractional quantities, missing-price precedence and custom models. Reject dummy equity or a new policy framework. |
| 3. `StrategyRunMonitoringService.Evaluate` reads parent figures twice per worked prefix through `ReadRetainedFigures` and `CompareInterim`. | Reuse the comparison input per evaluation, then per read if the evidence is stable. Retire the subset projection only after checking `InvestmentThesisService`. | Moderate. A pause worker reads this result. Prove no-work, restart, incomplete drawdown and first-exceeded dates. Never cache across reads. |
| 4. `HoldingsScenarioService` and `HoldingsPeriodReplayService` duplicate gross coverage and proposal application. | Share held-only coverage first, then signed quantities on the first included matching line. | Moderate. Test duplicated symbols, exclusions and four-place rounding. Keep separate trade DTOs, history eligibility and retained digests. |
| 5. `DesignerBacktestService` derives version, realism and scoped ID before `FromScopedDesigner` does so again. | Reuse the built artifact for identity, then its version parameters. | Low if deterministic. Preserve insertion order and compare retained hashes, draft scope and replay. Stop if either read can see different inputs. |
| 6. `InMemoryFundAccountService` and `PostgresFundAccountService` assemble the same ordered reconciliation checks. | Put cash, continuity and position assembly in `AccountReconciliationChecks`. Consider statement tie-out separately. | Moderate. Require backend parity, including omitted evidence, tenant isolation and currency. Keep transaction and observation times local. |
| Research publication, `StrategyBuilderRunPublisher.PublishAsync` and `BuildRun` each construct the artifact | Pass the verified strategy ID into the private builder. Optionally pass the same snapshot. | Low if definition equality holds. Keep independent rereads for concurrent edits and verification of prior publication. |
| Account creation, two `CreateAccountAsync` projections | Share the field copy on `AccountOperationRules`. Evaluate balance snapshots next. | Moderate. Test IDs, timestamps and historical defaults. Keep authorization and locking with each store. |
| Two `PortfolioLedgerCashBalanceProvider` projections | Share one cash-row projection or just currency fallback. | Moderate. Preserve historical cutoff, actuals, sort, zero suppression and four-place rounding. Require real ledger fixtures. |
| `LedgerReadService.BuildBaseSummary` repeats totals and unresolved valuation checks | Compute per immutable read, starting with unresolved counts. | Moderate. Reject if reads can change. Distinguish marked from historical-cost NAV. |
| `PaperTradingGateway.SharedLiquidity` and `PaperReplaySession` both derive cumulative charges | Share weighted-price arithmetic first, then fee deltas if equivalent. | High. Live-in-process paper tickets commit on acceptance. Test rejected partials, minimums, caps and replay before touching journal timing. |
| `JsonlFilePaperSessionStore` repeats strict line reads for splits and settlements | Share framing only if simpler than the two explicit readers. | High. Corrupt lines must stop recovery. Reject reuse of a permissive loader. Keep historical fixtures and cancellation tests. |
| `OrderManagementSystem.CancelIncidents` repeats disposition precedence | Share only the pure classification or add paired test cases. | High. Broker-only and local exposure differ. Preserve unknown amendments and defer during OMS work in #4800. |
| `PostgresFundAccountService.GetOpenBreaksAsync` reads runs and results for cash and positions | Consider one read cut. First test orphan and concurrent-update behavior. | High. A new consistency boundary may change the answer. Keep the two reads until policy is explicit. |
| `StrategyEngineRegistry` fallbacks and workstation DI both list providers | Prefer a parity test over a new shared factory. | Non-DI consumers and custom sets need different selection. Revisit if explicit defaults disagree. |
| `UiServer` and workstation extensions both register promotion storage | Trace resolved roots before removing a fallback. | High. Host override and late config can select different evidence. Require alternate-host and data-root migration proof. |
| `RegTMarginOptions` binding versus default paper model | Document effective configuration before considering removal or wiring. | An owner decision. Wiring custom rates could change buying power. Retain the public options constructor. |
| `PaperSessionPersistenceService` legacy and durable reconstruction | Share immutable metadata only after old-record parity, or retain both. | High. Journal receipts, split history and matching-model versions control recovery. No evidence of completed migration. |
| `GetSession` builds a full detail snapshot for a report needing only strategy, orders and fills | Measure first. Consider a narrow atomic read, never two unsynchronized reads. | Moderate. A new public read seam or weaker scope checks could cost more than the saved work. |
| `StrategyPositionAccountingProjector.SummarizeAccounts` and `Ledger.SummarizeAccounts` | Retain both. Compare ordered projections before revisiting. | High. Journal and arrival order differ. The out-of-time-order equivalence test protects decimal behavior. |

## What would change the decision?

- A common simulation and execution engine would reduce visible code but need switches for
  slippage, commission availability, timing, identity and broker uncertainty. Reconsider shared
  arithmetic only when units, rounding, error behavior and a dependency owner agree.
  In the [stop-limit simulation test](../../../tests/scripts/test_nautilus_worker.py#L167-L176),
  NautilusTrader 1.231.0 filled a buy at USD 101.00 even though the bar's low was USD 101.10.
  The worker's refusal to simulate that order protects a real difference in fill assumptions.
- Keep `OrderManagementSystemFactory`, broker adapters and `IPositionTracker`. Hosted admission,
  library use, paper positions and broker observations have different capabilities. Removing these
  seams would put infrastructure and safety checks in callers.
- Keep `AllowLiveRuns`, `LiveExecutionEnabled`, paper model versions and promotion checks.
  Both live switches default to false. `LiveTradingEngine` checks permission to launch and
  permission to route separately. Model versions select retained behavior. Retirement needs
  actual deployment and upgrade evidence. No live path was exercised.
- Confirm the intended display contract of `GetCompletedOrders` before substituting
  `OrderStatusFacts.IsTerminal`. A partial fill and an interrupted remainder currently have
  different display and working-order semantics. Confirm how an adapted SDK strategy retains
  nondefault constructor inputs absent from its parameter bag before consolidating defaults.
- The reporter normalizes quantities and uses the retained `FillPrice` as supplied.
  Can an older tape still carry a cumulative average in that field? The OMS can recover an
  incremental price upstream. Varying `FillPriceIsCumulativeAverage` in the synthetic inputs
  shows compatibility with the old reporter. It does not establish the correct economic price
  for every historical producer. Resolve that question before changing the interpretation.
- Open questions are separate from this report change. See issues #2645 (returns), #2726
  (designer activation), #2734 (dependency graph) and #2745 (promotion compatibility).
  Nearby work at review included #4800 (OMS and governance), #5114 (posting verification),
  #5076 (attribution) and #5097 (replay). PRs #5137 (sealed inputs) and #5135 (CI evidence)
  landed during the review. Check #4800 and #5145 before pursuing Designer identity reuse.
  Draft #5144 already addresses the sixth opportunity in the table. Review backend parity
  there to avoid duplicating the reconciliation change.
