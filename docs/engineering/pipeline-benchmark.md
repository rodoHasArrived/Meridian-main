# Bounded pipeline budget benchmark (PRD-112)

The [Pipeline Budget Benchmark](../../.github/workflows/pipeline-benchmark.yml) lane
measures all eight portable stages in the existing
[`PerformanceBudgetRegistry`](../../benchmarks/Meridian.Benchmarks/Budget/PerformanceBudgetRegistry.cs).
It runs for relevant pull requests and main pushes, or by manual dispatch. Workflow
changes are designated for **human governance review**. This adds evidence without
changing the canonical `quality-gate` or repository protection rules.

## Reproduce the run

Use Linux x86_64 with .NET SDK 10.0.100, runtime 10.0.0 and Python 3.11 or newer:

```bash
python3 build/scripts/ci/benchmark-pipeline.py --local
```

The [recorded profile](../../build/config/testing/pipeline-benchmark-profile.json)
fixes the Release build, runtime, GC/tiering settings, one launch, three warmups,
eight measured iterations and a 250 ms target per iteration. Restore and the initial
build are capped at ten minutes each; BenchmarkDotNet's generated build is capped
at ten minutes within the twenty-minute benchmark execution cap. The hosted job
is capped at forty-five minutes, which covers every command at its limit plus setup.
Timeouts terminate the benchmark process group and are reported as
`Benchmark build timed out after 600 s (profile limit buildTimeoutSeconds)`;
`Benchmark build failed` means that the compiler or MSBuild returned an error.
There is no parameter matrix or user-supplied benchmark filter.
The lane runs with Server GC (`DOTNET_gcServer=1`), as the host does. A contract test compares the
setting with `src/Meridian/runtimeconfig.template.json`.
The harness starts BenchmarkDotNet in the benchmark project directory, whose
small solution file bounds project discovery and keeps it out of the dashboard's
`node_modules` tree.

The hosted runner label is `ubuntu-24.04`; SDK setup uses an isolated install
directory so the repository's normal SDK roll-forward cannot select a preinstalled
newer SDK. Each run records the actual CPU model,
CPU count/affinity, memory and cgroup limits, kernel/OS, runner image, `dotnet --info`
and installed runtime list; full BenchmarkDotNet reports also retain the measured
process runtime/host information. Local evidence is marked local, and dirty trees
are marked explicitly. Hosted evidence requires a clean checkout matching
`GITHUB_SHA` (the tested merge commit on a pull request).

Hosted CPUs and contention can vary: compare equivalent recorded profiles before
claiming a regression or improvement. A violation still fails the lane. Never
relax the existing thresholds to accommodate a noisy runner. Establishing a
dedicated long-term reference host remains a separate infrastructure decision.

### What the lane builds

The profile's `buildProperties` set `MeridianPipelineBudgetOnly=true` for restore, the
initial build and BenchmarkDotNet's generated build. The
[benchmark project](../../benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj) then
compiles only `PipelineBudgetBenchmarks`, `Program.cs` and the budget registry, and
references `Meridian.Application`, `Core`, `Domain` and `Storage`: 26 projects in the
graph instead of 43. The measured code and its dependencies are the same. Without the
property, the project builds every benchmark; `verify-dotnet` compiles that full version
through `Meridian.WebWorkstation.slnf`, so a pull request that breaks another benchmark
still fails CI. If a pipeline stage needs another
project, move that reference out of the conditional group.

### Changing the profile

`run.json` records the profile's `id` and the SHA-256 of the file (`profileSha256`).
Any edit changes the hash. Give the profile a new `id` suffix as well when the edit
changes what is built, run or measured, or a limit, so that runs with one `id` stay
comparable. Never edit a retained evidence packet to match.

| Profile | Change |
| --- | --- |
| `prd112-linux-x64-net10-v1` | Built the complete benchmark project. |
| `prd112-linux-x64-net10-v2` | Builds only the pipeline budget graph. Measurement settings, limits and budgets are unchanged from v1. |
| `prd112-linux-x64-net10-v3` | Runs with Server GC, as the host does; v1 and v2 used workstation GC. What is built, limits and budgets are unchanged from v2. |

## Measurement boundary

[`PipelineBudgetBenchmarks`](../../benchmarks/Meridian.Benchmarks/PipelineBudgetBenchmarks.cs)
uses fixed timestamps and fixtures matching the existing allocation tests:

| Stages | Measured work |
| --- | --- |
| `DedupKey_CacheHit`, `DedupKey_CacheMiss` | Seeded in-memory ledger lookup and fresh key computation with a warm prefix cache. Persistence is outside these stage budgets. |
| `WalChecksum_Small`, `WalChecksum_Medium_1KB`, `WalChecksum_Large_4KB` | Production WAL v2 checksum core for 64/900/4096-byte ASCII payloads, using the existing benchmark hook. This includes UTF-8 encoding, binary field framing, canonical lossless PackBits encoding and BLAKE3-256 hashing. Final hex-string materialization and disk I/O are excluded by the existing allocation contract. Both 4608-byte stack buffers cover these inputs. |
| `NewlineScan_Portable` | Portable `SearchValues` scan over a 256-byte buffer with fixed 128-byte lines. |
| `AlpacaParse_Trade_SourceGenerated`, `AlpacaParse_Quote_SourceGenerated` | Production source-generated parsing of fixed wire-message fixtures. |

Setup and cleanup are outside measured operations. Every method name matches its
budget exactly. The existing SIMD exclusion remains; no portable budget is waived.
Budgets are exported directly from the registry without copied or adjusted limits.
Mean nanoseconds and allocated bytes per operation are validated; the receipt also
reports `1e9 / mean_ns` as derived stage operations/second. This is not end-to-end
pipeline throughput. Sustained-load soak, backpressure, disk throughput, long-run
resource stability and Python skip inventory remain separate PRD-112 slices.

## WAL checksum format and compatibility

New segments use `MDCWAL02|2|<creation timestamp>` and lowercase, 64-character
BLAKE3-256 digests. Existing `MDCWAL01|1|<creation timestamp>` segments retain the
original SHA-256 checksum of `sequence|timestamp:O|recordType|payload` encoded as
UTF-8. Reads select the algorithm from the exact supported magic/version pair;
there is no digest guessing or fallback. Repair preserves each segment's original
header and valid digest strings. Unsupported or malformed recognized WAL formats
stop recovery even in Skip/Alert mode, and remain ineligible for truncation.
The distinct v2 magic also prevents older binaries' magic-only truncation check
from deleting v2 segments. Drain retained v2 segments before downgrading to a
binary that understands only v1; such a binary cannot replay v2 records.

The canonical v2 hash input starts with four little-endian values: signed 64-bit
sequence, signed 64-bit `DateTime.ToBinary()`, signed 32-bit UTF-8 record-type length
and signed 32-bit UTF-8 payload length. The exact UTF-8 field bytes follow in that
order, using the existing replacement fallback. Length framing protects field
boundaries independently of delimiter characters.

All these bytes are encoded with canonical PackBits before hashing. Literal
blocks of 1..128 bytes use token `length - 1` followed by those bytes. Runs of at
least three equal bytes use token `257 - length` followed by the byte, split at
128 bytes; a two-byte remainder uses token 255 and a one-byte remainder is a
separate one-byte literal. Literal regions are also split at 128 bytes. Token 128
is never emitted. The earliest run is always selected, so scalar and accelerated
scans produce identical bytes. PackBits is lossless and the field frame is
unambiguous: distinct framed records cannot become identical hash inputs. The
cryptographic digest remains 256 bits; this is not a noncryptographic checksum.

Every checksum scans and hashes its complete input. No record or digest is cached.
The fixed, repeated-ASCII budget fixtures compress particularly well; a passing
stage result does not establish the same latency for incompressible payloads or
end-to-end storage. Component profiles also retain varied inputs and JSON records
to make this limit visible. General-purpose LZ4 was rejected for canonicalization
because its 32-bit and 64-bit encoders can produce different bytes for one input.

## Evidence and failure behavior

The [October 7 checksum investigation](../testing/evidence/wal-checksum-2026-10-07/report.md)
retains the baseline, profiles and complete passing run outside the temporary Actions
artifact retention window. [Run 37666873544](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37666873544)
passed all eight stages with the original profile and budgets: WAL means were
199.240/253.192/574.056 ns for 64/900/4096-byte payloads, with zero allocation.
The packet includes all 444 raw measurements and a standalone hash verifier.

Evidence lives under
`artifacts/pipeline-benchmark/<commit>/<run-id>-<attempt>/` and is retained for 30 days
in an artifact named with the commit, Actions run ID and attempt. Every invocation
uses a new directory; an existing hosted run directory is rejected.

- `profile.json` records the requested profile; `run.json` records hardware/runtime,
  commit, dirty state, exact commands, command exit codes, timings, conclusion and
  SHA-256 hashes of retained files.
- `bdn/perf-budgets.json` contains all unchanged registry budgets.
- `bdn/results/*-report-full.json` retains raw samples, statistics, allocations and
  BenchmarkDotNet host details; other BDN exports and logs remain alongside it.
- `budget-evidence.json` is the existing validator's per-stage result;
  `budget-validation.log` retains its output even when malformed or absent input
  prevents a JSON verdict. Restore, build and benchmark logs are also retained.

The harness always invokes `build/scripts/validate_budget.py --fail-on-violation`
with `--json-output`, including after failed setup/build/benchmark commands.
Any command failure, timeout, absent stage, invalid measurement, incomplete full
report, missing validator evidence or exceeded allocation/latency budget fails the
lane. Full-report completeness also requires exactly one row per selected stage,
so duplicate or unrelated results cannot satisfy missing coverage. Upload runs on
failure too; no measurements or validator verdict are fabricated.

## Retention rationale and storage measurement

This bounded lane produces routine regression diagnostics, not an adopted long-term
reference-host baseline or release/recovery certification package. PRD-112 does not
specify a benchmark retention minimum. Thirty days provides a conservative investigation
window for both passing and failing runs without applying the separate 90-day
[certification evidence contract](ci-cd-optimization.md) to every benchmark attempt.
The complete payload, commit/run/attempt identity, hashes and failure upload are unchanged.
Any run adopted as a baseline or certification dependency must be preserved separately,
with its full provenance, under an approved evidence policy before this artifact expires.
Human governance review remains required before workflow merge/activation; this policy
does not shorten existing artifact expiries or change certification/recovery retention.

The October 6 observation of
[run 37538763559](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37538763559)
measured artifact `11447312906` at **44,679 compressed bytes** (15 files, 348,059 bytes
uncompressed), bound to tested merge commit `afa03f69ca08cf50eae9bb9d2683d73ba93302e0`.
The generated benchmark build timed out and no benchmarks executed; the validator
rejected incomplete measurements. This measures failure evidence only, not the size of
a complete successful run. Its existing 90-day expiry is January 4, 2027.

The subsequent [run 37539737285](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37539737285)
retained [artifact 11447529498](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37539737285/artifacts/11447529498)
at **70,336 compressed bytes** (16 files, 496,627 bytes uncompressed), bound to tested
merge commit `3353e16c9634fb37f3288897c88e4373d8d0e62e` for branch head `002c4985`.
All eight portable stages completed on the recorded AMD EPYC 9V74 runner with four
logical CPUs, SDK 10.0.100 and runtime 10.0.0. The unchanged validator correctly failed
three WAL checksum latency budgets: small 673.58 ns against 400 ns, medium 1,315.62 ns
against 600 ns, and large 3,819.73 ns against 1,200 ns. All allocation budgets and the
other five stage budgets passed. This is a complete measurement archive with a failing
budget verdict, not a budget-passing baseline. The archive and every recorded file hash
were verified; its existing 90-day expiry is also January 4, 2027.

Following the [Actions storage audit](actions-storage-audit-2026-10-05.md), use compressed
artifact API `size_in_bytes` and observed upload frequency: steady retained bytes are
approximately `average bytes per upload × uploads per day × retention days`. Count
PR synchronizations, main pushes, manual dispatches and rerun attempts, including failures.
There is no schedule; this short observation window cannot establish a representative daily cadence.

| Illustrative uploads/day, each equal to the observed incomplete artifact | 90 days | 30 days | Reduction |
| --- | ---: | ---: | ---: |
| 1 | 3.835 MiB | 1.278 MiB | 2.557 MiB |
| 5 | 19.174 MiB | 6.391 MiB | 12.783 MiB |

These are failure-size scenarios, not a successful-run forecast or account billing estimate
(MiB = 2^20 bytes). At equal size and cadence, 90 to 30 days reduces steady retained
storage by 66.7%. Before activation, gather representative complete-run artifact sizes
and an observed cadence window; calculate complete and incomplete uploads separately if
their sizes differ. One complete archive does not establish a representative size or cadence.
GitHub accrues storage hourly, so shorter retention reduces future exposure and does not
reverse already accrued usage; see [GitHub Actions billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions).

Harness regression coverage uses a fake .NET executable and the **real validator**
to exercise the command boundary independently of machine speed:

```bash
python3 -m unittest discover -s tests/scripts -p test_benchmark_pipeline.py
python3 -m pip install pytest==8.4.2
python3 -m pytest build/scripts/tests/test_validate_budget.py -q
```

## Durable pipeline and restart checks

Build the full benchmark project in Release. These checks use synthetic events in a temporary directory.
Run the timing checks on an otherwise idle host.

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release
probe=benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll
dotnet "$probe" --durable-pipeline --output durable.json
dotnet "$probe" --durable-pipeline --stall-batch
dotnet "$probe" --durable-pipeline --crash-check
dotnet "$probe" --latency-mean
dotnet "$probe" --cold-bars
python3 benchmarks/run-backtest-pairs.py "$probe"
```

The existing pipeline workflow invokes the first check. In addition to the original limits, the probe
checks the median of three independent runs for each workload. JSONL at 10,000/s has an 18 ms p99
limit. JSONL with Parquet must sustain 15,000/s unpaced and meet a 15 ms p99 limit at 5,000/s.
Each latency starts at the scheduled send time and ends when the batch reaches the durable WAL.
The final drain counts toward throughput. The report includes p50, p99 and p99.9 in milliseconds.
The negative control injects a 20 ms stall at the WAL flush boundary and should exit with code 1
and a 10,000/s latency failure. Track false failures over 50 nightly runs before making this workflow
required. If more than one is spurious, keep the timing verdict advisory.

On Linux the crash check sends SIGKILL to 20 child processes after WAL admission, after flushing
JSONL, after publishing parts, and during a checkpoint. Each restart checks the full multiset of
sequence numbers in each format, including uncompacted parts. Any mismatch blocks rollout.
Keep the WAL directory including `parquet-generation` with the data root when restoring a snapshot.
A new WAL uses a distinct generation because its sequence numbers can start at one again.

The latency mean check compares the fast path to the full distribution over five million samples.
The chart check times the first query in another process and compares serialized bars with the full
scan. Files ending in `.minutes` can be removed safely when the service is stopped. The backtest
script passes runtime configuration files to fresh processes. It does not publish ReadyToRun binaries.
Use the [host startup probe](../../benchmarks/run-host-startup-probe.py) separately on Linux.
