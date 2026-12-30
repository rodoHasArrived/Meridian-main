# Financial models and verification

The SDK and synthetic chain provider now use one [option pricing library](../src/Meridian.FSharp.Pricing/README.md).
For a covered call, the SDK defaults to European exercise. Set [contractual pricing options](contractual-pricing.md) for model-aware marks. For a dividend-paying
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

## Comparison with the prior implementation

The baseline is [a1495719](https://github.com/rodoHasArrived/Meridian-main/commit/a1495719e04fdc14bf8baede69364a980374636b),
after the earlier tick and fill fixes. It still used C# for the SDK call price, implied
volatility, synthetic chain and strategy selection statistics. It already used F# for
parts of the ledger and backtest metrics. The comparison measures the complete
entry point on each revision. It cannot isolate the effect of the language.

The host ran Linux x64 and .NET 10.0.0 in Release mode on an AMD EPYC 9V74 with
a four-CPU quota. Both revisions ran the same compiled driver. Each calculation
had four independent pairs of processes pinned to one CPU. Full backtests used
six pairs with four CPUs available. After warmup, each pair ran eight batches
in alternating order. Each bar batch contained 20 runs and each L2 batch contained
six. The microbenchmarks used calibrated batch sizes.

Times and managed allocations are medians per operation. For each batch the elapsed
time change is 100 × (after ÷ before − 1). The percentage columns summarize these
paired changes. A negative number means less time. The median change can differ
from the ratio of the two median times. The quartiles describe variation in these
runs. Allocation counts cover the calling thread for calculations and the entire
process for asynchronous replays.

| Workload | Before | After | Paired change | Middle 50% | Bytes per operation, before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| SDK call price | 28.25 ns | 32.03 ns | +13.7% | +12.5% to +15.1% | 0 → 0 |
| SDK implied volatility | 222 ns | 160 ns | -28.2% | -29.0% to -27.1% | 0 → 0 |
| Synthetic chain, 42 quotes | 18,569 ns | 15,181 ns | -18.3% | -20.8% to -14.5% | 25,504 → 25,160 |
| Individual basis, 1 lot | 62.18 ns | 64.76 ns | +4.0% | +1.4% to +9.8% | 72 → 72 |
| Individual basis, 16 lots | 1,016 ns | 1,138 ns | +11.3% | +7.3% to +19.1% | 792 → 792 |
| Pooled basis, 16 lots | 1,039 ns | 973 ns | -0.1% | -6.9% to +4.1% | 792 → 792 |
| Individual, mixed quantities | 1,830 ns | 1,758 ns | -1.6% | -6.7% to -0.5% | 792 → 792 |
| Pooled, mixed quantities | 1,238 ns | 1,303 ns | +7.3% | +2.4% to +12.2% | 792 → 792 |
| Pooled, repeating fractions | 1,889 ns | 1,842 ns | -1.5% | -5.4% to +5.0% | 792 → 792 |
| Sharpe and Sortino, 252 days | 1,824 ns | 1,339 ns | -26.0% | -28.0% to -25.4% | 2,040 → 0 |
| Drawdown, 252 values | 11,732 ns | 11,422 ns | -8.5% | -20.9% to +16.5% | 32 → 32 |
| Linear stress, 32 positions | 9,699 ns | 8,924 ns | -7.6% | -9.9% to -4.9% | 7,440 → 7,392 |
| One adjusted bar | 164 ns | 178 ns | +7.8% | +1.9% to +12.0% | 136 → 136 |
| Deflated Sharpe, 100 trials | 8,647 ns | 1,752 ns | -79.7% | -80.2% to -79.2% | 0 → 0 |
| Sample moments, 240 values | 1,613 ns | 1,056 ns | -34.6% | -38.8% to -21.7% | 72 → 72 |
| Overfitting, 8 × 240 | 25,133 ns | 20,521 ns | -17.4% | -22.5% to -15.3% | 14,816 → 3,808 |
| Default order book, 32 levels | 6,247 ns | 6,362 ns | +0.5% | -3.4% to +4.5% | 7,603 → 7,603 |
| Bar replay, 252 events | 17.78 ms | 18.25 ms | +2.2% | -1.5% to +8.6% | 12,415,698 → 12,360,960 |
| L2 replay, 512 events | 116 ms | 115 ms | -0.5% | -4.0% to +3.2% | 65,411,607 → 65,294,950 |

The clearest reductions are in deflated Sharpe, sample moments, implied volatility
and the 252-day ratios. The latter also removed a 2,040-byte temporary allocation.
A standalone SDK call price cost about four extra nanoseconds with the higher
precision distribution. Individual relief for 16 lots took 11.3% longer with the
frozen plan and separate selector validation. Pooled allocation depends on the
quantity mix. The adjusted-bar calculation also took longer. Both complete
replay intervals crossed zero, so these runs show no clear overall speedup.

### Debug allocations and a second Release comparison

The original Release build passed the allocation test. In Debug, European valuation
and implied volatility together allocated 128 bytes per observation. Requesting the
annualized ratios allocated another 32 bytes. [The correction](https://github.com/rodoHasArrived/Meridian-main/commit/1e8b856e5d685b31043bb2af1c4d253acfa9ea88)
removes a reference tuple and two captured functions. The extended test now requires
zero managed allocations after warmup for pricing, calibration, return updates and
annualized ratios. It passes in both configurations.

We repeated the four affected workloads with the same inputs. The original measurements
above use [e9417ed3](https://github.com/rodoHasArrived/Meridian-main/commit/e9417ed3d33eb330c91cfc8423249256e5ef970a).
The repeat replaced just the pricing and trading libraries in that build. All sample
outputs matched byte for byte. The shorter workload list exposed slow initial chain
batches in a pilot. Both versions therefore received five extra warmup batches before
calibration. Six process pairs supplied 48 measured rounds for each comparison.

| Workload | Time change vs. pre-initiative baseline | Middle 50% | Time change vs. e9417ed3 | Middle 50% |
| --- | ---: | ---: | ---: | ---: |
| SDK call price | +13.1% | +12.3% to +14.0% | −0.1% | −1.1% to +1.8% |
| Implied volatility | −29.0% | −29.5% to −27.9% | −0.4% | −1.4% to +0.7% |
| Synthetic chain, 42 quotes | −19.1% | −22.1% to −14.2% | +0.1% | −4.4% to +3.6% |
| Sharpe and Sortino, 252 days | −27.2% | −29.2% to −26.6% | −0.1% | −1.1% to +1.5% |

The correction preserved Release allocation counts. These paired samples show no clear
change in Release throughput from the Debug fix.

### Numerical checks

For eight SPY chains of 42 contracts each, the maximum absolute premium error
against an independent European formula using Python's `erfc` fell from
6.07 × 10⁻⁵ to 1.56 × 10⁻¹³ per unit. The maximum absolute error in eight SDK
implied volatilities fell from 6.71 × 10⁻⁷ to 4.10 × 10⁻⁸ in fractional volatility.

- The permanent tests compare premiums and delta, gamma, theta, vega and rho with
  QLNet for 1,000 calls and puts. Additional tests check put-call parity, bounds,
  expiry, early exercise, per-leg quantities and interpolation.
- Another 4,096 calls and puts spanned 1 day to 10 years, including negative rates
  and nonzero dividend yields. All recovered volatilities repriced within
  10⁻¹¹ × (discounted spot + discounted strike). The sample excludes premiums within
  1,000 tolerances of an arbitrage bound. Near a bound, many volatilities can produce
  practically the same premium.
- The maximum absolute quantile error across 4,000 probabilities was 2.85 × 10⁻¹⁴
  or less against Python's `statistics.NormalDist.inv_cdf`.
- Seven of eight partial relief plans with repeating fractions lost or gained up to
  5 × 10⁻²⁶ of basis on the prior implementation. All eight now reconcile exactly.
  The preceding parcels match, and only the final parcel absorbs the residual.

### Replay outcomes

The 252-bar SPY history produced 251 fills and final equity of 99,351.93625.
The eight-symbol history used 512 snapshots with 32 prices per side and produced
1,512 fills and final equity of 9,998,430. Both revisions produced identical signed
fill quantities, symbols, prices, fees, timestamps, final equity, net P&L and
maximum drawdown. The timed loops include reading synthetic JSONL files, running
the strategy, accounting for fills and constructing results.

In a separate comparison on the new build, enabling shared depth cost 4.4%
more time per L2 replay. The middle half of paired changes ranged from −2.1%
to +7.2%. The added allocation was 2.22 MB per replay, down from 4.42 MB in
the [first implementation](https://github.com/rodoHasArrived/Meridian-main/commit/bc6d1d624920698adeb7c3d14a11afcdd5272ae4).
The extra work includes screening observations and computing microstructure
statistics on every admitted snapshot. This comparison has only one eligible
order per symbol at a time so that trade outcomes match. With competing orders,
sharing displayed depth can change the number of shares actually filled.

### BenchmarkDotNet measurements for the new models

These are absolute measurements on this host, with the workload definitions in
[`FinancialModelBenchmarks.cs`](Meridian.Benchmarks/FinancialModelBenchmarks.cs).
The fixtures validate expected results before timing. To reproduce this shorter
in-process run, append `--inProcess --warmupCount 5 --iterationCount 12 --iterationTime 250`
to the benchmark command above. Prefer the default out-of-process job for longer
performance investigations.

| Method | Median elapsed | Bytes per operation |
| --- | ---: | ---: |
| `European` | 53.7 ns | 0 |
| `American100` | 35.63 μs | 832 |
| `ImpliedVolatility` | 188.3 ns | 0 |
| `Nav32` | 7.02 μs | 7,568 |
| `Relieve16` | 1.11 μs | 792 |
| `Performance240` | 3.28 μs | 264 |
| `Rolling20` | 5.01 μs | 1,304 |
| `Tail240` | 1.98 μs | 1,944 |
| `Diversification` | 21.12 μs | 4,032 |
| `Scenario` | 5.76 μs | 9,648 |
| `Bond` | 457.1 ns | 384 |
| `Curve` | 850.0 ns | 1,584 |
| `DeflatedSharpe` | 1.88 μs | 0 |
| `Bootstrap` | 866.46 μs | 10,272 |
| `Overfitting` | 19.96 μs | 3,728 |
| `Depth32` | 8.37 μs | 5,944 |

The four-order `Depth32` workload allocated 14,608 bytes before the replay optimization
and 5,944 bytes afterward. The final version skips sorting an already ordered book,
reuses temporary storage and returns an independent copy of each proposed fill plan.
The engine tracks expiry for working Day orders and removes completed orders promptly.
