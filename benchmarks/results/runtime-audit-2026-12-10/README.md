# Archive audit verification evidence — 2026-12-10

The [review and implementation contract](../../../docs/engineering/runtime-audit-performance-review-2026-12-10.md)
explains these measurements. The baseline is commit `c9cad46c210f6d324387c26e2ce2b04bb81ffbb9`.

- `before-*.json`: unchanged baseline sources rebuilt through the committed source-linked runner.
- `after-*.json`: optimized sources through the same runner, fixture, package versions and measurement loop.
- `summary.json`: medians, minima/maxima, total GC counts and derived valid-chain throughput.
- `environment.json`: runtime/environment limits, source hashes and run order.
- `exploratory/`: the earlier observations retained without cherry-picking. `baseline-*` used default tiering; `before-*` and `after-*` used disabled tiering and the original scratch harness, which also referenced BenchmarkDotNet. The final comparison uses the common committed runner for both implementations.
- `test-results.json`: actual results of 159 source-linked xUnit cases. This includes existing catalog snapshot and atomic-file tests; it is not a normal solution build or Windows/WPF run.
- `source-linked-tests.csproj.txt`: the exact focused source inventory and package versions for the test reproduction below. It is stored as text to avoid registering an alternative product/test project in the solution graph.
- `generation-snapshot-baseline.json`, `generation-snapshot-optimized.json`, and `generation-snapshot-summary.json`: separate real Python snapshot measurements. The final optimized source is the exact generator adopted from PR #4153 at `4ef77e7f987b9af40a36d2cc721a07b89bd9ba0e`; previous implementation samples remain in `exploratory/`. They preserve fresh-read counts and verify all four retained maps; traced bytes are not RSS. These developer-workload effects are never added to audit-verification effects.
- `baseline-documentation-drift.json`: provenance check for the 27 unrelated documentation-fingerprint findings already present against the reviewed baseline. `integrated-documentation-drift.json` checks the remaining 26 against incorporated main `56225036574dff2cc9522ec7ccd7361342f56f70`.
- `generation-validation.json`: actual completion of the first normal optimized regeneration, including convergence, zero protection violations, optional Docker/UML failure and resource observations. The final publication run is repeated after reporting edits; this is not an end-to-end timing comparison.

## Reproduce supporting generation snapshot measurements

From the proposed branch, use the unchanged baseline module and the current module:

```bash
git show c9cad46c210f6d324387c26e2ce2b04bb81ffbb9:build/scripts/run-maintained-generation.py \
  > /tmp/run-maintained-generation-baseline.py
python3 benchmarks/run-generation-snapshot-probe.py \
  --generation-module /tmp/run-maintained-generation-baseline.py --output /tmp/snapshot-before.json
python3 benchmarks/run-generation-snapshot-probe.py --output /tmp/snapshot-after.json
```

The probe creates its own temporary Git fixture and runs no generation producer. It uses 96 files
of 512 KiB, four simultaneously retained snapshots and five serial repetitions. It records the
real read count/bytes and full postmeasurement content verification. Setup and verification are
excluded from timing. Unchanged warm files demonstrate snapshot-retention savings; changed
payloads still require distinct copies. There is no reliable elapsed-time claim from this run.

## Reproduce performance

Use two checkouts: the baseline revision above and the proposed branch. From the proposed branch:

```bash
taskset -c 2 python3 benchmarks/run-audit-verification-probe.py \
  --source-root /path/to/baseline --dotnet /path/to/dotnet \
  --entries 100000 --repetitions 15 --output /tmp/audit-before-valid.json
taskset -c 2 python3 benchmarks/run-audit-verification-probe.py \
  --dotnet /path/to/dotnet --entries 100000 --repetitions 15 \
  --output /tmp/audit-after-valid.json
```

Repeat both commands with `--corrupt-first-entry`, and repeat all cases with `--entries 1000`.
CPU 2 must be available to the process; choose another permitted CPU consistently when needed.
The runner creates an isolated temporary project and uses real production sources. It does not
alter either checkout. Keep the runtime, host, filesystem, affinity and environment identical.

For the normal BenchmarkDotNet project on a machine able to build the dependency graph:

```bash
dotnet run -c Release --project benchmarks/Meridian.Benchmarks \
  -- --filter '*AuditChainVerificationBenchmarks*'
```

That normal project command was blocked locally at the baseline compiler. Do not treat the
source-linked run as a successful normal project build. The BenchmarkDotNet fixture uses five
measured iterations; the raw probe above uses 15, with two warmups. Neither establishes production
p95/p99 latency. Memory peaks include fixture setup and warmup; full verification still hashes
every referenced source independently.

## Reproduce focused source-linked tests

From the proposed repository root, copy the project text outside the checkout and pass its root:

```bash
mkdir -p /tmp/meridian-audit-tests-reproduction
cp benchmarks/results/runtime-audit-2026-12-10/source-linked-tests.csproj.txt \
  /tmp/meridian-audit-tests-reproduction/AuditTests.csproj
dotnet test /tmp/meridian-audit-tests-reproduction/AuditTests.csproj -c Release \
  -p:MeridianRepoRoot="$PWD" -m:1 /nodeReuse:false -p:UseSharedCompilation=false
```

The local run used SDK 10.0.100, `DOTNET_PROCESSOR_COUNT=1` and
`DOTNET_GCHeapHardLimit=0x28000000` for compilation/test execution; this heap setting was **not**
used by the final performance probes. The inventory links the real serializer, catalog, hash,
logging and atomic-writer implementations; it contains no substituted production services.
The remaining Windows and normal-project checks are listed in the review.
