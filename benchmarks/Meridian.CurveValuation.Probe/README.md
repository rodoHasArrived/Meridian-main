# Curve valuation consumer probe

This manual probe measures the production `Meridian.FSharp.Pricing.FixedIncome.Discount` consumer with deterministic
synthetic schedules. The same source can run against baseline and candidate assemblies. It adds no package,
database, provider, persistence or authorization dependency. Fixture construction and reporting are outside timing.

## Reproduce

Build in Release with the repository's pinned SDK. Preserve the complete output directory before changing the
production implementation, then build and preserve the candidate in a different directory. Run preserved outputs
sequentially, with the same environment, warmups and repetitions, without competing builds. Alternate baseline and
candidate rounds to expose host variability. The probe records the actual Contracts and Pricing assembly module IDs.

To reproduce a completed PR, start a disposable checkout at the report's recorded baseline and copy this probe's
project and `Program.cs` into it unchanged. Build and preserve the baseline output, then apply only the PR's
`SecurityCurves.cs` production diff and rebuild the candidate. Keep that checkout's Git HEAD, SDK and build options
fixed while creating both outputs; changing unrelated assembly metadata can change the Pricing MVID, which the
comparison deliberately rejects. Do not change the production method in a checkout containing unrelated user work.

```bash
dotnet build benchmarks/Meridian.CurveValuation.Probe/Meridian.CurveValuation.Probe.csproj -c Release
DOTNET_TieredCompilation=0 dotnet benchmarks/Meridian.CurveValuation.Probe/bin/Release/net10.0/Meridian.CurveValuation.Probe.dll \
  --output /tmp/curve-baseline-round1.json --label baseline-round1 --repetitions 7 --warmups 2
```

Use a fresh output filename for each run: existing evidence is never overwritten. `--case monthly-60`,
`--case monthly-60-shock` or `--case two-pillars` selects one workload. Run each case in a fresh process when
comparing working sets because the OS peak is cumulative over the entire process lifetime. `--help` prints syntax.

`compare.py` runs each case in a fresh process, baseline then candidate in round one and candidate then baseline
in round two. It checks cross-build output equality, preserves every sample and writes `comparison.json`.
The output directory must not already exist. Optional `--cpu` pins all child processes to one available Linux CPU.

```bash
python3 benchmarks/Meridian.CurveValuation.Probe/compare.py \
  --baseline-dir /tmp/curve-baseline --candidate-dir /tmp/curve-candidate \
  --output-dir /tmp/curve-comparison --repetitions 7 --warmups 2 --cpu 0
```

## Fixture and correctness boundary

| Case | Instruments | Monthly payments each | Pillars | Short / long shock |
| --- | ---: | ---: | ---: | ---: |
| `monthly-60` | 1,000 | 120 | 60 | 0 / 0 bp |
| `monthly-60-shock` | 1,000 | 120 | 60 | 25 / 150 bp |
| `two-pillars` | 1,000 | 12 | 2 | 0 / 0 bp |

Curves have ascending dated pillars, as-of January 1, 2025, with valuation February 1, 2025. Sixty-pillar dates are
every two months after valuation, ending at month 120; two-pillar dates are months 6 and 12. Each factor is
`1 / (1 + 0.03 * ACT/365 years from as-of)`, computed as decimal outside timing. No curve is extrapolated.

Instrument `i`, starting at zero, has principal `10,000 + (i % 101) * 25.5` and annual coupon rate
`0.025 + (i % 20) * 0.001`. Its unrounded monthly coupon is principal times rate divided by 12; principal is paid in
the last month. Every fifth instrument has negative principal and coupons. All are synthetic USD. One complete
timed operation values all schedules in their original order, stores each result in a preallocated array and adds
the decimal present values in instrument order. No parallelism or shared mutable financial input is introduced.

Before measurement, an independent hand-calculated check requires exactly 80: a curve has factors 0.8 at day 10
and 0.4 at day 20, so day 15 interpolates to 0.6. At valuation day 10, a day-15 payment of 100 principal plus 20
interest is worth `(100 + 20) * (0.6 / 0.8) = 90`; a payment of -10 on the valuation date gives 80 in total.

Every sample checks its ordered per-instrument decimal-output digest and total against an untimed reference from
the same assembly. This proves repeatability, not independent correctness of all 120,000 payments. Compare the
digests and exact decimal totals across baseline/candidate reports, and run financial equivalence regressions
separately. Digest calculation and comparison occur outside the measured interval. The comparison script also
rejects differing fixture/method metadata, runtime/SDK/build/GC conditions or Pricing assembly identity, and
requires a stable Contracts assembly identity for each build across all cases and rounds.

## Measurement interpretation

JSON includes each sample's wall time, process CPU time, CPU percentage (one logical core = 100%), calling-thread
allocated bytes, generation 0/1/2 collections, current and lifetime peak working set, post-call managed heap, exact
decimal total, ordered-output digest and instrument throughput. It records runtime, SDK, build configuration,
OS, architecture, available processors, CPU model where available, GC mode and selected runtime environment settings.

One untimed repeatability run precedes the requested warmups. Each measured sample starts after a full blocking
compacting GC outside timing. This controls starting heap state; it is not a model of normal application GC behavior.
The consumer is synchronous, making calling-thread allocation useful. Process CPU includes runtime background work
and is subject to OS accounting granularity. Working-set reads occur outside the interval; the OS peak includes
fixture creation, prior cases and startup. No per-sample peak managed-live-memory claim is made.

The summary gives median, minimum, maximum, mean, sample standard deviation and coefficient of variation. It does
not infer high-percentile latency from seven samples. These are warm, in-memory, single-process consumer measurements
on the recorded host. They do not measure startup, HTTP latency, storage, concurrent workload interference, WPF,
browser rendering or production portfolio throughput. Preserve an optimization only with material measured benefit
and equivalent financial outputs; include any small-curve regression in the decision.
