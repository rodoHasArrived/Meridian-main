# Distribution analytics measurements

These local Release measurements use synthetic inputs. See the [statistical method](distribution-analytics.md)
for inference limits. No equivalent of the kernel or streamed comparator existed on main.

| Measurement | Git revision |
|---|---|
| Original checkout | `91c5c83011423de7d8a47c63e92be2ed2dcf65eb` |
| Updated main used for the comparison | `a571afaf48beec45dbb32ca700770b81b0247e85` |
| Updated main with only the measurement probe | Tree `86182da833479192613051b18ee00011e30c9f77` |
| Implementation for all three tables | `308b95ecb8687c7e7262eafccdf3a08b55583fb3` |

While the work was in progress, #4933 added benchmark commands, renamed the pipeline
build symbol and set GC adaptation mode to zero. The tables compare builds after those changes.
The baseline added just the original probe and two switches. The baseline export matched
all 20,714 Git blobs. We checked the application assemblies in each benchmark output
against that revision’s own Release assemblies before timing. We also compared the
original baseline’s service, contract, F# and presentation binaries with and without
the probe. They were byte-identical.

Measurements on 2026-12-28 used Debian 13 x64 on a Xeon Platinum 8573C, five visible processors with a
four-CPU quota and 16 GiB memory. SDK 10.0.100, .NET 10.0.0, workstation GC and tiering
off. The shared VM can experience scheduling delays. There were no concurrent builds or
other probes during timing. Each cell uses three warm-ups followed by nine timed batches.
Each row shows the median and the median absolute deviation (MAD). Whole-process allocation
uses `GC.GetTotalAllocatedBytes(true)`, including asynchronous service work. Collection counts
span the nine batches. A callback result stays live through the end of each invocation.

## Reproduction

From the task branch, reproduce the baseline in a fresh directory. Adapt only the context
line for the renamed preprocessor symbol. The same patch applied to a temporary index over
the updated main produced the tree above.

```bash
base=a571afaf48beec45dbb32ca700770b81b0247e85
probe_commit=dc011d3bd4abd7c7dcfbe88b340bf43fe94fff02
scratch=$(mktemp -d)
git archive "$base" | tar -xf - -C "$scratch"
git diff "$probe_commit^" "$probe_commit" |
  sed '/^ /s/!PIPELINE_ONLY$/!PIPELINE_BUDGET_ONLY/' |
  git -C "$scratch" apply -
```

Run the build and first two probes from that directory and the full list from a clean
export of the implementation commit. For the reverse pass, run the service with diagnostics
first. Append one or more `--case=20x252-full-pair` arguments to repeat individual workloads.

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
| 252 | ordinary | 19.54 (4.57) | 12.89 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 46.96 (6.01) |
| 252 | offset | 15.69 (2.41) | 16.06 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 48.45 (4.44) |
| 252 | tail | 18.82 (2.46) | 13.39 | 1,360 | 0/0/0 | 0, 9.095E-13, 0, 1.907E-06 | 205.56 (31.40) |
| 252 | weighted | 33.16 (7.03) | 7.60 | 1,360 | 0/0/0 | 0, 4.441E-16, 1.388E-17, 3.553E-15 | 193.36 (33.98) |
| 2,520 | ordinary | 92.48 (21.37) | 27.25 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 453.73 (50.87) |
| 2,520 | offset | 66.33 (3.39) | 37.99 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 394.23 (24.40) |
| 2,520 | tail | 67.24 (4.76) | 37.48 | 1,360 | 0/0/0 | 0, 0, 9.313E-10, 9.537E-07 | 1,678.07 (198.70) |
| 2,520 | weighted | 97.24 (17.64) | 25.91 | 1,360 | 0/0/0 | 0, 0, 0, 0 | 380.20 (17.93) |
| 100,000 | ordinary | 2,421.60 (148.90) | 41.30 | 1,360 | 0/0/0 | 0, 4.441E-16, 3.902E-16, 3.553E-15 | 18,393.10 (748.80) |
| 100,000 | offset | 2,356.90 (107.90) | 42.43 | 1,360 | 0/0/0 | 0, 4.441E-16, 1.008E-15, 3.553E-15 | 17,930.10 (1,305.40) |
| 100,000 | tail | 2,510.40 (198.50) | 39.83 | 1,360 | 0/0/0 | 0, 9.095E-13, 0, 1.907E-06 | 23,771.70 (845.90) |
| 100,000 | weighted | 2,719.00 (141.60) | 36.78 | 1,360 | 0/0/0 | 0, 0, 1.808E-16, 0 | 73,111.90 (8,467.90) |
| 1,000,000 | ordinary | 26,862.90 (2,907.60) | 37.23 | 1,360 | 0/0/0 | 0, 0, 1.037E-16, 0 | 239,720.60 (13,528.20) |
| 1,000,000 | offset | 28,562.60 (3,238.50) | 35.01 | 1,360 | 0/0/0 | 0, 0, 1.933E-16, 0 | 231,980.90 (5,904.30) |
| 1,000,000 | tail | 26,117.50 (1,220.60) | 38.29 | 1,360 | 0/0/0 | 0, 9.095E-13, 9.313E-10, 9.537E-07 | 277,982.60 (8,963.70) |
| 1,000,000 | weighted | 32,799.00 (1,926.10) | 30.49 | 1,360 | 0/0/0 | 0, 0, 2.301E-16, 3.553E-15 | 714,073.50 (54,981.00) |

The allocated 1,360 bytes include the result and its fixed-size arrays. No collections
occurred in the kernel batches. Across all four inputs, median time grew by a factor of
10.4–12.1 as the row count grew from 100,000 to one million. Each pass
visits every row once. The slowest million-row median was 32.80 ms. For the heavy-tail
input, an absolute fourth-order difference of 1.907 × 10⁻⁶ is against a cumulant near
7.5 × 10⁹. All components met 10⁻¹¹ + 10⁻¹² × |reference|. The independent calculation
subtracts a known fixture origin before converting small integers to decimal.

### B. Stored-close service and presentation

The product caps are 200 holdings and 1,000 sessions. Sparse cases omit one interior close, dropping two adjacent moves. “Now” measures current holdings only, “pair” includes the proposal. The service reads temporary JSONL on every call. Setup, response serialization and presentation are timed separately or excluded. The SHA-256 of each serialized result after removing the new block matched the corresponding baseline.

| Holdings × requested sessions | Base ms (MAD) | With diagnostics ms (MAD) | Δ ms | Base B/op | Δ B/op | Response B / Δ | Presentation µs (MAD) | View Δ B/op |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 20x252-full-now | 78.63 (5.56) | 84.41 (1.49) | +5.78 (+7.3%) | 36,435,208 | +2,336 (+0.006%) | 28,880 / +540 | 44.12 (3.07) → 45.62 (3.00) | +1,544 |
| 20x252-full-pair | 82.91 (6.30) | 83.11 (3.30) | +0.20 (+0.2%) | 36,453,744 | +8,464 (+0.023%) | 32,904 / +1,030 | 61.67 (3.24) → 64.09 (7.05) | +2,200 |
| 20x252-sparse-now | 82.16 (4.70) | 80.03 (2.46) | -2.13 (-2.6%) | 36,424,976 | +3,288 (+0.009%) | 28,732 / +540 | 52.77 (9.69) → 48.86 (5.94) | +1,544 |
| 20x252-sparse-pair | 85.96 (7.92) | 73.26 (2.16) | -12.70 (-14.8%) | 36,448,536 | -552 (-0.002%) | 32,726 / +1,027 | 57.36 (2.35) → 67.80 (6.03) | +2,200 |
| 20x1000-full-now | 310.84 (17.00) | 337.61 (16.78) | +26.77 (+8.6%) | 128,142,296 | +928 (+0.001%) | 82,178 / +540 | 39.68 (1.28) → 51.64 (5.20) | +1,552 |
| 20x1000-full-pair | 344.69 (14.38) | 329.15 (27.64) | -15.54 (-4.5%) | 128,202,080 | -9,376 (-0.007%) | 96,450 / +1,031 | 66.80 (3.57) → 107.14 (7.52) | +2,208 |
| 20x1000-sparse-now | 317.77 (25.23) | 328.18 (17.44) | +10.41 (+3.3%) | 128,134,960 | +5,088 (+0.004%) | 82,033 / +540 | 42.19 (1.48) → 60.29 (4.35) | +1,544 |
| 20x1000-sparse-pair | 359.37 (31.25) | 294.39 (15.08) | -64.97 (-18.1%) | 128,188,120 | +5,056 (+0.004%) | 96,283 / +1,029 | 66.10 (9.15) → 66.61 (3.38) | +2,200 |
| 200x252-full-now | 840.67 (104.08) | 849.42 (75.09) | +8.75 (+1.0%) | 363,194,904 | -20,744 (-0.006%) | 87,145 / +541 | 186.25 (19.11) → 174.18 (8.14) | +1,544 |
| 200x252-full-pair | 881.37 (24.57) | 835.12 (28.63) | -46.26 (-5.2%) | 364,175,376 | +10,248 (+0.003%) | 93,682 / +1,031 | 323.96 (48.76) → 339.02 (44.36) | +2,200 |
| 200x252-sparse-now | 786.40 (48.69) | 818.91 (47.22) | +32.51 (+4.1%) | 363,137,416 | +14,192 (+0.004%) | 86,973 / +541 | 187.17 (15.86) → 206.92 (20.07) | +1,544 |
| 200x252-sparse-pair | 798.39 (29.87) | 883.60 (35.12) | +85.21 (+10.7%) | 364,139,808 | +5,408 (+0.001%) | 93,472 / +1,036 | 299.83 (18.71) → 289.45 (14.55) | +2,200 |
| 200x1000-full-now | 3,505.08 (142.73) | 3,532.65 (61.06) | +27.57 (+0.8%) | 1,274,833,344 | +568 (+0.000%) | 140,478 / +542 | 170.43 (3.58) → 173.12 (8.75) | +1,552 |
| 200x1000-full-pair | 3,654.63 (151.98) | 4,054.55 (500.25) | +399.91 (+10.9%) | 1,275,858,752 | +16,384 (+0.001%) | 157,046 / +1,035 | 286.91 (10.96) → 387.01 (13.64) | +2,208 |
| 200x1000-sparse-now | 3,523.21 (163.12) | 3,669.67 (112.17) | +146.46 (+4.2%) | 1,274,831,432 | -39,640 (-0.003%) | 140,383 / +538 | 168.93 (5.05) → 173.17 (8.43) | +1,544 |
| 200x1000-sparse-pair | 3,738.70 (57.75) | 3,625.21 (86.03) | -113.49 (-3.0%) | 1,275,791,680 | +1,632 (+0.000%) | 156,971 / +1,030 | 309.57 (46.03) → 332.80 (28.10) | +2,200 |

#### Reverse run and isolated cost

Every service case ran again with the candidate first. Both orders use the same
three warm-ups and nine measurements. The combined delta is the difference between
average medians, relative to the average original median for the percentage. These
descriptive measurements on a shared VM cannot resolve a small performance change.

The isolated probe first checks the complete new block against the service on the
unformatted Series values. It times alignment checks, summary and DTO attachment with
the arrays ready. File reads, valuation and tail calculations are excluded. Both passes
added 538–1,036 response bytes and 1,544–2,208 bytes per presentation. Direct costs
were 9.80–91.76 µs. The largest observed increase in whole-service allocation was
0.024% or less, well below the 10% investigation threshold.

| Case | Reverse original ms (MAD) | Reverse candidate ms (MAD) | Reverse Δ ms | Reverse Δ B/op | Combined Δ ms | Isolated µs (MAD) | Isolated B/op |
|---|---:|---:|---:|---:|---:|---:|---:|
| 20x252-full-now | 86.00 (3.23) | 82.36 (5.50) | -3.64 (-4.2%) | +4,672 | +1.07 (+1.3%) | 9.80 (0.38) | 1,928 |
| 20x252-full-pair | 82.80 (1.73) | 88.89 (9.98) | +6.09 (+7.4%) | +480 | +3.14 (+3.8%) | 17.56 (0.76) | 3,704 |
| 20x252-sparse-now | 85.19 (1.72) | 79.15 (4.92) | -6.03 (-7.1%) | +6,664 | -4.08 (-4.9%) | 21.09 (10.93) | 1,928 |
| 20x252-sparse-pair | 85.45 (4.87) | 91.11 (8.48) | +5.66 (+6.6%) | +3,136 | -3.52 (-4.1%) | 18.72 (1.61) | 3,704 |
| 20x1000-full-now | 413.24 (40.06) | 328.34 (15.02) | -84.90 (-20.5%) | +2,696 | -29.06 (-8.0%) | 41.12 (6.48) | 1,928 |
| 20x1000-full-pair | 396.80 (58.52) | 336.30 (42.35) | -60.50 (-15.2%) | +3,216 | -38.02 (-10.3%) | 75.61 (7.14) | 3,704 |
| 20x1000-sparse-now | 336.66 (21.15) | 325.00 (16.39) | -11.66 (-3.5%) | +4,224 | -0.63 (-0.2%) | 37.22 (2.09) | 1,928 |
| 20x1000-sparse-pair | 376.63 (12.39) | 323.33 (31.57) | -53.30 (-14.2%) | +1,552 | -59.14 (-16.1%) | 65.82 (2.91) | 3,704 |
| 200x252-full-now | 885.77 (42.80) | 849.71 (57.97) | -36.07 (-4.1%) | +4,392 | -13.66 (-1.6%) | 48.98 (18.34) | 1,928 |
| 200x252-full-pair | 935.56 (47.37) | 869.42 (30.13) | -66.14 (-7.1%) | +14,120 | -56.20 (-6.2%) | 51.19 (15.86) | 3,704 |
| 200x252-sparse-now | 946.61 (70.25) | 849.40 (63.65) | -97.21 (-10.3%) | -10,168 | -32.35 (-3.7%) | 47.89 (30.46) | 1,928 |
| 200x252-sparse-pair | 973.38 (51.14) | 798.40 (52.07) | -174.99 (-18.0%) | -11,848 | -44.89 (-5.1%) | 57.68 (25.36) | 3,704 |
| 200x1000-full-now | 4,185.09 (250.68) | 3,899.70 (251.81) | -285.39 (-6.8%) | -23,536 | -128.91 (-3.4%) | 91.76 (13.43) | 1,928 |
| 200x1000-full-pair | 4,256.67 (285.11) | 3,828.80 (252.68) | -427.87 (-10.1%) | +43,616 | -13.98 (-0.4%) | 67.16 (3.16) | 3,704 |
| 200x1000-sparse-now | 4,033.05 (248.19) | 3,649.02 (56.19) | -384.03 (-9.5%) | -107,640 | -118.79 (-3.1%) | 36.42 (1.63) | 1,928 |
| 200x1000-sparse-pair | 4,193.63 (290.01) | 3,586.07 (120.60) | -607.55 (-14.5%) | +72,784 | -360.52 (-9.1%) | 65.68 (4.10) | 3,704 |

The two paired cases that exceeded +10% in the first pass both changed direction in
the reverse pass. Each then ran twice more, once per order. Times are original →
candidate ms (MAD).

| Case | Original first | Δ ms | Candidate first | Δ ms | Combined Δ ms |
|---|---|---:|---|---:|---:|
| 200x252-sparse-pair | 827.39 (28.01) → 1,177.27 (233.05) | +349.88 (+42.3%) | 790.08 (21.69) → 942.58 (71.29) | +152.50 (+19.3%) | +251.19 (+31.1%) |
| 200x1000-full-pair | 3,793.66 (230.77) → 3,811.31 (169.26) | +17.65 (+0.5%) | 3,763.48 (204.79) → 3,668.73 (241.41) | -94.75 (-2.5%) | -38.55 (-1.0%) |

The sparse 200 × 252 pair increased 31.1% across these repeats. Eight fresh process
pairs, alternating the first executable, gave a median paired change of +21.30 ms
(MAD 37.59 ms), or +2.6% (range −3.3% to +11.5%). Two of eight exceeded +10%.
Median paired allocation increased 7,852 bytes (0.0022%). Medians of the collection
counts across the eight processes were the same on both builds, 118 / 103.5 / 96
for generations 0 / 1 / 2 across nine measured calls.

For the same eight pairs, process CPU time per call changed by a median −0.8%
(range −4.6% to +11.8%). We divided the increase in Linux user and system ticks
between the serialized result and service timing line by the tick frequency and
twelve calls, including warm-ups. This counts all threads. The isolated addition
was 57.68 µs and 3,704 bytes. The end-to-end increase above 10% did not persist.
The occasional slow runs remain unexplained.

An earlier run on the original main with the probe alone (`dc011d3bd4`) against
`9d586ac34a` also showed scheduling variation. For 20 × 252 current only, a +17.6%
increase on two reruns became −7.51 ms (−5.2%) across eight more alternating pairs.
No speedup is inferred from either experiment.

### C. IID sampling, comparison and end-to-end streaming

Each time is ms (MAD), followed by throughput in millions of draws/s. The comparison-only input buffer is prepared in advance and released before sampling the end-to-end process peak. Whole-process memory includes the runtime and the sampler thread. ResourceProbe samples every 10 ms and at exit. Short-lived peaks can be missed. “B/op” reports generation, comparison, then the complete stream.

| Family | N | Generate | Compare | Stream | B/op | Peak managed / resident MiB | Smoke | Max. error |
|---|---:|---:|---:|---:|---|---:|---|---:|
| Normal | 10,000 | 0.416 (0.024) / 24.06 | 0.104 (0.018) / 95.88 | 0.542 (0.050) / 18.46 | 192 / 1632 / 1768 | 0.18 / 41.05 | Inconclusive | 9.77E-15 |
| Normal | 100,000 | 4.631 (0.394) / 21.59 | 0.921 (0.051) / 108.62 | 5.093 (0.140) / 19.63 | 192 / 1632 / 1768 | 0.19 / 41.32 | Discrepancy | 1.039E-13 |
| Normal | 1,000,000 | 48.592 (1.588) / 20.58 | 10.364 (0.557) / 96.49 | 64.814 (8.933) / 15.43 | 192 / 1632 / 1768 | 0.23 / 41.41 | WithinBounds | 1.164E-13 |
| Binomial | 10,000 | 0.853 (0.084) / 11.73 | 0.094 (0.001) / 106.38 | 0.910 (0.176) / 10.99 | 192 / 1632 / 1768 | 0.19 / 41.58 | WithinBounds | 4.49E-13 |
| Binomial | 100,000 | 7.586 (0.724) / 13.18 | 1.112 (0.099) / 89.95 | 8.733 (0.329) / 11.45 | 192 / 1632 / 1768 | 0.19 / 41.58 | WithinBounds | 4.495E-12 |
| Binomial | 1,000,000 | 79.386 (0.941) / 12.60 | 11.495 (0.585) / 87.00 | 85.903 (0.900) / 11.64 | 192 / 1632 / 1768 | 0.29 / 41.58 | WithinBounds | 1.031E-11 |
| Compound Poisson | 10,000 | 0.667 (0.024) / 14.98 | 0.095 (0.002) / 105.37 | 0.632 (0.016) / 15.82 | 192 / 1632 / 1768 | 0.19 / 41.86 | WithinBounds | 4.556E-13 |
| Compound Poisson | 100,000 | 6.660 (0.248) / 15.01 | 1.231 (0.254) / 81.21 | 7.681 (0.412) / 13.02 | 192 / 1632 / 1768 | 0.19 / 41.85 | WithinBounds | 1.927E-11 |
| Compound Poisson | 1,000,000 | 68.869 (0.636) / 14.52 | 11.503 (0.931) / 86.93 | 77.109 (2.447) / 12.97 | 192 / 1632 / 1768 | 0.28 / 41.85 | WithinBounds | 1.049E-11 |

“Max. error” is the largest absolute difference between the streamed estimates and the
two-pass calculation in the respective native units. Each metric is checked individually
against 2 × 10⁻¹⁰ × (1 + |reference|) before timing. This is a numerical cross-check.
Generation alone consumes the sequence with a sum, which has its own cost. Timings in
separate columns need not add up.

The comparison performs a fixed number of updates per draw. For the 100-fold increase
from 10,000 to one million draws, comparison time grew by 99.4–122.3 times. It allocated 1,632 bytes
per run at all three sizes. There were no collections in the measured batches. End-to-end
allocation was 1,768 bytes. A second process reproduced all nine streams’ statuses and
error summaries. Its one-million-draw times were
70.27 (7.15), 87.04 (1.72) and 81.34 (4.27) ms in table order. Both JSON exports were
byte-identical, including the normal mean discrepancy at 100,000 draws. Export exit 1
is expected. The credit-only command exited 0. See [the intervals](distribution-analytics.md)
for the separate holdout decision on the 10,000-draw normal case.

The first memory probe used a growing temporary buffer that left pool segments behind,
with a measured process managed peak of 8.32 MiB. The reported run allocates the comparison
input at its exact length in a separate method, collects it, then samples a fresh streaming
run. Managed peaks were 0.18–0.30 MiB across the two processes. Resident peaks were
41.05–42.35 MiB. Longer runs include more sampler activity. Process residency includes
framework memory. The offline calibration intentionally uses a reusable reference buffer
and is outside these streaming measurements.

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
| Legacy estimates, holdings and replay | 80 Backtesting cases and a four-case characterization run on the original code. These share the tied-loss fixture. | 124 passed on the service, replay and compatibility filters. All 16 legacy response hashes matched. |
| Risk, kernel and HTTP | 8 scenario tests and 2 HTTP tests | 26 passed after the numerical fixes, including 15 kernel, 8 scenario and 3 HTTP tests. The USD request left sample cash and quantity unchanged. |
| Synthetic laws | No equivalent comparator | 25 passed, including the nine fixed streams, seeded smoke and injected errors. The offline holdout counts match in both implementations. |
| QuantScript | 22 passed, including the characterization fixture | Estimator preserved. See the final run for the repeated filter. |
| Shared presentation | 13 passed | 14 passed, including old payloads, mismatched metadata and missing statistics. |
| Browser panel | 11 passed | 19 passed. Chromium read the 60-session service response in four light and dark views. Keyboard focus, HTTP 403 cleanup, legacy results, mismatched evidence and recovery passed. Axe reported no violations or incomplete results in the new section. |
| Windows desktop | No Windows runtime on this host | Full Windows-targeted application and tests cross-compiled. Execution aborted before any test ran because Linux lacks Microsoft.WindowsDesktop.App 10.0. A supplemental Linux CoreCLR probe invoked all six compiled view-model test methods directly. All six passed. The probe cannot verify XAML, native keyboard behavior or Windows accessibility. |

On the updated main, a second baseline run passed 101 Backtesting cases, including
the new upstream strategy study suite, 30 QuantScript and alignment cases, and 11 tests
of the browser panel. The 16 service hashes matched both baselines.

The original 30-session tied-loss fixture used 1.5 tail sessions at 95%. VaR and expected
shortfall were USD 50, proposed shortfall USD 25 and annual volatility 1,210.941497490621
before the trade. The input digest remained
`dc0ed812b9afdc8e0481fbd0141b80bee5de363d05677f2a41ffb315b81c86f6`.
The 60-session paired example retained its 25 original fields and input digest
`4c94c803cc88a21cc79853d389f4b1caeb4dfacad454cf46565e9e62f0a87f6e`.
This example uses confidence `0.90`. The same request with the browser's `0.9` yielded
`7f957bf20e93cc2046d9713a42227ec4e974e158be51f9199bdebac06ccd0184`.
The original digest includes decimal scale. We posted both forms to the ASP.NET test host
on the unmodified comparison baseline and the branch. Each retained its own digest and all
legacy fields. The 20-session HTTP test pins both original identifiers and compares the figures.
Both VaR and shortfall decreased from USD 3 to USD 1.50. Decimal close construction
and binary64 returns introduce noise below 10⁻⁹ USD in these daily moves.

A local Playwright check passed the full Portfolio screen’s request bodies to the existing
ASP.NET test host. The study used a synthetic USD book and temporary stored closes. The
browser matched all four managed desktop rows. Selling all ten units showed zero deviation
and unavailable shape. Removing the trade hid the proposal. The baseline response still
showed the original figures. A caller without ViewTrades received 403 and a request for a
different account received 409. Neither displayed figures. Other shell requests used local
fixtures. These checks cover the study only.

Additional numerical checks on the Release assembly included 24,000 identity or zero-addition
cases and 196,122 cases checking the powers. An earlier version of the kernel could reject valid laws when
the fourth power rounded to a subnormal. For equal masses at ±1.375 × 2⁻²⁶⁹, 1,024 independent
copies now give excess −2/1,024 and κ₄ rounded to −1,830 binary64 quanta. The C# regression
also checks every intermediate doubling.

A separate Python decimal calculation enumerated 6,144 weighted Cartesian products and
affine changes (seeds 35252971 and 817219, precision 330). Across 147,456 metric checks,
135,250 normal or exact-zero results met 3 × 10⁻¹² scaled by the relevant absolute moment,
3,053 subnormals were within four binary64 steps, and 9,153 results below range were
unavailable. Another 2,048 weighted laws with three to sixteen atoms (seed 923224031,
precision 540) met the same bound on 24,398 normal or exact-zero checks. The remaining
26 subnormals met the four-step bound and 152 overflow or underflow cases were unavailable.
These were offline stress checks. The automated C# cases include the smallest counterexamples
and a separate rational calculation of a weighted fourth cumulant.

A separate agent reviewed estimator direction, underflow, incomplete evidence, paired
alignment, provenance, as-of dates, dependence and calibration. Defects fixed and retested
included rare-mass centering, sign cancellation, Pearson overflow, underflow reported as
zero, credit support, interval range and display of signed zero. The agent reproduced rare-event
identities and invalid-tuple rejection on the rebuilt F# assembly. A final review checked
284 cases covering subnormals, repeated convolution and scaled laws. This was an AI review.
Independent human review and the owner's merge decision remain open.

The recommended PostgreSQL rehearsal ran against a new disposable PostgreSQL 17 container
on loopback. The first startup check raced initialization and succeeded on retry. The suggested
filter passed the two recurring-journal cases but produced an empty result in the separate tax-lot
process, which failed receipt validation. Selecting both `RecurringJournalCalculationPostgresTests`
and `AtomicTaxLotJournalStoreTests` produced two fresh receipts with 2 and 202 passes, no skips.
The validator passed and the container and its anonymous volume were removed. This checks
related invariants only. There is no new store or change to the schema.

### Limits of local evidence

The initial `check:design-system:browser` comparison failed on **both** trees after the same 27
cases, before expanded cases. Both received two HTTP 501 responses for the fixture
`/api/workstation/runs/history?limit=500`. Only the original run also received two search
fixture errors. Three accessibility scans on each tree reported zero violations before
the failure. The default launcher attempted to start two dev servers in one directory,
which Vite locked. Both comparisons used the supported `--backend-url` with a second
isolated copy of the matching dashboard and design assets. The refreshed comparison
baseline reproduced those same four HTTP 501 responses after 27 cases. All runs used
local synthetic fixtures.
