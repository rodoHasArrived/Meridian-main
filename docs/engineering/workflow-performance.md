# Competing workstation workloads

The Release probe uses local synthetic files. Run on an idle workstation with SSD storage.
Keep power settings, processor limits, .NET version and storage location fixed. Use three
fresh processes per revision and compare medians alongside each run's failures. The thresholds
are provisional investigation limits for four CPUs and 16 GiB. They do not impose admission
limits on operators.

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -p:ShouldUnsetParentConfigurationAndPlatform=false
probe=benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll
dotnet "$probe" --workflow
dotnet exec --runtimeconfig src/Meridian/bin/Release/net10.0/Meridian.runtimeconfig.json "$probe" --workflow
dotnet "$probe" --workflow --listing-only --records 5000 --live-set
for n in 100 1000 5000; do
  dotnet "$probe" --workflow --listing-only --records "$n"
done
dotnet "$probe" --workflow --chart
```

## Mixed workload

Two independent Strategy Builder sweeps each run twelve combinations over ten years of
daily sessions with the built-in preflight. The synthetic host has no live Security Master.
In parallel, the durable probe publishes 100,000 events across 50 symbols through wait-based
backpressure, deduplication, WAL and JSONL, checks consumption and flushes. A third activity
repeatedly lists 100 retained stress runs with an owner filter, computes NAV and curve values,
and serializes the summaries. This measures in-process response preparation. Browser paint,
WPF dispatch, network transit and interactive sign-in are outside the timer.

| Probe signal | Investigation limit |
| --- | --- |
| Complete responses while both sweeps and ingestion are active | At least 5 |
| First response and nearest-rank p95 | 3 s and 1 s |
| Each sweep | 60 s |
| Durable throughput and data-file flushes | At least 2,000 events/s and at most 0.02 flushes/event |
| Process working set and managed heap | 4 GiB and 2 GiB |
| GC pause time | 15% of elapsed time |

The command exits unsuccessfully on a missed limit or correctness failure. Fixture generation is
outside the measurement. A dedicated thread samples working set and managed bytes every 10 ms,
so shorter peaks can escape detection. Managed bytes include uncollected objects. Allocations,
collections by generation and GC pauses cover the entire benchmark process. Keep the standalone
`--durable-pipeline` comparison for large-file and per-event allocation measurements.

### Reading the response measurements

`samples`, `firstMs`, `p95Ms` and `overlapMs` describe responses completed by the
first sweep completion or durable flush. The five-response minimum applies to this group.
`startedSamples`, `startedFirstMs`, `startedP95Ms` and `startedMaxMs` include every
response started before that boundary. Both groups independently enforce the same first
and p95 limits. A zero count means no observations, even when the timing fields show zero.
`crossBoundarySamples` is the difference. The maximum is diagnostic.

Each entry in `interactions` records its start offset from the load barrier, listing, NAV,
curve and serialization wall times, total time and boundary status in chronological order.
These times include scheduling and GC delays. A slow listing alone cannot distinguish CPU,
file I/O and scheduling. The probe checks visible count, NAV and curve present value for
each response. It reports process CPU milliseconds separately from elapsed wall time.

### Isolating interference

After the Release build, run the matrix into a new directory.

```bash
python3 benchmarks/run-workflow-matrix.py /tmp/workflow-trials
python3 benchmarks/run-workflow-matrix.py /tmp/workflow-cancellation --cancel-listing
```

Each of three passes starts fresh processes for a 30-response idle control, ingestion alone,
one study alone, and one, two and four studies with ingestion. Two further two-study trials
restore just GC or just thread-pool options to benchmark defaults while retaining the rest
of the host runtime configuration. Inspect the saved configs and effective thread counts.
The runner retains JSON even on budget failures, completes the matrix and returns nonzero
if any trial missed a limit. Use `--runs 1 --cases control representative` for a smoke test.

Since the [December 28 reopening change](../../benchmarks/results/stress-history-reopen-2026-12-28/README.md) a host
reads a retained run once and keeps its row, so only the first response of an ordinary trial reads files. To compare
with earlier matrices, or to measure how background work slows file reads, pass `--unread-listing`. It reads every
file for each response. The probe also accepts `--listing-only --reopen` to time repeated listings on one host.

For individual runs use `--workflow --studies 0|1|2|4` with optional `--no-ingestion`.
Disabled ingestion metrics are null. With no background work both distributions describe
the idle control. The optional cancellation pass requests cancellation of an additional
listing after the first complete response. It reports prior completion, request-to-return time and whether
cancellation was observed (null if unattempted). This extra work affects process totals
and is excluded from response samples. Compare it separately from ordinary runs.

For Linux startup under competing load, prepare a disposable loopback PostgreSQL database using
the [startup instructions](../../benchmarks/results/host-startup-2026-12-24/README.md). The host
migrates that database. Run the following with and without the workflow option.

```bash
python3 benchmarks/run-host-startup-probe.py --database probe --user bench --runs 3 \
  --workflow "$probe" src/Meridian/bin/Release/net10.0/Meridian.dll
```

The competing process uses the host runtime configuration. Startup begins after the workload barrier. Compare process start through the first successful
health response. The mixed-load duration ends at the last fully overlapping interaction.
Startup can outlast that interval. Memory samples exclude the separate host and database.

## Retained stress history

The separate `--live-set` trial forces collection at the first authorization callback while the
sorted population is rooted. At 1,000 or more records it fails if the projected live heap reaches
half the full-record live heap. The timed comparison never forces collection during a read.

The comparison uses the write-once .NET store with 128 positions per record and a foreign
co-owner on every fourth record. It compares serialized summaries against a full-record
listing for one and two readers. Both paths read the same files, with the full-record path
first and forced collection between trials. File caches and retained process pages carry over,
so compare sampled managed peaks separately from RSS. Disk reads and total allocations can
remain high even when the live record population falls. The path still fully deserializes each
selected file. Invalid JSON and incomplete records count as unreadable. Nested summary errors
surface only on a visible page, preserving the prior authorization and failure boundary.

One store keeps the projected rows and owners of the files it has listed, and reads a file again when its length or
modification time differs. Owners are still checked against the caller on every request. The timed comparison above
uses a new store for each trial, so both paths read every file. `--reopen` times listings from kept rows.

## Historical chart projections

By default, the reader caches closed days in memory and writes disposable minute files beside
the archive. A closed multi-day chart can also reuse the last matching view for its symbol.
These caches use lengths and modification times and cannot detect edits preserving both.
The workflow probe passes an explicit null projection directory for its memory-only baseline.

For digest verification, set `MERIDIAN_CHART_PROJECTION_DIRECTORY` to a trusted per-user directory
outside the data root. This bypasses both default disk caches. For long histories, request the desired range
once before interactive use. Only completed scans of closed dated files with at most 1,440 minutes
and a serialized projection of at most 4 MiB qualify. The first build scans and hashes the file.
After restart a read still hashes the source, including compressed bytes, but can skip inflation
and trade parsing. The interval-independent minutes retain file order, volume, price-volume,
adjustment status and source attribution. The projection key includes the parser version, absolute
path and symbol. Bump the version when interpretation changes.

An atomic replacement updates one file per source and symbol. A checksum detects accidental
damage. Anyone with write access to the projection directory can fabricate a checksum, so protect
it like the archive. There is no global disk quota or automatic cleanup of deleted sources. Delete
the directory to reclaim space or rebuild. A missing or corrupt projection falls back to the
original archive. The chart probe compares all returned bars for 20 gzip sessions of 100,000
trades each and flags a restart that takes as long as a fresh scan.

## Cloud measurements on 2026-12-27

[Raw observations](../../benchmarks/results/workflow-2026-12-27/raw.json) from a Debian 13
container on a Xeon Platinum 8573C with a four-CPU quota, 16 GiB memory limit and overlay
filesystem, .NET 10.0.0 Release, based on `73ae53e1cd`. The machine is shared infrastructure.
A physical workstation run remains necessary before using these numbers for capacity planning.
No production credentials, external feeds or customer records were used.

| Mixed trials | Default benchmark runtime | Host runtime configuration |
| --- | ---: | ---: |
| Complete interactions per process | 34–38 | 44–53 |
| Median first interaction | 662 ms | 560 ms |
| Median of three p95s | 2,976 ms | 1,841 ms |
| Sweep completion range | 27.09–29.09 s | 24.62–30.60 s |
| Median committed events/s | 3,017 | 3,318 |
| Peak working set range | 542–570 MiB | 622–669 MiB |
| Peak managed range | 379–430 MiB | 443–474 MiB |
| Process allocation range | 2.72–2.75 GB | 2.79–2.85 GB |
| GC pause fraction | 18.7–20.6% | 10.4–12.6% |

All six runs exceeded the one-second p95 target. The three default runs also exceeded the GC
pause budget. Both configurations cleared the ingestion, study, first interaction and memory
limits. The host profile changes thread-pool settings as well as GC, so this comparison cannot
isolate the effect of either. Keep the failures visible when comparing follow-up changes.

One additional startup pair against the same migrated disposable PostgreSQL 17.12 database
reached a healthy response in 18.23 s alone and 44.57 s under load. In the latter run, 45
interactions completed during 34.12 s of overlap, with 1.80 s p95. Ingestion sustained 2,472
events/s. A single pair does not establish a reliable startup threshold.

At 5,000 files the projected listing retained 4.84 MB at authorization versus 136.66 MB for
the full-record path. With two readers, sampled managed peaks were 282 MB and 395 MB respectively,
and elapsed times were 2.54 s and 4.34 s. **Single-reader sampled peak rose** from 189 MB to
273 MB despite the smaller live population. The smaller trials also had higher projected peaks.
Each shape ran once in fixed order. Total allocated bytes were similar. The reduction in live
records does not guarantee a lower process high-water mark.

The chart scan took 4.39 s, building a projection took 5.52 s, and reopening from a new service
took 0.31 s with identical bars. This was a warm filesystem after fixture creation. The first
build still costs more than a plain scan, which is why persistence requires explicit configuration.

See the [December 28 matrix results and interaction receipts](../../benchmarks/results/workflow-2026-12-28/README.md) for the three-pass comparison and separate cancellation diagnostics.

## Performance backlog after the December 27 investigation

The [December 25 portfolio](runtime-performance-opportunities-2026-12-25.md) retains its
original baseline. Account for these changes before selecting more work.

| Area | Already implemented | Next evidence needed |
| --- | --- | --- |
| Workstation (#4934) | Detached stress summaries, authorized hydration reuse, typed catalog copying, symbol keys, preflight reuse and optional chart projections | Compare the two interaction populations and phase times across the matrix before changing admission or runtime settings |
| Retention (#4934) | Reduced live stress history, stress rows kept between listings and reusable chart projections | Profile parsing allocations with malformed and unauthorized records. Measure projection growth before designing a quota restricted to reconstructible files |
| Posting (#4887, #4888, #4893) | Balance validation, posting admission, batched journal and lending writes | Test sustained saturation through admission timeout with a disposable database |
| Storage and streaming (#4860, #4873, #4930) | Fewer paper-order syncs, single archive conversion and pipeline stall visibility | Track durable tail latency and recovery separately in #4933 |
| Data and UI (#4894, #4906) | Reduced repeated reads and improved comparison sorting | Repeat startup pairs and measure browser and WPF responsiveness on physical workstations |
