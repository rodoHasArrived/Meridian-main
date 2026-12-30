# Contractual loan and option pricing benchmarks

Run the [BenchmarkDotNet suite](Meridian.Benchmarks/ContractualPricingBenchmarks.cs) on synthetic inputs from the repository root.

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -p:EnableWindowsTargeting=true
dotnet benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll \
  --filter '*ContractualPricingBenchmarks*' --inProcess --warmupCount 4 --iterationCount 9 --iterationTime 250
```

## Scope

The loan fixture uses a USD 1 million bullet loan at 6% ACT/360 from January 1, 2026. It has
120 monthly payments. That regular grid deliberately gives matching monetary outputs
for the two engines. Setup checks every coupon and the first daily posting for equality.
Projection compares numerical output, including schedule calculation and the output
arrays. The baseline reproduces the version-one C# arithmetic and compounded roll.
Accrual measures the first aggregate decision including the servicing revision.
Neither benchmark times database calls or network requests.

The American call has spot 100, strike 95, 90 days remaining, 20% volatility,
4% continuous interest, 6% continuous dividend yield and 128 steps. Setup checks
the price and delta against the existing F# tree that also computes gamma, theta,
vega and rho. The analytic European price is a timing reference for a different
exercise assumption. Covered calls use the configured exercise model for the
contract style. The legacy default remains zero steps and zero yield.

## Projection optimization

The [initial implementation](https://github.com/rodoHasArrived/Meridian-main/pull/5009)
took 24.5% longer than the C# baseline in its final run. A fresh run at
`9b13a1c6d7` reproduced the gap at 23.1%. The optimized calculation keeps
the contractual schedule and checks the two preceding payments for an equal
day-count numerator. The rate and denominator are constant within a projection.
After the first principal repayment, only the year fraction can be reused.
Partial first coupons still use the original anchor. No state survives the call.

The table shows paired means in microseconds for the same 120-payment loan.
The full run used the command above. The other runs used
`--filter '*ContractualPricingBenchmarks*Projection*'` with the same runtime,
warmups and iterations. Each comparison uses the unchanged C# baseline in that run.

| Run | C# (µs) | F# (µs) | F# time relative to C# |
| --- | ---: | ---: | ---: |
| Before optimization | 18.84 | 23.20 | 23.1% longer |
| Optimized, full suite | 20.538 | 11.378 | 44.6% shorter |
| Optimized, repeat 1 | 17.689 | 8.924 | 49.6% shorter |
| Optimized, repeat 2 | 16.754 | 8.773 | 47.6% shorter |

Median paired time fell by 47.6% versus C#. The optimized projection allocated
10,873 bytes, down from 16,633 in the earlier F# version and 33,049 in C#.
These timings apply to a regular bullet loan. Amortizing or irregular loans
may have fewer opportunities to reuse calculations.

## Earlier results before projection optimization

Linux x64, AMD EPYC 9V74, four CPU quota, .NET SDK 10.0.405, runtime 10.0.16,
BenchmarkDotNet 0.15.8. Means and standard deviations are per invocation. The
shared runner used ordinary scheduling priority. Treat small changes as noise.

| Operation | Mean (µs) | Std dev (µs) | Allocated bytes |
| --- | ---: | ---: | ---: |
| Version 1 daily accrual | 1.949 | 0.296 | 2,824 |
| Version 2 daily accrual | 1.821 | 0.061 | 2,160 |
| Legacy projection | 20.260 | 0.848 | 33,049 |
| Contractual projection | 24.644 | 1.269 | 16,633 |
| American price and all Greeks | 57.603 | 1.691 | 1,056 |
| American price and delta | 13.940 | 1.434 | 1,056 |
| European price and delta | 0.069 | 0.005 | 0 |

- The contractual daily posting allocated 23.5% less. Timing variation is large
  enough that the apparent 6.6% reduction is inconclusive.
- Materializing the entire contractual schedule initially took 37.61 µs and
  45,668 bytes. Indexing the anchored tenor directly reduced that to 24.64 µs
  and 16,633 bytes. The final version costs 4.38 µs more per 120-payment
  projection than the legacy calculation (21.6%) and allocates 49.7% less.
- One American traversal reduced mean mark time by 75.8% compared with computing
  the full set of Greeks. Early exercise remains substantially more expensive
  than analytic European pricing.

The [loan tests](../tests/Meridian.DirectLending.Tests/ContractualLoanTests.cs)
separately verify month-end anchoring, day counts, maturity, half-cent ties,
and daily-to-coupon agreement. The two formula versions intentionally disagree
on the [historical defects](../tests/fixtures/schedules/KNOWN-DEFECTS.md).
