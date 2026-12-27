# Curve valuation measurements — 2026-12-25 Phoenix time

Baseline: `7760d0cbee597a4528cc563332a8017d71e6487e`. Production change: allocation-free bracket selection in `SecurityCurveRules.ValueAt`. Full methodology, financial regressions, validation and limitations: [review](../../../docs/engineering/runtime-curve-performance-2026-12-25.md). Reproduction: [probe](../../Meridian.CurveValuation.Probe/README.md).

## Controlled comparison

Two fresh processes per build/case, seven measured samples per process (14 per build/case), one reference evaluation and two warmups before measurement. Round one runs baseline then candidate; round two reverses the order. All children are pinned to Linux logical CPU 0 with tiered compilation disabled. Fixtures and output arrays are prepared before timing; a full blocking GC precedes each sample outside timing.

| Workload | Baseline median ms | Candidate median ms | Reduction | Allocated bytes before → after |
| --- | ---: | ---: | ---: | ---: |
| `monthly-60` | 365.946 | 203.335 | 44.44% | 418,560,000 → 0 |
| `monthly-60-shock` | 548.353 | 265.234 | 51.63% | 427,184,000 → 8,624,000 |
| `two-pillars` | 13.073 | 6.850 | 47.60% | 8,448,000 → 0 |

Every controlled sample preserved the canonical decimal total and the digest of all 1,000 ordered per-instrument values. Separate regression tests compare decimal bit patterns. The digest itself uses `G29` text and does not encode scale bits.

`comparison.json` contains aggregate CPU time, range, variability, throughput, GC counts and process-lifetime peaks. The twelve case/build/round JSON files contain every sample and assembly MVID. `baseline-first.json` and `optimized-first.json` preserve the initial exploratory all-case runs; they are not pooled into the controlled result because CPU affinity and process isolation differ. `environment.json` records the host inventory; each run records its actual processor count and runtime.

These are warm, synthetic discounting-consumer results on Debian 13 / .NET 10.0.0 (SDK 10.0.100), on a host exposing nine Xeon Platinum 8573C logical CPUs and about 9.7 GiB RAM. Affinity exposes one CPU to each controlled child. No application startup, API latency, database I/O, browser/WPF interaction, or mixed-workload capacity claim follows from them. Fourteen samples from two processes do not support a production tail-latency estimate.

Allocated bytes measure temporary allocation during the timed operation, not retained-memory savings. OS peak working set includes startup and fixture creation; observed peak reductions are small and are not claimed as reliable live-heap improvements. No storage or query-count change occurs in this pure calculation.
