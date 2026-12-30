# Retained market-data quality scoring probe

This manual synthetic probe measures the production `DataQualityService.ScoreAsync` operation.
Its project references `Meridian.Storage` directly and links the existing `ResourceProbe.cs` sampler
from `Meridian.Benchmarks`; it does not build the benchmark host/UI graph or add a package. The same
probe source runs against separately preserved baseline and candidate production assemblies.

## Build and run

Use the repository's pinned .NET SDK and Release configuration. Preserve the complete baseline
output directory before applying the production change, then preserve candidate output separately.
Keep the checkout's Git HEAD, SDK and build properties fixed while creating the controlled pair;
changing unrelated build metadata can alter otherwise unchanged assembly identities. Run the
preserved outputs sequentially after competing builds have finished.

```sh
dotnet build benchmarks/Meridian.DataQuality.Probe/Meridian.DataQuality.Probe.csproj -c Release
DOTNET_PROCESSOR_COUNT=2 DOTNET_gcServer=1 DOTNET_TieredCompilation=0 \
DOTNET_GCHeapHardLimit=0x20000000 \
dotnet benchmarks/Meridian.DataQuality.Probe/bin/Release/net10.0/Meridian.DataQuality.Probe.dll \
  --rows 500000 --pattern clean --samples 7 --warmups 2 \
  --label baseline-round1 --output /tmp/quality-results/controlled-500000-clean-baseline-1.json
```

The controlled comparison uses two runtime processors, server GC, disabled tiered compilation and
a 512 MiB managed-heap cap. `GarbageCollectionAdaptationMode=0` is recorded by the project runtime
configuration. Apply identical settings to both variants. A runtime processor count is not CPU
affinity; record the actual host/affinity and concurrent workload separately. No forced collection
occurs between observations.

`--rows` accepts 1 through 2,000,000; `--pattern` is `clean` or `mixed`; `--samples` defaults to seven
and `--warmups` to two. Optional `--root` must name a new, exclusively owned synthetic directory.
Otherwise the probe creates a unique temporary root. Fixture inputs and each operation's retained
files are deleted after verification. `--output` must be outside that root and must not exist;
retained measurement files are never overwritten. An invalid result fails the process instead of
emitting a successful measurement report.

## Timing and independent verification

Each timed call includes immutable input snapshot copying, input hashing, physical-line counting,
consistency/continuity analysis, other existing scoring dimensions, verified outcome construction
and the real `FileQualityTrendStore` append. Fixture generation, service construction, output
serialization, independent checks, reopening retained history and cleanup are outside timing.
Each operation receives a fresh real history store, so later observations do not inherit an
ever-growing chain. This measures scoring plus one durable append; it does not characterize large
existing quality histories.

The clean fixture has consecutive integer `Sequence` values. Every ten-row mixed block contains
one duplicate, one forward sequence gap, one malformed JSON row, one blank row and one object
without `Sequence`. Remaining rows advance consecutively, including across block boundaries.
Closed-form counts establish the oracle independently of the production scanner, including partial
blocks. Exact decimal-looking price/volume fields stay unchanged in retained input. The source's
modification time is two days before setup, away from timeliness thresholds.

Every observation checks dimension order, values, weights, exact issue strings, overall rounding
and terminal outcome. It verifies the retained snapshot's length and content hash, confirms the
original input is unchanged, and reopens the real history store to require exactly one matching
evaluation. The probe records actual loaded Storage, Contracts and probe assembly SHA-256 digests,
MVIDs and versions, together with SDK/build/runtime metadata. A revision label alone is not binary
identity evidence.

Production regressions separately protect malformed rows, missing versus invalid sequence values,
negative/extreme sequences, cancellation and history retention. The optimization preserves the
exceptional fallback: an invalid sequence type or other non-JSON parsing failure still yields each
sequence dimension's existing 0.5 result and dimension-specific issue. The existing accuracy
constant, expected-event heuristic and integrity scoring remain unchanged; this performance probe
does not certify those heuristics as financial-quality rules.

## Mirrored comparison

Use two rounds per case: baseline then candidate in round one, candidate then baseline in round
two. Use a new process for each file and run only one case at a time. Suggested cases are 1,000
clean rows as a fixed-cost control; 50,000, 500,000 and 2,000,000 clean rows; and 500,000 mixed rows.
Use seven measured observations after two warmups in every controlled process.

Name retained files exactly:

```text
controlled-<rows>-<clean|mixed>-baseline-1.json
controlled-<rows>-<clean|mixed>-candidate-1.json
controlled-<rows>-<clean|mixed>-candidate-2.json
controlled-<rows>-<clean|mixed>-baseline-2.json
```

`compare.py` consumes existing raw observations; it does not execute workloads. It requires all
four files for each discovered case, nonzero matching sample populations, matching input hashes,
oracles and settings, identical probe/Contracts binaries, stable Storage identity within each
variant, different baseline/candidate Storage binaries, and completion timestamps in mirrored
order. Completion timestamps do not prove that unrelated workloads were absent; retain the run
commands and host observations alongside the evidence.

```sh
python3 benchmarks/Meridian.DataQuality.Probe/compare.py \
  --input-dir benchmarks/results/runtime-quality-2026-12-29 \
  --output benchmarks/results/runtime-quality-2026-12-29/comparison.json
```

The script refuses to overwrite its output. It reports median, minimum, maximum, mean, sample
standard deviation and coefficient of variation for elapsed time, process CPU, allocations, GC
pauses, sampled managed/RSS peaks and retained bytes. It includes median collection counts by
generation, absolute/percentage median changes and each round's direction. Pooled summaries are
descriptive; the two process rounds remain visible. Seven observations do not establish p95 latency,
and a lower median alone is not a statistical-significance claim.

## Resource and storage interpretation

The source is generated and hashed before timing, making the filesystem warm. The shared sampler
observes memory approximately every 10 ms; its allocations/CPU are included in process totals and
sampled peaks can miss shorter spikes. Allocation means cumulative managed bytes, not live memory.
CPU accounting can be coarse for small samples. Snapshot/history storage bytes are measured after
the public call, outside the timing interval.

The December 29 execution uses `/tmp` backed by **tmpfs**, not an SSD. Filesystem publication and
history validation execute through the real services, but these timings do not measure physical
disk throughput, cold storage, power-loss durability, application startup, API/UI latency or
production capacity. Record the actual filesystem when reproducing elsewhere.

The two-million-row clean source is about 207 MB. Source plus the current retained snapshot require
about 414 MB, in addition to the process heap and build artifacts. Check available space before
large cases and keep only one fixture process alive. Retention is cleaned between observations,
and unrelated saved or user-owned files must not be removed to make room. Compare full-operation
results directly; do not add scanner savings to the public-operation savings that already include
them.
