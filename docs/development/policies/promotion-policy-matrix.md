# Strategy Promotion Policy Matrix

This matrix defines the single promotion-gating domain policy used by `PromotionService` orchestration and the F# policy kernel.

## Scope

- Source services inventoried: `PromotionService` and `ExecutionOperatorControlService`. `BacktestToLivePromoter` only builds the promotion record; it evaluates nothing.
- Target transitions: `Backtest -> Paper` and `Paper -> Live`.
- Policy evaluation owner: F# kernel (`Meridian.FSharp.Promotion.PromotionPolicy`).
- Manual-override authorization and audit ownership: C# orchestration (`PromotionService` + `ExecutionOperatorControlService`).

## Rule Matrix

| Gate ID | Applies To | Owner | Required Evidence | Pass Condition | Failure Outcome | Override Precedence |
|---|---|---|---|---|---|---|
| `RunCompleted` | All promotions | Strategy | Run lifecycle evidence | Run has `EndedAt` | Blocked | None |
| `MetricsPresent` | All promotions | Strategy | Backtest metrics evidence | Run has metrics payload | Blocked | None |
| `TestedRevisionRetained` | All promotions | Strategy | Strategy artifact id retained with the run | The run names a valid `sa1-` artifact | Blocked; run the strategy again | Cannot be bypassed |
| `SharpeThreshold` | All promotions | Strategy | Backtest metrics evidence | `SharpeRatio >= MinSharpeRatio` | Human review required | Cannot be bypassed |
| `DrawdownThreshold` | All promotions | Strategy | Backtest metrics evidence | `MaxDrawdownPercent <= MaxAllowedDrawdownPercent` | Human review required | Cannot be bypassed |
| `TotalReturnThreshold` | All promotions | Strategy | Backtest metrics evidence | `TotalReturn >= MinTotalReturn` | Human review required | Cannot be bypassed |
| `TrustEvidenceFresh` | Paper -> Live | Accounting Operations | DK1 packet whose `promotionSubject` names this run and input hash | Trust snapshot considered fresh | Manual override required | Cannot bypass stale evidence |
| `TrustEvidenceComplete` | Paper -> Live | Accounting Operations | Provider trust snapshot evidence | Trust evidence complete for live decision | Manual override required | Cannot bypass missing evidence |
| `BrokerageLiveEnabled` | Paper -> Live | Accounting Operations | Brokerage config evidence | `LiveExecutionEnabled = true` | Manual override required | High (before approval) |
| `CircuitBreakerClosed` | Paper -> Live | Execution Controls | Circuit breaker evidence | Circuit breaker is closed | Manual override required | High (before approval) |
| `ConflictingOverrideClear` | Paper -> Live | Execution Controls | Manual override evidence | No conflicting `ForceBlockOrders` override for run/strategy | Manual override required | Higher than allow override |
| `LivePromotionOverrideActive` | Paper -> Live | Execution Controls | Manual override evidence | Active `AllowLivePromotion` override is present | Manual override required | Required final override gate |
| `WalkForwardReportResolved` | Paper -> Live | Strategy | Retained walk-forward report (`wf1-`), derived by `WalkForwardReportService` | The report is intact and names this run's artifact and input hash; the policy judges figures read from the report | Blocked | Cannot be bypassed; typed figures are refused |
| `PaperReviewNotAdverse` | Paper -> Live | Strategy | Retained run review (`StrategyRunReviewService`) | No retained review of the paper run concludes `reassess-research` or `do-not-proceed` without a later supporting review, and every stored review record can be read | Blocked until a supporting review is recorded or the store is restored | Cannot be bypassed by override |
| `PaperReviewCitationValid` | Paper -> Live approval | Strategy | Retained run review | A `PAPER_VALIDATION_REVIEWED:paper-review/{id}` reference names the latest, intact, supporting review of this paper run and its figures are unchanged | Approval refused | Cannot be bypassed; free-text references are not checked |

## Override Precedence Model

1. **Readiness gates** (`RunCompleted`, `MetricsPresent`) block immediately.
2. **Quantitative performance gates** (`SharpeThreshold`, `DrawdownThreshold`, `TotalReturnThreshold`) escalate to human review if failed.
3. **Live governance gates** require explicit operator controls for `Paper -> Live`.
4. **Conflicting overrides win** over allow-promotion intent.
5. **Allow-live override is mandatory** to proceed toward final approval.

## Edge Cases Covered by Scenario Tests

- Conflicting overrides (`AllowLivePromotion` and `ForceBlockOrders`) active together.
- Partial trust/control evidence (no control snapshot available).
- Stale trust evidence path for live promotion.
- Missing allow-live override during approval.
- An adverse, replaced, edited or outdated paper review cited or left standing at live approval (`StrategyRunReviewTests`).

Evaluation also discloses market data quality, a backtest ledger that did not reconcile, simulation assumptions (same-bar fills, commission, slippage and the run's own bias warnings), selection from recorded variants (raw, probabilistic and deflated Sharpe), paper fill parity, and how paper fills were priced. Paper fills from the in-process matcher with no `PaperTrading:Gateway:MaxObservationAgeSeconds` window need acknowledging, because they can have used quotes of any age. So do fills from a run that was ever active with `PaperTrading:Gateway:AllowScaffoldMarketFills` on, because a market order with no price could fill at a placeholder. A paper run that was ever active without recording its pricing also needs acknowledging, and stays unrecorded when it is recovered or resumed. For Paper -> Live, the ledger, assumptions and selection are those of the backtest the paper run was promoted from. These disclosures do not change eligibility, with one exception: selection. When a run was chosen from more than one recorded variant and its deflated Sharpe probability could be computed, a probability below `PromotionCriteria.MinDeflatedSharpeProbability` (default 0.5) makes it ineligible, with the reason given. The probability is the chance that its true Sharpe ratio beats what the best of that many no-skill variants would show. Set the criterion to null to keep selection as a disclosure only. A single variant, or a probability that could not be computed, is judged as before (backtesting-008). A disclosure that requires acknowledgement must be acknowledged by any approval that sends `AcknowledgedDisclosures`; the browser and desktop always do.

The paper-review, tested-revision and walk-forward-report rules are evaluated in C# (`PromotionService`), outside the F# policy, because they read a store. See [Reviewing a deployed run](../../engineering/strategy-lifecycle-assessment.md#reviewing-a-deployed-run).

## Implementation References

- F# policy kernel: `src/Meridian.FSharp/Promotion/PromotionPolicy.fs`
- Policy domain types: `src/Meridian.FSharp/Promotion/PromotionTypes.fs`
- C# orchestrator integration: `src/Meridian.Strategies/Services/PromotionService.cs`
- Promotion record builder: `src/Meridian.Strategies/Promotions/BacktestToLivePromoter.cs`
- Control authorization: `src/Meridian.Execution/Services/ExecutionOperatorControlService.cs`
