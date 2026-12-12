# Portfolio accounting reconstruction on December 11, 2026

At 3,000 positions with two account lots per position, median time to build the
portfolio summary went from 258.0 ms to 16.8 ms. The change cost about 560 KiB of
extra allocation per summary. Both pairs of runs also improved median detail
time, although host contention makes the size of that gain uncertain. These are
synthetic, in-memory development measurements on a shared Linux host.

## Which runs pay for repeated selection?

[PortfolioReadService](../../../src/Meridian.Strategies/Services/PortfolioReadService.cs)
uses the last snapshot. Captured accounting positions, even an empty list, take
precedence. In their absence the service reconstructs positions, but only a
position with a null lot list can use the account list. A second such position
in the same account makes repeated selection possible.

[SimulatedPortfolio](../../../src/Meridian.Backtesting/Portfolio/SimulatedPortfolio.Views.cs)
normally assigns lots or an explicit empty list to each account position.
[LiveRunMetricsTracker](../../../src/Meridian.Strategies/Live/LiveRunMetricsTracker.cs)
preserves captured paper evidence. The restart regression in
[StrategyRunLedgerArchiveTests](../../../tests/Meridian.Tests/Strategies/StrategyRunLedgerArchiveTests.cs)
demonstrates that a recorded research result with a mix of missing and empty
lists survives archive rehydration and reaches the detail reader. The frequency
of this shape in deployed archives and interactive requests remains unknown.

For an account with F fallback positions, L shared lots and P total positions,
the old filter visited F × L lots. The first fallback now checks for a second
in at most P position inspections. A single fallback scans directly. Otherwise
a local case-insensitive lookup groups L lots once, preserving source order
and duplicate occurrences. Expected selection work is O(P + L + F + K), where
K counts the lots in retrieved symbol groups, including opposite directions.
Sorting, position-specific lists and financial calculations remain additional
work. Temporary space is O(L). Accounts with only two missing lists among many
populated lists can pay more for indexing than they save. No index survives a read.

## Same-core comparison

Each cell gives the median and interquartile range in milliseconds. The two
measurements overlap in scope. Detail includes summary construction, security
enrichment and the rest of the in-memory run read. Do not add their savings.

| Positions | Population | Method | Baseline median (IQR) | Candidate median (IQR) |
|---:|---|---|---:|---:|
| 100 | Account | Summary | 0.577 (0.357) | 0.329 (0.063) |
| 100 | Account | Detail | 0.955 (0.255) | 0.809 (0.377) |
| 3,000 | Account | Summary | 257.99 (152.03) | 16.75 (17.70) |
| 3,000 | Account | Detail | 512.25 (516.20) | 341.72 (181.70) |
| 3,000 | Position lists | Summary | 9.86 (4.07) | 9.42 (2.88) |
| 3,000 | Retained | Summary | 1.21 (0.17) | 1.18 (0.11) |

The two detail pairs at 3,000 positions measured 916 → 393 ms and 393 → 198 ms
for the account fallback. Even controls with unchanged work varied substantially.
For example, the 100-position concentrated summary moved from 0.56 to 0.71 ms
with IQRs of 0.52 and 0.33 ms. Small differences are inconclusive. Neither the
retained nor position-list control reads the account lot collection in the
regression tests. The lookup-enabled detail still scans the accounting rows
per distinct symbol in `BuildLookupRequests`, including on current snapshots.
Time that separately before considering another change.

[Same-core samples](same-core-samples.csv) contain both launches per revision,
all 11 iteration means per launch, bytes allocated per call and raw GC counts
for the indicated diagnostic operation counts. The table pools 22 means per
revision and uses linearly interpolated quartiles. Whole-process resident memory
sampled every 25 ms peaked at 108.7–108.8 MiB before and 107.1–109.8 MiB after
for the 3,000-position commands, including fixture setup and the harness.

[Reconstruction measurements](reconstruction.csv) cover the isolated method at
100, 1,000, 3,000 and 10,000 positions. The exploratory run used a delegate to
the private static method bound once in setup, 2 warmups, 7 measurements,
a 60 ms target, and different pinned cores (8 before, 7 after). The median at
3,000 positions went from 147.6 to 11.5 ms, clearing the provisional 50% target.
At 10,000 it went from 1,968 to 54.5 ms. This run overlapped other work.

## Reproduction and scope

Base commit `af86b6099bd90af4e1e6d1d94a15f3cf5b38f75d`. Copy the
[benchmark](../../Meridian.Benchmarks/PortfolioReconstructionBenchmarks.cs)
to the baseline for comparison. Use SDK 10.0.100, runtime 10.0.0, Release,
BenchmarkDotNet 0.15.8 and workstation GC. The measured host was a Xeon Platinum
8573C running Debian 13. The focused host linked that benchmark file and the
compiled Strategies project. The following runs the public methods through
the repository benchmark host. For each size use baseline, candidate,
candidate, baseline in sequence on the same available CPU.

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -m:1
export DOTNET_PROCESSOR_COUNT=1 DOTNET_TieredCompilation=0
bench=benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll
taskset -c 5 dotnet "$bench" --inProcess --warmupCount 3 --iterationCount 11 \
  --unrollFactor 1 --invocationCount 1 --noOverheadEvaluation --outliers DontRemove \
  --exporters json --filter '*PortfolioReconstructionBenchmarks*Positions: 3000, Shape: Account)' \
  '*PortfolioReconstructionBenchmarks*Positions: 3000, Shape: PositionLots)' \
  '*PortfolioReconstructionBenchmarks*Positions: 3000, Shape: Retained)'
```

For 100 positions use 96 invocations and filter
`*PortfolioReconstructionBenchmarks*Positions: 100,*`. For the full matrix
use `*PortfolioReconstructionBenchmarks*` and automatic invocation counts.
Fixtures also cover sparse lots, concentration and four accounts. Setup checks
quantities, monetary basis, coverage, evidence counts and resolution. Lookup
construction stays inside each timed read. Serializing the summary and the
portfolio portion of detail for each of the 24 fixtures gave 48 matching
before/after SHA-256 digests. A synthetic resolver and in-memory store exclude
provider, database, archive I/O, browser and WPF latency.
