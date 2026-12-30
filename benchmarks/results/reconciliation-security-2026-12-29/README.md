# Reconciliation security preparation: controlled measurement receipt

Reviewed baseline: `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0` (`origin/main` at review start). Final candidate label: `adapted-request-local-selection` (uncommitted source frozen before the measured build).

## Evidence files

- [comparison.json](comparison.json): canonical aggregate, all 15 cases, assembly identities, source hashes, latency distributions, allocation, CPU, GC and process peaks.
- [paired-raw.jsonl.gz](paired-raw.jsonl.gz): 60 exact process JSON documents plus 60 exact process command records. Each JSONL envelope has `kind` and `jsonText`; process envelopes also have original filename and original-byte SHA-256. Decode `jsonText` as JSON for analysis, or write it verbatim to recover the original document. Compression was verified by byte-for-byte extraction against all 60 originals.
- [contract.md](contract.md): pre-implementation contract.
- [review.md](review.md): independent review and related validation record.

Compressed evidence SHA-256: `5dc082b2c1d9883422625e23be8f357794eb5e7f80ab2dbb6ebe5a4ae9747336`. Raw originals and stderr logs remain outside the repository under `/tmp/reconciliation-measurement/final-comparison`; the initial exploratory run and rejected unconditional-index experiment were retained separately and were not pooled into final results.

## Measured boundary and fixtures

The measured stage invokes actual `ReconciliationRunService.BuildSecurityCoverageIssuesAsync`, followed by actual `BuildSecurityClassifications`, in the production order. Private entry points are bound once with reflection-created delegates before measurement. The full production class is linked into the diagnostic executable; the selection algorithm is not reimplemented. The stage includes fresh per-call selection structures, every validation call, coverage construction and classification construction. Fixture construction, reflection, proof serialization, warmups and forced full GC are outside the timer.

Matched fixtures use 10, 100, 1,000, 5,000 and 10,000 display positions, the same number of retained portfolio positions, trial-balance lines and native ledger accounting positions. Each row has deterministic identity, symbol and account; alternating symbol/account casing exercises case-insensitive equality. Native quantities, costs and monetary bases use the existing decimal contracts; the display quantity retains its existing integer field. Every matched invocation must produce zero coverage issues, N classifications, 2N native-identity validation calls and zero symbol-fallback calls.

Skew fixtures use 1, 5 and 100 displayed positions against 10,000 retained accounting rows, with matches early, late or absent. They have no ledger. All 10,000 retained identity validations still run, while the expected classification population is P or zero. The ledger-one fixture has one trial line matching the last of 10,000 native rows and no portfolio.

Each process validates the complete serialized coverage/classification output and ordered validation **identity/symbol** sequence before and after the timed samples. Each timed sample checks independently stated issue/classification and native/symbol-call counts. Full-output serialization and call capture are excluded from timed samples. An additional edge fixture runs in every process and checks original whitespace matching, case, null versus empty accounts, absent/ambiguous retained IDs, unit-only and multiplier-only native eligibility, legacy symbol fallback and foreign-account isolation. Its complete output digest is `c445467735767e25b8661248e0a080c98690fca95e7cd95906a5d78b7bbc4e56`. The proof does not encode every gate argument: unchanged workflow/actor/options remain covered by source review and the financial regression tests.

## Environment and protocol

- .NET SDK 10.0.100; runtime `.NET 10.0.0`; Release build, x64.
- `Debian GNU/Linux 13 (trixie)`; kernel `6.18.64`; CPU `AMD EPYC 9V74 80-Core Processor`. Shared execution host with nine exposed logical CPUs; each probe is pinned to CPU 0, sees one processor, and disables tiered compilation. No other team compiler, test, PostgreSQL-start or benchmark workload ran during the timing window.
- Runtime-reported available memory: 10,451,402,752 bytes (about 9.73 GiB); workstation GC (`serverGc=false`), Interactive latency mode.
- Two fresh processes per version per case, with baseline/candidate order reversed in the second round. Each process uses three warmups and 16 timed samples: 32 samples per version/case, 60 measured processes and **960 timed preparations** total.
- Warm managed/JIT state. Request-local structures are rebuilt each invocation. Full GC is forced before each timed sample, outside timing. Allocation uses `GC.GetTotalAllocatedBytes(precise: true)`; CPU uses process CPU time. Reported GC counts exclude the forced collections.
- No outliers were removed. The 32 samples are nested within only two independent processes; the p95 is descriptive and is not a production percentile estimate or SLA.

## Results: matched populations

| Shape / displayed or trial rows | Baseline median ms | Candidate median ms | Median reduction % | Baseline descriptive p95 ms | Candidate descriptive p95 ms | Baseline allocated bytes | Candidate allocated bytes |
|---|---:|---:|---:|---:|---:|---:|---:|
| 10 | 0.0301 | 0.0244 | 18.80 | 0.0764 | 0.0650 | 10,776 | 6,808 |
| 100 | 0.1977 | 0.0888 | 55.08 | 1.4924 | 0.1693 | 98,096 | 58,792 |
| 1000 | 26.9278 | 0.8352 | 96.90 | 29.5221 | 1.0894 | 971,320 | 579,136 |
| 5000 | 417.8428 | 3.3660 | 99.19 | 615.9889 | 4.2779 | 4,792,528 | 2,635,712 |
| 10000 | 2443.4614 | 16.0832 | 99.34 | 3362.2535 | 26.1275 | 9,623,112 | 5,438,200 |

At 10,000 rows, the median duration decreased by 2427.3782 ms (99.34%). Allocation decreased by 4,184,912 bytes (43.49%). The combined preparation stage changed from 0.409 to 62.177 preparations per second using the inverse median; this is not event or end-to-end reconciliation throughput. Median process CPU time was 2432.3425 versus 16.0975 ms. Across 32 samples, measured Gen0 collections were 66 versus zero; neither version recorded Gen1 or Gen2 collections inside these samples.

Variability was material. The 10,000-row baseline ranged from 1919.3277 to 16406.8058 ms, with mean 2959.5820 ms and sample standard deviation 2487.5430 ms. The candidate ranged from 6.9963 to 74.0436 ms, with mean 17.2658 ms and standard deviation 11.9595 ms. Its two process medians were 20.9584 and 9.9086 ms. Retain these qualifications when quoting aggregate reductions.

Process-lifetime peak working set at 10,000 rows was [109182976, 110850048] bytes for baseline and [112193536, 114143232] bytes for candidate. The candidate peaks were about 2.87 and 3.14 MiB higher in the paired rounds. Peaks include fixture preparation and complete proof serialization as well as temporary selection structures; this experiment establishes no peak-memory reduction. Stored evidence and database query counts are unchanged by this in-memory stage. The validation gate in the benchmark is deterministic and performs no I/O; database-latency improvements are not claimed.

## Results: sparse and consolidated populations

All accounting populations in this table are 10,000 rows. Negative median reduction means a measured increase.

| Shape / displayed or trial rows | Baseline median ms | Candidate median ms | Median reduction % | Baseline descriptive p95 ms | Candidate descriptive p95 ms | Baseline allocated bytes | Candidate allocated bytes |
|---|---:|---:|---:|---:|---:|---:|---:|
| portfolio-early / 1 | 0.6318 | 0.7070 | -11.92 | 2.4656 | 0.8560 | 201,424 | 201,448 |
| portfolio-early / 5 | 0.6264 | 0.6857 | -9.47 | 0.8238 | 1.1157 | 202,760 | 202,848 |
| portfolio-early / 100 | 0.7677 | 0.8691 | -13.21 | 1.3067 | 1.4918 | 238,328 | 235,712 |
| portfolio-late / 1 | 1.0024 | 1.1043 | -10.17 | 1.3481 | 1.4756 | 201,424 | 201,448 |
| portfolio-late / 5 | 1.8992 | 1.0206 | 46.26 | 3.2964 | 1.6732 | 202,760 | 202,848 |
| portfolio-late / 100 | 15.4116 | 1.1204 | 92.73 | 28.0208 | 2.4099 | 238,328 | 235,712 |
| portfolio-missing / 1 | 1.1471 | 1.0800 | 5.85 | 2.1525 | 5.8209 | 201,192 | 201,216 |
| portfolio-missing / 5 | 1.5631 | 1.1002 | 29.61 | 7.2579 | 1.6749 | 201,896 | 201,984 |
| portfolio-missing / 100 | 12.9965 | 1.5315 | 88.22 | 17.7617 | 1.6866 | 218,616 | 216,000 |
| ledger-one / 1 | 0.1058 | 0.0919 | 13.18 | 0.2540 | 0.1751 | 1,472 | 1,480 |

The first unconditional-index candidate was rejected after the skew measurements: early P=1 rose from 0.6439 to 1.9627 ms, allocating 201,424 versus 1,547,448 bytes; ledger-one rose from 0.0993 to 1.4701 ms, allocating 1,472 versus 1,749,776 bytes. The final implementation keeps a direct scan for one displayed row, searches only requested symbols for sparse displays and stops once all are found, and keeps the original scan for a single ledger trial line.

The final early P=1/5/100 cases and late P=1 case still show median increases of approximately 0.059–0.102 ms (9–13% in these runs). They are reported as observed small costs, not as proven neutrality. Sparse P=1 adds 24 allocated bytes, P=5 adds 88 bytes, and P=100 removes 2,616 bytes. The multi-MiB sparse allocation regression is removed. Large matched and late/missing multi-position workloads show the consequential benefit. These combined-stage improvements must not be added to one another as independent savings.

## Source and dependency provenance

- Exact baseline production source Git blob: `b848f0e646b167940989ea5a269c560da554afe3`.
- Baseline production source SHA-256: `e9f354c9143f99bbdbc4a18cc3193bfe3adefe0881c1ee4bd3de9a6e9729d95c`.
- Final candidate production source SHA-256: `aa3ac2d3e3e9dd9dc777623383b972a34861c49f36397c038977ccc9a896e1cf`.
- Baseline diagnostic executable SHA-256: `49aab50944073e7fe90beae676caa733fa4f21a5ac291f3a77d02798b0ef458f`, MVID `dbec57e9-3873-4160-93d1-8156917e5965`.
- Candidate diagnostic executable SHA-256: `afee1574e980d065005b2a4aecd0765dcff71bd3c367a239daa2151e674e570a`, MVID `58ffe466-d6ee-4535-af25-a44f5425c402`.
- Shared `Meridian.Strategies.dll`: SHA-256 `49ff5f6904c5111677ea633fa3f98350f1e32a3dffd0126db38ac0bcc632e3a9`, MVID `aef61c3d-5509-4767-b0b6-b38f3e3c3715`, informational version `1.0.0+dc3bcf081fa5e4ccd1455e28369d30b2deb9e597`.
- Shared `Meridian.Contracts.dll`: SHA-256 `a76c038f201287adbd65c8900db46a9b2b271369d457470380802cde7d0d5ef1`, MVID `85d9c55c-5c1a-4548-a630-d7fac2844986`, same informational version.

Both diagnostic builds link the entire exact production service source, use the same frozen benchmark scaffold and identical reused dependency DLLs, and suppress the expected duplicate-source-type warning CS0436 so the linked service definition wins. Dependencies were reused from a prior successful `dc3bcf081fa5e4ccd1455e28369d30b2deb9e597` build after the full current checkout build encountered exit 137 during memory pressure. This is a controlled linked-source experiment, **not** proof of a successful full current Strategies or benchmark-project build. Each raw record labels `sourceCompilationMode=linked-production-source` and records actual loaded assembly identities. Source digest labels supplied to the comparison tool identify the frozen compile inputs; they are not inferred from a Git branch name.

Frozen harness projects, scaffold hashes and source snapshots remain under `/tmp/reconciliation-measurement`. Identical immutable dependency copies were verified by content and hardlinked only to reduce scratch storage; all frozen executable families and raw evidence were retained.

## Exact executed build and comparison commands

The following two diagnostic builds both passed with zero emitted warnings and zero errors (6.17 s and 5.58 s respectively):

```bash
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=0x20000000 /workspace/scratch/230a3e501dfc/dotnet/dotnet build /tmp/reconciliation-measurement/integrated-final-baseline/Probe.csproj -c Release -m:1 --nologo
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=0x20000000 /workspace/scratch/230a3e501dfc/dotnet/dotnet build /tmp/reconciliation-measurement/integrated-adapted/Probe.csproj -c Release -m:1 --nologo
```

```bash
python /tmp/reconciliation-measurement/final-scaffold/run-reconciliation-security-comparison.py \
  --dotnet /workspace/scratch/230a3e501dfc/dotnet/dotnet \
  --baseline /tmp/reconciliation-measurement/integrated-final-baseline/bin/Release/net10.0/Meridian.Tests.dll \
  --candidate /tmp/reconciliation-measurement/integrated-adapted/bin/Release/net10.0/Meridian.Tests.dll \
  --baseline-source /tmp/reconciliation-measurement/ReconciliationRunService.baseline.cs \
  --candidate-source /tmp/reconciliation-measurement/integrated-adapted/ReconciliationRunService.candidate.cs \
  --baseline-revision a04e8af485b9bf5ba516ffc4788efbaed6b43eb0 \
  --candidate-revision adapted-request-local-selection \
  --cases all --rounds 2 --samples 16 --warmups 3 \
  --output /tmp/reconciliation-measurement/final-comparison
```

The runner supplies `taskset -c 0`, `DOTNET_PROCESSOR_COUNT=1`, `DOTNET_TieredCompilation=0` and the exact per-process arguments retained in the compressed command records. The frozen runner is byte-identical to the committed script at measurement time.

The regular repository entry point, once its normal dependencies can be built, is:

```bash
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- \
  --reconciliation-security --positions 10000 --samples 31 --warmups 3 \
  --output /fresh/path/reconciliation-security.json
```

Use distinct output paths: the probe and comparison driver refuse to overwrite evidence. The final guard smoke checks passed: four invalid custom case descriptions rejected, matched defaults reported actual equal populations, an explicit mismatched population rejected before output creation, and an existing output file refused without byte changes. The BenchmarkDotNet matched and skew classes compiled in the diagnostic build; full BenchmarkDotNet jobs were not executed in this constrained environment.

## Limits

This stage excludes source reads, ledger calculations, PostgreSQL, persistence, transport, UI work, the rest of `RunAsync`, cancellation latency and concurrent background interference. No production database, live account or trading environment was used. Financial equivalence and recovery assertions from the focused test suite are recorded separately. These development-host results support a workload-specific selection optimization and reusable regression coverage; they do not establish universal production latency, startup, WPF responsiveness or complete reconciliation throughput.

## Subsequent actual-project compilation

After measurement and temporary-output cleanup, the actual `Meridian.Strategies.csproj` Release
build succeeded in 2:11.29 with zero errors and seven warnings in unchanged files. The final
retry used one processor, a 768 MiB GC heap cap, workstation GC, serial/no-shared compilation,
and disabled analyzers/XML documentation generation. This later build is additional compile
evidence; it does not change the recorded reused-dependency measurement methodology or replace
normal test-project and hosted-gate validation. The lead report retains the exact command.
