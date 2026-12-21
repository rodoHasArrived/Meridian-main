# Pricing benchmarks and invariants

For options, portfolio analytics and shared order-book replay, see the
[financial models and verification guide](financial-models.md).

Run the pricing fixtures from the repository root with the pinned .NET SDK in Release mode.
They use synthetic orders and prices. No live feed, credentials or database are required.

```bash
dotnet test tests/Meridian.FSharp.Tests -c Release -p:EnableWindowsTargeting=true \
  --filter 'FullyQualifiedName~FillPricingProperties|FullyQualifiedName~ClosingMarkTests'
dotnet test tests/Meridian.Backtesting.Tests -c Release -p:EnableWindowsTargeting=true \
  --filter 'FullyQualifiedName~FillPriceBoundaryTests|FullyQualifiedName~RunAsync_AllOrNone|FullyQualifiedName~CashAccountRulesTests'
dotnet test tests/Meridian.Tests -c Release -p:EnableWindowsTargeting=true \
  --filter 'FullyQualifiedName~PricingAllocationTests'
dotnet run -c Release --project benchmarks/Meridian.Benchmarks -p:EnableWindowsTargeting=true -- \
  --filter '*FinancialPricing*' --exporters json
```

The FsCheck properties use fixed seeds and 1,000 trials each. They cover buy and sell
bounds, tick rounding, fill quantity, observation age, costs, risk marks and confidence.
The adapter tests check what actually gets booked, including fees and account refusals.
The allocation tests warm up each loop, check the result, measure managed allocations on
the calling thread and verify the result again. They exclude feed capture, evidence
materialization and order records.

| Benchmark group | What the measurement includes |
| --- | --- |
| `FinancialPricingBenchmarks` | Tick rejection and retention, selection and freshness, a stop-limit match, paper charges, close comparison and admission, equity and option sizing, broker partial reports and 252-day drawdown |
| `FinancialPricingFillBenchmarks` | Bar and impact models, a 32-level book per side, a fill-or-kill sweep, off-grid limit rejection, commissions, fill records and order updates |

Each group checks fixture outcomes before measurement. For a short local run add
`--job short`. For a broader replay use `--filter '*BacktestReplayBenchmarks*'`.
Compare the same fixtures, runtime, build flags, hardware and process isolation.
Run one measurement job at a time. Record changes in both elapsed time and bytes
allocated. A different trade, timestamp, fee or remaining order invalidates a speed
comparison unless the scenario specifically tests a pricing correction.

The 100.03 buy limit on a 0.05 tick is a correctness fixture. Replay must decline a
100.05 fill. Paper execution can retain the previously admitted 100.03 observation.
Never use a result that crosses the limit as a performance target.
