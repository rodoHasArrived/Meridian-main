# Retained-fill attribution experiment — 2026-12-29

Review date: **2026-12-29, America/Phoenix**. Baseline: `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`.

The selected production change replaces repeated symbol/side and symbol-summary scans with invocation-local exact-size groups and accumulators. Existing parity and promotion consumers use the same API. The [implementation report](../../../docs/engineering/runtime-fill-attribution-2026-12-29.md) contains the preregistered contract, independent financial examples, result tables, rejected prototype, controls, limitations and rollback criteria. The [broader assessment](../../../docs/engineering/runtime-fill-attribution-opportunities-2026-12-29.md) covers all A–U passes and 22 opportunities.

## Primary result

At 1,000 symbols (40,000 expected and 48,000 observed fill rows), the median of three process medians changed from **6,000.2926 to 113.6633 ms** for mixed fills, and from **5,968.3467 to 107.2586 ms** for identical economics. All six scenarios passed the preregistered latency/allocation criteria. All **1,116 measured complete financial outputs** matched across revisions and passed independent oracles.

These are warm comparison measurements on a shared constrained Linux development host. Both variants used .NET 10.0.0, Release configuration, a .NET processor count of four and a 512 MiB managed-heap ceiling. The host affinity permitted nine logical CPUs; no dedicated four-core quota is claimed. The experiment establishes no whole-application, PostgreSQL, SSD, browser or WPF latency result.

## Periodic-sampler control

The 10 ms periodic resource sampler allocates more during slower trials, so process-wide allocation cannot be attributed entirely to the production method. A later four-process ABBA control disabled that sampler, retained per-call counters and used one identical updated probe binary against the original production assemblies and shared runtime configuration. Every production/configuration hash was checked against the primary manifest.

The two control pairs measured baseline/candidate median ratios of **44.50×** and **92.28×**, with exact complete-result equality across all 44 measured calls. Allocation increased **1.65–1.68%** in those controls, remaining within the 5% budget. The primary mixed experiment observed a 1.77% allocation reduction; a consistently lower allocation count is therefore not established. The control supports persistence of the large improvement without periodic sampling; it does not estimate exact sampler overhead or a universal speedup. It has 11 samples per process and no p95 claim.

## Retained files

| File | Contents |
| --- | --- |
| [primary.manifest.json](primary.manifest.json) | Baseline/source labels, binary identities, shared runtime settings and environment controls |
| [primary.command.json](primary.command.json) | Actual primary runner command and machine-specific paths |
| [primary.summary.json](primary.summary.json) | Six scenario summaries, process medians/p95/MAD, allocation/CPU/GC/memory and acceptance results |
| [primary.receipts.jsonl](primary.receipts.jsonl) | All 36 process commands and original receipts, including every sample and complete financial result |
| [shared.runtimeconfig.json](shared.runtimeconfig.json) | Runtime configuration used for both revisions |
| [environment.json](environment.json) | Host and SDK observations, memory snapshot and CPU affinity |
| [sampler-control.manifest.json](sampler-control.manifest.json) | Original production/configuration hash guards and identical control-probe identity |
| [sampler-control.summary.json](sampler-control.summary.json) | Four process medians and two paired ratios |
| [sampler-control.receipts.jsonl](sampler-control.receipts.jsonl) | Every control command, sample and complete result |
| [validation.md](validation.md) | Exact compiler/test commands, passes, failures, test scope and unexecuted checks |
| [validation/financial-tests.json](validation/financial-tests.json) | All 27 financial case outcomes for baseline, candidate, final formatted candidate and integrated candidate, with original TRX digests |
| [validation/builds.json](validation/builds.json) | Selected actual compiler/build output and original log digests |
| [validation/architecture-baseline-comparison.json](validation/architecture-baseline-comparison.json) | Failed scan findings traced to unchanged baseline files |

JSONL files contain one `{command, receipt}` object per process. Read one line at a time; these are raw retained observations, not fitted estimates. The original primary probe always enabled resource sampling and predates the explicit `resourceSamplingEnabled` field. The final probe adds the optional `--no-resource-sampling` control without changing the financial fixture or production method. Original probe source and all raw logs/TRX are retained in the accompanying evidence archive.

## Reproduction

Build the focused probe against separate baseline and candidate checkouts using the same benchmark source and Release configuration:

```sh
dotnet build benchmarks/Meridian.FillAttribution.Probe/Meridian.FillAttribution.Probe.csproj -c Release
```

Copy only the added benchmark/probe sources to the baseline checkout; keep its original production source. Preserve separate baseline and candidate output directories. Run `benchmarks/run-fill-attribution-pairs.py --help`, supplying those two probe DLLs, this shared runtime configuration, source labels and a new output directory. Set `DOTNET_PROCESSOR_COUNT=4`, `LANG=C.UTF-8` and `LC_ALL=C.UTF-8` to match this experiment. The primary command receipt records all executed arguments; adapt the machine-specific paths rather than reusing an unrelated build.

For the small sensitivity control, use the same probe binary in both output directories and retain each revision's original production DLL. Execute the four commands in `sampler-control.receipts.jsonl` in their numbered ABBA order, adapting only paths. They use `--symbols 1000 --case mixed --warmups 5 --repetitions 11 --no-resource-sampling`. Verify the production DLL/configuration hashes, complete financial outputs and environment before comparing results.

The BenchmarkDotNet class is available in both the full suite and focused probe; it was compiled but the recorded acceptance experiment uses the fixed-iteration probe, not a BenchmarkDotNet run. Timing gates are opt-in experimental criteria. Ordinary CI uses deterministic financial assertions.

## Review and rollback

The baseline and candidate passed the same 27 focused financial cases. A later isolated analyzer-enabled compilation and an incremental Strategies build against retained dependencies passed. Earlier normal transitive builds failed, and the baseline-wide static architecture scan still flags existing files; see the validation ledger. Hosted checks and owner review remain separate.

PR #4800 overlaps the pairing helper and requires combined integration validation. Revert the production grouping/summary change on any financial, ordering, detail-text, scope or concurrency discrepancy, or a failed preregistered budget. Rollback requires no migration or persistent-cache reset. Document ingestion and live financial operations are outside this batch.

## Integrated branch

The branch was subsequently rebased onto `9b13a1c6d7d45b96d8508b7ada872642e0d01472`. [Integration provenance](integration-provenance.json) records unchanged target/consumer source paths, preservation of #5071's separate reconciliation work, passing affected-project/probe/harness builds, 27 passing financial cases and complete wide-result equality. The integrated production build used normal analyzers and reported six existing warnings with no errors. The primary and sampler-control timing populations remain the original a04e8af experiment; no post-rebase paired performance result is claimed.
