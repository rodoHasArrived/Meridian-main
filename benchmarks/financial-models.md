# Financial models and verification

The SDK and synthetic chain provider now use one [option pricing library](../src/Meridian.FSharp.Pricing/README.md).
For a covered call, the SDK continues to assume European exercise. For a dividend-paying
American contract, select `BinomialTree.American` explicitly or set
`AmericanExerciseSteps` on the synthetic provider. All examples and measurements use synthetic data.

## Calculation owners

| Area | Calculation and integration |
| --- | --- |
| Derivatives | `BlackScholes` returns prices, five Greeks and a bounded European implied volatility. `OptionStrategies` scales signed legs and `VolatilitySurface` interpolates total variance. |
| Accounting | [Ledger](../src/Meridian.FSharp.Ledger/README.md) separates price gains from FX gains. Daily pricing, per-unit NAV, shadow NAV, translation and lot relief call the shared rules. |
| Performance | [Trading](../src/Meridian.FSharp.Trading/README.md) updates moments and drawdowns incrementally. [QuantScript](../src/Meridian.QuantScript/README.md) compares date-aligned simple returns. Ledger retains cash-flow-aware time-weighted returns and XIRR. |
| Portfolio risk | [Risk](../src/Meridian.FSharp/README.md) computes historical loss, covariance, signed risk contributions and drawdown. `Scenarios.Evaluate` reprices equity, bond and option positions and separates market P&L, FX and liquidation estimates. |
| Corporate actions and fixed income | Ledger applies the declared split or distribution. Pricing uses the contract's existing cash-flow convention, curve version and day counts. The DCF service and bond attribution use the shared rules. |
| Research | Strategy builder and walk-forward adapters call the trading library for bias estimates, ranking and holdout aggregation. `BootstrapMean` supplies a seeded block interval and a centered test of zero mean. |
| Execution | [Replay](../src/Meridian.Backtesting/README.md#shared-order-book-replay) can share one snapshot across orders. `SnapshotDepth` exposes spread, microprice, imbalance, depth, VWAP and slippage. |

## Financial behavior changes

- Analytic pricing uses a more accurate normal distribution, including small tail
  probabilities. Calibration reports infeasible and unidentified premiums. The SDK
  still exposes the historical standalone `Ncdf` approximation. Research uses the
  same accurate distribution and keeps distinct quantiles even at 10⁻²⁰ and 10⁻²⁰⁰.
- The new portfolio valuation requires an input for each expected position. Missing
  marks, conflicting closing FX or duplicate lot keys withhold the aggregate NAV.
  An explicitly approved zero price is valid. Daily pricing rejects imbalance before
  returning a posting plan.
- Individual relief validates every quantity before reading any basis. Pooled relief
  uses the pool directly. If decimal rounding would lose basis, the last parcel takes
  the exact remainder. An unrepresentable allocation fails before posting.
- Live reports now include days from the worst percentage trough to its first recovery.
  The historical and live annualization conventions remain 365 and 252 respectively.
  Invalid incremental observations are rejected before updating the history.
- The historical risk model uses compensated sums to keep floating-point residue from
  turning a perfect hedge into a reported exposure. A zero-volatility portfolio has
  no defined attribution to individual positions.
- Walk-forward evidence must respect training and holdout dates. Repeated dates,
  overlapping holdouts and losses below −100% cannot be stitched together.
- Shared L2 execution is opt-in. The policy records age, latency, depth and participation
  in the execution fingerprint. Invalid snapshots cannot signal a strategy, and refused
  fills leave the liquidity available. Existing requests retain the default independent
  book per order. No live routing, authorization or account policy changes are required.

## Running the checks

Use the repository SDK, a Release build and one benchmark process at a time.
The [pricing fixtures](financial-pricing.md) cover ticks, execution limits and quote selection.

```bash
dotnet test tests/Meridian.Backtesting.Tests -c Release -p:EnableWindowsTargeting=true \
  --filter 'FullyQualifiedName~OptionModelTests|FullyQualifiedName~FixedIncomeModelTests|FullyQualifiedName~ResearchValidationTests|FullyQualifiedName~OrderBookSimulationTests'
dotnet test tests/Meridian.Tests -c Release -p:EnableWindowsTargeting=true \
  --filter 'FullyQualifiedName~PortfolioValuationTests|FullyQualifiedName~PortfolioScenarioTests|FullyQualifiedName~LiveRunMetricsTrackerTests|FullyQualifiedName~PricingAllocationTests'
dotnet test tests/Meridian.QuantScript.Tests -c Release -p:EnableWindowsTargeting=true \
  --filter 'FullyQualifiedName~PerformanceComparisonTests'
dotnet run -c Release --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -p:EnableWindowsTargeting=true -- \
  --filter '*FinancialModelBenchmarks*' --exporters json
```

The 16 BenchmarkDotNet workloads validate fixture outcomes in global setup. They
include both European and American valuation, a three-asset scenario and four
orders using one book. Use these for future comparisons of new capabilities.
Only existing entry points have a matching baseline.
