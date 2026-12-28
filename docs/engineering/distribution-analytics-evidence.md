# Distribution analytics measurements

These are local, synthetic Release measurements. See the [statistical method](distribution-analytics.md)
for inference limits. All revisions are on the same branch.

- The baseline at `dc011d3bd4abd7c7dcfbe88b340bf43fe94fff02` adds the probe alone
  to `91c5c83011423de7d8a47c63e92be2ed2dcf65eb`. The service, contracts, F# and
  presentation binaries in that run matched the original Release binaries byte for byte.
- A and the original service comparison use `9d586ac34afa309a3927ecb07464f88ad121b71a`.
  The fixture and service timing code are identical on the two revisions.
- C and the isolated service measurements use `f228903a8fb6b617adf0de27137a4779d1d9770c`.
  Only probes and tests changed after the first measurements. No prior equivalent of
  the kernel or streamed comparator existed.

Measurements on 2026-12-28 used Debian 13 x64 on a Xeon Platinum 8573C, five visible processors with a
four-CPU quota and 16 GiB memory. SDK 10.0.100, .NET 10.0.0, workstation GC and tiering
off. The shared VM can experience scheduling delays. There were no concurrent builds or
other probes during timing. Each cell uses three warm-ups followed by nine timed batches.
Each row shows the median and the median absolute deviation (MAD). Whole-process allocation
uses `GC.GetTotalAllocatedBytes(true)`, including asynchronous service work. Collection counts
span the nine batches. A callback result stays live through the end of each invocation.

## Reproduction

Use an isolated export or checkout for each commit. Run the following from its root.
The baseline supports the first two probes. Use the last revision for all commands.
Rerun individual service workloads by appending one or more `--case=20x252-full-pair` style
arguments to the holdings command.

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -p:EnableWindowsTargeting=true -m:3
export DOTNET_TieredCompilation=0 DOTNET_gcServer=0
probe=benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll
dotnet "$probe" --holdings-example
dotnet "$probe" --holdings-distribution
dotnet "$probe" --holdings-distribution --diagnostics-only
dotnet "$probe" --distribution
dotnet "$probe" --loss-sampling
dotnet "$probe" --credit-comparison
dotnet "$probe" --loss-calibration
dotnet "$probe" --loss-holdout
# Expected exit 1 for the fixed normal draw outside its mean interval.
dotnet "$probe" --loss-sampling --json
```

The kernel uses repeating integers from −3 to 3, the same values shifted by 10¹²,
a 1,000 every 127th entry, or masses cycling from 1 to 5. Batch sizes are the larger of
one and floor(100,000/N) for the kernel or floor(10,000/N) for decimal arithmetic.
Presentation uses 50 calls per batch. Isolated diagnostics use 100. Other probes use one. The service uses weekday bars
through 2026-12-18, staggered price cycles, USD 10,000 per position and a sale of half
the first position in paired cases. IID runs use the predeclared smoke stream for each cell.

## Results

### A. Empirical kernel

Time in µs per distribution (median and median absolute deviation). Throughput in millions of observations/s. Errors are absolute differences for κ₁–κ₄ against the independent shifted decimal calculation. The decimal routine supplies a reference for the four cumulants only. No prior kernel produced the full summary.

| N | Input | µs (MAD) | M/s | B/op | GC 0/1/2 | Absolute error | Decimal µs (MAD) |
|---:|---|---:|---:|---:|---|---|---:|
| 252 | ordinary | 8.36 (1.18) | 30.14 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 41.05 (7.45) |
| 252 | offset | 7.48 (0.74) | 33.67 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 39.86 (6.39) |
| 252 | tail | 9.16 (1.89) | 27.52 | 1,360 | 0/0/0 | 0, 9.095E-13, 0, 1.907E-06 | 190.90 (15.11) |
| 252 | weighted | 11.35 (0.41) | 22.21 | 1,360 | 0/0/0 | 0, 4.441E-16, 1.388E-17, 3.553E-15 | 188.53 (24.43) |
| 2,520 | ordinary | 69.80 (7.57) | 36.11 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 390.30 (59.50) |
| 2,520 | offset | 70.01 (14.06) | 35.99 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 356.80 (16.37) |
| 2,520 | tail | 65.43 (9.85) | 38.51 | 1,360 | 0/0/0 | 0, 0, 9.313E-10, 9.537E-07 | 1,908.80 (138.43) |
| 2,520 | weighted | 100.14 (19.62) | 25.17 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 471.07 (119.47) |
| 100,000 | ordinary | 2,746.40 (495.80) | 36.41 | 1,360 | 0/0/0 | 0, 4.441E-16, 3.902E-16, 1.066E-14 | 21,720.20 (774.20) |
| 100,000 | offset | 2,572.10 (374.00) | 38.88 | 1,360 | 0/0/0 | 0, 4.441E-16, 1.008E-15, 1.066E-14 | 21,998.10 (588.50) |
| 100,000 | tail | 2,799.90 (546.60) | 35.72 | 1,360 | 0/0/0 | 0, 9.095E-13, 0, 1.907E-06 | 26,560.90 (1,684.80) |
| 100,000 | weighted | 4,081.40 (411.30) | 24.50 | 1,360 | 0/0/0 | 0, 0, 1.808E-16, 1.066E-14 | 84,490.10 (1,249.80) |
| 1,000,000 | ordinary | 30,693.10 (1,496.10) | 32.58 | 1,360 | 0/0/0 | 0, 0, 1.037E-16, 7.105E-15 | 271,407.40 (4,608.00) |
| 1,000,000 | offset | 31,119.30 (510.70) | 32.13 | 1,360 | 0/0/0 | 0, 0, 1.933E-16, 7.105E-15 | 271,857.70 (12,107.90) |
| 1,000,000 | tail | 31,338.10 (714.40) | 31.91 | 1,360 | 0/0/0 | 0, 9.095E-13, 9.313E-10, 9.537E-07 | 319,968.70 (9,612.30) |
| 1,000,000 | weighted | 36,105.60 (824.60) | 27.70 | 1,360 | 0/0/0 | 0, 0, 2.301E-16, 1.066E-14 | 837,216.90 (13,398.10) |

The allocated 1,360 bytes include the result and its fixed-size arrays. No collections
occurred in the kernel batches. At one million rows the four medians are 30.7–36.1 ms.
For the heavy-tail input, an absolute fourth-order difference of 1.907 × 10⁻⁶ is against a
cumulant near 7.5 × 10⁹. All components met 10⁻¹¹ + 10⁻¹² × |reference|. The reference
subtracts a known fixture origin before converting small integers to decimal.


### B. Stored-close service and presentation

The product caps are 200 holdings and 1,000 sessions. Sparse cases omit one interior close, dropping two adjacent moves. “Now” measures current holdings only, “pair” includes the proposal. The service reads temporary JSONL on every call. Setup, response serialization and presentation are timed separately or excluded. The SHA-256 of each serialized result after removing the new block matched the corresponding baseline.

| Holdings × requested sessions | Base ms (MAD) | With diagnostics ms (MAD) | Δ ms | Base B/op | Δ B/op | Response B / Δ | Presentation µs (MAD) | View Δ B/op |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 20x252-full-now | 164.85 (18.43) | 151.11 (20.31) | -13.74 (-8.3%) | 36,433,192 | +7,056 (+0.019%) | 28,880 / +540 | 135.45 (39.08) → 69.22 (10.02) | +1,544 |
| 20x252-full-pair | 155.97 (10.19) | 136.73 (2.60) | -19.24 (-12.3%) | 36,457,016 | +5,368 (+0.015%) | 32,904 / +1,030 | 116.31 (15.39) → 122.79 (14.71) | +2,200 |
| 20x252-sparse-now | 153.38 (10.89) | 143.38 (4.59) | -10.00 (-6.5%) | 36,428,432 | +1,512 (+0.004%) | 28,732 / +540 | 83.21 (4.03) → 69.08 (24.00) | +1,544 |
| 20x252-sparse-pair | 170.89 (31.42) | 144.98 (10.97) | -25.91 (-15.2%) | 36,443,408 | +4,920 (+0.014%) | 32,726 / +1,027 | 104.57 (7.39) → 129.17 (13.27) | +2,200 |
| 20x1000-full-now | 604.21 (33.79) | 540.39 (15.13) | -63.82 (-10.6%) | 128,145,696 | +5,080 (+0.004%) | 82,178 / +540 | 75.81 (11.55) → 80.90 (24.21) | +1,552 |
| 20x1000-full-pair | 586.33 (16.81) | 564.35 (38.59) | -21.97 (-3.7%) | 128,198,736 | +4,696 (+0.004%) | 96,450 / +1,031 | 100.43 (15.98) → 101.55 (13.75) | +2,208 |
| 20x1000-sparse-now | 636.35 (36.54) | 560.59 (37.93) | -75.76 (-11.9%) | 128,138,520 | -560 (-0.000%) | 82,033 / +540 | 76.61 (26.12) → 83.49 (15.66) | +1,544 |
| 20x1000-sparse-pair | 568.74 (23.85) | 553.94 (32.10) | -14.80 (-2.6%) | 128,190,168 | +3,544 (+0.003%) | 96,283 / +1,029 | 119.20 (31.13) → 77.05 (18.81) | +2,200 |
| 200x252-full-now | 1,572.52 (80.25) | 1,491.70 (106.75) | -80.82 (-5.1%) | 363,192,824 | -7,312 (-0.002%) | 87,145 / +541 | 267.21 (34.47) → 260.79 (14.19) | +1,544 |
| 200x252-full-pair | 1,546.29 (50.55) | 1,504.59 (57.64) | -41.70 (-2.7%) | 364,195,792 | +14,672 (+0.004%) | 93,682 / +1,031 | 411.41 (26.59) → 508.80 (78.73) | +2,200 |
| 200x252-sparse-now | 1,457.31 (38.53) | 1,441.56 (27.11) | -15.76 (-1.1%) | 363,160,560 | -4,496 (-0.001%) | 86,973 / +541 | 252.19 (24.72) → 293.50 (27.89) | +1,544 |
| 200x252-sparse-pair | 1,567.75 (78.45) | 1,466.08 (108.70) | -101.67 (-6.5%) | 364,141,568 | +176 (+0.000%) | 93,472 / +1,036 | 441.71 (31.77) → 455.37 (86.66) | +2,200 |
| 200x1000-full-now | 6,553.68 (173.31) | 6,010.65 (296.05) | -543.03 (-8.3%) | 1,274,848,768 | +14,976 (+0.001%) | 140,478 / +541 | 253.75 (28.11) → 247.58 (31.47) | +1,552 |
| 200x1000-full-pair | 6,365.47 (200.87) | 6,098.07 (267.90) | -267.40 (-4.2%) | 1,275,848,608 | +113,784 (+0.009%) | 157,046 / +1,035 | 447.21 (28.58) → 340.74 (25.76) | +2,208 |
| 200x1000-sparse-now | 6,348.45 (215.91) | 6,279.03 (131.67) | -69.42 (-1.1%) | 1,274,785,720 | +664 (+0.000%) | 140,383 / +538 | 272.74 (9.61) → 247.98 (41.80) | +1,544 |
| 200x1000-sparse-pair | 6,417.42 (199.87) | 6,402.13 (316.70) | -15.30 (-0.2%) | 1,275,823,784 | -8,600 (-0.001%) | 156,971 / +1,030 | 372.13 (11.80) → 369.78 (21.09) | +2,200 |

#### Reverse run and isolated cost

All first-run service medians favored the candidate. We repeated **every** case with the candidate
first. Each reported run uses the same three warm-ups and nine measured batches. The combined
timing delta is the difference between the two revisions’ average medians across both orders.
The percentage uses the average baseline median. It is descriptive and has no confidence bound.

The isolated probe first checks the whole new block against the service on the unformatted
Series values. It times validation, summary and DTO attachment with the input arrays prepared.
This excludes the existing storage, valuation and tail calculations. The two full service passes
both added 538–1,036 response bytes and 1,544–2,208 bytes per presentation. Allocation noise in
the asynchronous service exceeds the direct cost of the new block in several cases.

| Case | Reverse original ms (MAD) | Reverse candidate ms (MAD) | Reverse Δ ms | Reverse Δ B/op | Combined Δ ms | Isolated µs (MAD) | Isolated B/op |
|---|---:|---:|---:|---:|---:|---:|---:|
| 20x252-full-now | 136.84 (17.83) | 151.19 (13.63) | +14.35 (+10.5%) | +720 | +0.30 (+0.2%) | 14.45 (4.74) | 1,928 |
| 20x252-full-pair | 127.25 (3.22) | 147.15 (9.43) | +19.90 (+15.6%) | +2,864 | +0.33 (+0.2%) | 52.44 (4.87) | 3,704 |
| 20x252-sparse-now | 138.26 (8.56) | 136.83 (1.65) | -1.42 (-1.0%) | +144 | -5.71 (-3.9%) | 12.78 (2.40) | 1,928 |
| 20x252-sparse-pair | 171.52 (30.69) | 158.59 (3.59) | -12.92 (-7.5%) | -2,272 | -19.42 (-11.3%) | 27.44 (3.89) | 3,704 |
| 20x1000-full-now | 653.74 (25.70) | 567.92 (44.38) | -85.82 (-13.1%) | -296 | -74.82 (-11.9%) | 60.35 (7.21) | 1,928 |
| 20x1000-full-pair | 644.32 (37.52) | 550.25 (21.20) | -94.07 (-14.6%) | +3,160 | -58.02 (-9.4%) | 89.32 (15.29) | 3,704 |
| 20x1000-sparse-now | 674.35 (103.22) | 603.95 (18.39) | -70.40 (-10.4%) | -3,776 | -73.08 (-11.2%) | 61.66 (4.54) | 1,928 |
| 20x1000-sparse-pair | 592.05 (39.31) | 598.22 (21.55) | +6.17 (+1.0%) | +8,256 | -4.31 (-0.7%) | 88.09 (11.39) | 3,704 |
| 200x252-full-now | 1,629.16 (16.43) | 1,468.82 (38.61) | -160.33 (-9.8%) | -18,312 | -120.58 (-7.5%) | 25.65 (4.40) | 1,928 |
| 200x252-full-pair | 1,530.32 (37.74) | 1,654.70 (80.92) | +124.38 (+8.1%) | +6,904 | +41.34 (+2.7%) | 24.07 (5.13) | 3,704 |
| 200x252-sparse-now | 1,430.65 (54.90) | 1,639.81 (122.97) | +209.16 (+14.6%) | +6,136 | +96.70 (+6.7%) | 16.34 (6.65) | 1,928 |
| 200x252-sparse-pair | 1,481.88 (70.63) | 1,570.15 (84.50) | +88.28 (+6.0%) | -6,256 | -6.69 (-0.4%) | 25.57 (6.94) | 3,704 |
| 200x1000-full-now | 6,212.44 (287.55) | 6,795.72 (598.93) | +583.28 (+9.4%) | -1,208 | +20.13 (+0.3%) | 73.52 (8.18) | 1,928 |
| 200x1000-full-pair | 6,242.69 (409.08) | 6,296.66 (263.78) | +53.97 (+0.9%) | +26,352 | -106.71 (-1.7%) | 107.47 (14.81) | 3,704 |
| 200x1000-sparse-now | 6,026.93 (270.21) | 5,906.81 (140.19) | -120.12 (-2.0%) | -100,200 | -94.77 (-1.5%) | 65.85 (3.37) | 1,928 |
| 200x1000-sparse-pair | 6,423.28 (359.25) | 6,546.33 (92.34) | +123.05 (+1.9%) | +16,656 | +53.88 (+0.8%) | 107.37 (6.62) | 3,704 |

Three reverse medians crossed the task’s +10% latency trigger. We timed the same cases twice
more, original first and then candidate first. Each argument was of the form
`--case=20x252-full-now`. Each pair below shows original → candidate ms (MAD).
None of the allocation increases approached 10%.

| Case | Original first | Δ ms | Candidate first | Δ ms |
|---|---|---:|---|---:|
| 20x252-full-now | 138.62 (12.63) → 162.03 (37.45) | +23.41 (+16.9%) | 143.84 (6.36) → 170.18 (5.47) | +26.34 (+18.3%) |
| 20x252-full-pair | 148.87 (11.16) → 136.32 (12.74) | -12.55 (-8.4%) | 142.59 (1.69) → 149.56 (3.22) | +6.97 (+4.9%) |
| 200x252-sparse-now | 1,359.33 (16.13) → 1,462.72 (74.39) | +103.39 (+7.6%) | 1,487.77 (87.87) → 1,480.80 (68.63) | -6.97 (-0.5%) |

The 20 × 252 full current-only case increased 17.6% across these two repeats. We then ran
eight fresh process pairs for just this case, alternating which executable went first.
Median paired change was −7.51 ms (−5.2%), range −29.5% to +17.1%. One of eight exceeded
+10%. Median allocation difference was +580 B/op. Linux process CPU across the three warm-ups
and nine timed calls changed by a median −4.9% per pair (−20.6% to +20.1%). CPU here is
the change in total user and system ticks from the wire result to the service timing line,
divided by twelve. It includes multiple threads. Isolating the new work gave 14.45 µs and
1,928 B/op. There is substantial run-to-run variation and no stable direction. The earlier
slowdowns remain visible. These measurements cannot resolve a small end-to-end change.


### C. IID sampling, comparison and end-to-end streaming

Each time is ms (MAD), followed by throughput in millions of draws/s. The comparison-only input buffer is prepared in advance and released before sampling the end-to-end process peak. Whole-process memory includes the runtime and the sampler thread. ResourceProbe samples every 10 ms and at exit. Short-lived peaks can be missed. “B/op” reports generation, comparison, then the complete stream.

| Family | N | Generate | Compare | Stream | B/op | Peak managed / resident MiB | Smoke | Max. error |
|---|---:|---:|---:|---:|---|---:|---|---:|
| Normal | 10,000 | 0.441 (0.054) / 22.67 | 0.086 (0.000) / 115.74 | 0.546 (0.089) / 18.30 | 192 / 1600 / 1736 | 0.18 / 38.52 | Inconclusive | 9.77E-15 |
| Normal | 100,000 | 6.126 (0.400) / 16.32 | 1.238 (0.143) / 80.78 | 6.547 (0.608) / 15.27 | 192 / 1600 / 1736 | 0.19 / 38.80 | Discrepancy | 1.039E-13 |
| Normal | 1,000,000 | 60.001 (4.047) / 16.67 | 12.595 (0.832) / 79.40 | 67.236 (1.533) / 14.87 | 192 / 1600 / 1736 | 0.28 / 38.91 | WithinBounds | 1.164E-13 |
| Binomial | 10,000 | 0.959 (0.238) / 10.43 | 0.095 (0.001) / 105.37 | 0.730 (0.037) / 13.69 | 192 / 1600 / 1736 | 0.19 / 39.05 | WithinBounds | 4.49E-13 |
| Binomial | 100,000 | 10.051 (0.897) / 9.95 | 1.057 (0.089) / 94.59 | 10.617 (0.533) / 9.42 | 192 / 1600 / 1736 | 0.19 / 39.05 | WithinBounds | 4.495E-12 |
| Binomial | 1,000,000 | 89.709 (0.715) / 11.15 | 13.801 (0.787) / 72.46 | 112.730 (13.595) / 8.87 | 192 / 1600 / 1736 | 0.30 / 39.05 | WithinBounds | 1.031E-11 |
| Compound Poisson | 10,000 | 0.580 (0.011) / 17.24 | 0.093 (0.001) / 107.64 | 0.650 (0.018) / 15.38 | 192 / 1600 / 1736 | 0.19 / 39.26 | WithinBounds | 4.556E-13 |
| Compound Poisson | 100,000 | 7.633 (0.483) / 13.10 | 1.280 (0.277) / 78.11 | 9.690 (0.537) / 10.32 | 192 / 1600 / 1736 | 0.18 / 39.30 | WithinBounds | 1.927E-11 |
| Compound Poisson | 1,000,000 | 80.073 (0.752) / 12.49 | 19.698 (3.647) / 50.77 | 88.258 (3.939) / 11.33 | 192 / 1600 / 1736 | 0.30 / 39.38 | WithinBounds | 1.049E-11 |

“Max. error” is the largest absolute difference between the streamed estimates and the
two-pass calculation in the respective native units. Each metric is checked individually
against 2 × 10⁻¹⁰ × (1 + |reference|) before timing. This is a numerical cross-check.
Generation alone consumes the sequence with a sum, which has its own cost. Timings in
separate columns need not add up.

The comparison performs a fixed number of updates per draw and allocates 1,600 bytes
per run at all three sizes. End-to-end allocation was 1,736 bytes. A second process
reproduced all nine streams’ status and error summaries. Its one-million-draw times were
69.18 (4.25), 104.03 (5.38) and 96.84 (8.22) ms in table order. Both JSON exports were
byte-identical, including the normal mean discrepancy at 100,000 draws. Export exit 1
is expected. The credit-only command exited 0. See [the intervals](distribution-analytics.md)
for the separate holdout decision on the 10,000-draw normal case.

The first memory probe used a growing temporary buffer that left pool segments behind,
with a measured process managed peak of 8.32 MiB. The reported run allocates the comparison
input at its exact length in a separate method, collects it, then samples a fresh streaming
run. Managed peaks were 0.18–0.30 MiB across the two processes. Longer runs include more
sampler activity. Process residency includes framework memory. The offline calibration
intentionally uses a reusable reference buffer and is outside these streaming measurements.

## Review map

| Question | Implementation | Independent check |
|---|---|---|
| A. Which law and units? | `Meridian.FSharp/Risk/Distribution.fs`, compiled before portfolio risk | `DistributionTests` calls the F# module directly from C#. Four atoms, rational replication, Bell inversion, 16 pairs, dependence refusal and finite JSON. |
| A. Can rounding hide dispersion? | Compensated shifted sums, separate powers of two for values, spread and masses | Integer offsets, signed cancellation, subnormal masses, adjacent values and 22,596 two-point checks with a closed-form Bernoulli oracle. |
| A. Was a legacy estimator changed? | Existing selection, overwrite and QuantScript paths left in place | `DistributionCompatibilityTests` and `StatisticsEngineTests` pin the different conventions on the original code and the candidate. |
| B. Are sessions and signs comparable? | `HoldingsLossStudyService` attaches `HoldingsLossDistribution` once per result after `Measure` | `HoldingsLossStudyServiceTests` derives losses from synthetic closes. It covers partial history, gaps, duplicates, later closes, exits, offsets, exclusions and failed comparisons. |
| B. Can earlier evidence still be read? | Optional `HoldingsLossStudyDto.Distribution`, no digest or storage change | Tied fractional tail, known input digest, old and new JSON round trips. Full legacy field comparison in the service probe. Separate kept study tests exercise account and tamper rejection. |
| B. What can an operator see? | Existing endpoint, shared presentation, WPF table and browser panel | The `LossStudy_*` tests cover the ViewTrades boundary, unknown scopes and a dated sample in USD. Client tests include `HoldingsLossStudyPresentationTests`, `HoldingsLossStudyViewModelTests` and `portfolio-loss-study.test.tsx`. See platform evidence below. |
| C. Does the model have the stated moments? | `Backtesting/Research/AnalyticalLossModel.cs` | `AnalyticalLossModelTests` checks the five laws, split Poisson counts, finite credit PMF and common-factor counterexample. |
| C. Can a false or unsupported comparison pass? | `LossModelComparison`, `SyntheticLossSamples`, `LossCalibration` | `LossModelComparisonTests` checks inclusive bounds, eligibility before enumeration, a repeated block, wrong LGD, probability, unit, sign, support, altered shape, cancellation and deterministic replay. Offline reference and holdout probes use separate streams. |

## What was checked

All cases used synthetic inputs. GitHub checks and the independent human financial review are
separate. The PR records final validation, including any unavailable or failing checks.
The numbers below count cases per focused invocation. The filters can overlap.

| Area | Original behavior | Implementation check |
|---|---|---|
| Legacy estimates, holdings and replay | 80 Backtesting tests plus 4 fixture checks against the original code | 124 passed on the service, replay and compatibility filters. All 16 legacy response hashes matched. |
| Risk, kernel and HTTP | 8 scenario tests and 2 HTTP tests | 22 passed after the numerical fixes, including 11 kernel, 8 scenario and 3 HTTP tests. The USD request left sample cash and quantity unchanged. |
| Synthetic laws | No equivalent comparator | 25 passed, including the nine fixed streams, seeded smoke and injected errors. The offline holdout counts match in both implementations. |
| QuantScript | 22 passed, including the characterization fixture | Estimator preserved. See the final run for the repeated filter. |
| Shared presentation | 13 passed | 14 passed, including old payloads, mismatched metadata and missing statistics. |
| Browser panel | 11 passed | 19 passed. Chromium read the 60-session service response at 1,024 and 1,440 px. Each run used one intercepted POST, exercised keyboard focus and had no horizontal page overflow. |
| Windows desktop | No Windows runtime on this host | Full Windows-targeted application and tests cross-compiled. Execution aborted before any test ran because Linux lacks Microsoft.WindowsDesktop.App 10.0. No runtime pass claimed. |

The original 30-session tied-loss fixture used 1.5 tail sessions at 95%. VaR and expected
shortfall were USD 50, proposed shortfall USD 25 and annual volatility 1,210.941497490621
before the trade. The input digest remained
`dc0ed812b9afdc8e0481fbd0141b80bee5de363d05677f2a41ffb315b81c86f6`.
The 60-session paired example retained its 25 original fields and input digest
`4c94c803cc88a21cc79853d389f4b1caeb4dfacad454cf46565e9e62f0a87f6e`.
Both VaR and shortfall decreased from USD 3 to USD 1.50. Decimal close construction
and binary64 returns introduce noise below 10⁻⁹ USD in these daily moves.

A separate agent reviewed estimator direction, underflow, incomplete evidence, paired
alignment, provenance, as-of dates, dependence and calibration. Defects fixed and retested
included rare-mass centering, sign cancellation, Pearson overflow, underflow reported as
zero, credit support, interval range and display of signed zero. The agent reproduced rare-event
identities and invalid-tuple rejection on the rebuilt F# assembly. This was an AI review.
Independent human review and the owner's merge decision remain open.

The recommended PostgreSQL rehearsal ran against a new disposable PostgreSQL 17 container
on loopback. The first startup check raced initialization and succeeded on retry. The suggested
filter passed the two recurring-journal cases but produced an empty result in the separate tax-lot
process, which failed receipt validation. Selecting both `RecurringJournalCalculationPostgresTests`
and `AtomicTaxLotJournalStoreTests` produced two fresh receipts with 2 and 202 passes, no skips.
The validator passed and the container and its anonymous volume were removed. This checks
related invariants only. There is no new store or change to the schema.

### Limits of local evidence

The broader `check:design-system:browser` run failed on **both** trees after the same 27
cases, before expanded cases. Both received two HTTP 501 responses for the fixture
`/api/workstation/runs/history?limit=500`. Only the original run also received two search
fixture errors. Three accessibility scans on each tree reported zero violations before
the failure. The default launcher attempted to start two dev servers in one directory,
which Vite locked. Both comparisons used the supported `--backend-url` with a second
isolated copy of the matching dashboard and design assets. Neither used a live service.
