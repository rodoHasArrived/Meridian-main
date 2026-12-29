# Curve, backfill and archive regression benchmarks

Ordinary test runs use small synthetic fixtures. Set `MERIDIAN_RUNTIME_BENCH=1` for the three named tests to increase the fixtures and print measurements via xUnit. Use the same .NET SDK, build configuration, fixture code and CPU allocation on both revisions. Finish builds before timing. Run each test separately to avoid measuring contention between test classes. Point `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` at a disposable local PostgreSQL instance with schema creation rights.

```bash
dotnet build tests/Meridian.Tests
dotnet build tests/Meridian.Storage.Tests
for test in SaturatedDispatch_Cancels RangeQuery_Rechecks VersionHeaders_Preserve
do
  project=tests/Meridian.Tests
  if [ "$test" = RangeQuery_Rechecks ]; then project=tests/Meridian.Storage.Tests; fi
  MERIDIAN_RUNTIME_BENCH=1 dotnet test "$project" --no-build \
    --filter "FullyQualifiedName~$test" --logger 'console;verbosity=detailed'
done
```

For a pre-change baseline apply only the backfill and archive test changes to that revision. The PostgreSQL test exercises both store methods on the same migrated database. All three trials discard three warmups. Sort the remaining 21 times in ascending order and take the 20th observation for nearest-rank p95. Reject any change with failed parity or higher p95. Avoid machine-specific timing assertions in ordinary CI.

* **History** publishes 200 versions with 3,650 points each. It alternates the original full read (`history-True`) with ordered headers and two sequential version reads (`history-False`). Bytes use the fixed-income HTTP decimal converter outside the timed region. The timer covers storage and deserialization, excluding HTTP transport and browser rendering.
* **Dispatch** starts a 50,000-symbol run with eight blocked provider calls. Output gives cancellation-to-completion milliseconds followed by incremental live managed bytes after collection at saturation. This excludes completed acquisition throughput and does not estimate lifetime peak memory.
* **Archive** reads a one-day interval in 1,826 daily files of 32 events each. `archive-first` uses a fresh store and `archive` reuses the store. Neither flushes OS caches. The rejected content-verified range prototype avoided decoding on repeat queries but read all bytes and regressed first-query p95. The regression checks also replace bytes while preserving length and mtime, then append a late gzip member.

For the editor, run the following from `src/Meridian.Ui/dashboard` after installing dashboard dependencies and generating contracts. Set `CHROMIUM_PATH` if using system Chromium. Optionally set `CURVE_BASELINE` to the absolute path of the earlier workbench TSX to benchmark that implementation with the same bundler and dependencies.

```bash
node scripts/benchmark-curve-editor.mjs
```

The production React bundle mounts the workbench with intercepted synthetic HTTP responses and seeds 500 draft rows during curve selection. It checks focus and exact input text after each keystroke, drops 10 warmups and reports 60 input-to-animation-frame durations and their nearest-rank p95. This does not measure completed paint.

## December 15, 2026 measurements

Baseline a1a17734d1, Linux, .NET 10.0.100 SDK, Debug assemblies, PostgreSQL 19 on a local socket and headless Chromium. The backfill and archive comparisons used the same focused test source compiled against the baseline and candidate assemblies. Editor and .NET comparisons ran in separate processes by revision, except for the alternating PostgreSQL trial. These results apply to the synthetic workloads above.

| Operation | Baseline p95, ms | Candidate p95, ms | Decision |
|---|---:|---:|---|
| 2. Full history versus headers and two versions | 957.64 | 37.21 | Keep |
| 3. Cancellation at saturation | 391.29 | 0.37 | Keep |
| 5. First query on a fresh store | 256.99 | 292.41 | Remove |
| 5. Repeat query | 303.64 | 76.14 | Remove with first-query regression |
| 15. Editing row 250 of 500 | 37.80 | 17.80 | Keep |

History responses totaled 48,255,066 versus 536,814 serialized bytes. The additional live heap at saturation had medians of 51,616,856 versus 826,536 bytes. The discarded archive candidate stored up to 4,096 time ranges keyed by SHA-256 and codec suffix for clean files up to 1 MiB. It still had to read each file. The benchmark and correctness tests remain for future approaches.
