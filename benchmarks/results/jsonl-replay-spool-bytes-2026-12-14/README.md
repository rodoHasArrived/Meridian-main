# Historical replay spool as UTF-8 bytes on December 14, 2026

`JsonlReplayer.ReadEventsAsync` is the reader behind every backtest
(`BacktestEngine.BuildSymbolStreamsAsync`), collector replay mode and the replay endpoints. It
validates each source line, writes sorted runs of 4,096 records to a temporary spool, merges runs
16 at a time, and reads the final run back in pages of 128 events.

A thread-time trace (`dotnet-trace`, `dotnet-sampled-thread-time`) of a 100,000-event replay put
about 12% of all thread time in GC polling, and the replay allocated about 9.2 KB per event
(`JsonlReplayerBenchmarks`). Most of that was UTF-16 text that existed only to be written back out
or parsed again:

| Stage | Before | After |
|---|---|---|
| Write a sorted run | Event serialized to a `string`, four key fields formatted to strings, joined and concatenated into a second line string, then re-encoded by `StreamWriter` | Key fields formatted and the event serialized straight to UTF-8 into one pooled buffer, written to the file in ~64 KiB batches |
| Each merge pass (two at these sizes) | `StreamReader.ReadLineAsync` decoded every line to a `string` (~950 B), `StreamWriter` re-encoded it | Lines are found as byte ranges in a pooled buffer; the key is parsed from the bytes and the line copied verbatim |
| Page read-back | Each 128-event page opened a `FileStream` with a fresh 64 KiB buffer, decoded each line to a `string`, counted its UTF-8 bytes again and deserialized from UTF-16 | Each page opens an unbuffered stream, reads into a pooled buffer and deserializes each event from its UTF-8 bytes |

Not changed: source validation (`ReadFileAsync`, `ParseSourceEvent`), the admission gate, the
handle budget, the page size, the no-handle-across-yield rule, the spool line format (the same
key fields and the same compact JSON), the temporary-directory permissions and cleanup.

Baseline: `origin/main` at `384f8f29`.

## Results

Host: Intel Xeon 2.10 GHz, 4 vCPU shared VM, 15 GB RAM, Ubuntu 24.04, .NET SDK 10.0.100, Release,
workstation GC, warm page cache.

`JsonlReplayerBenchmarks` (20 symbols of seed-42 synthetic trades, one file per symbol, ranked
replay), BenchmarkDotNet in-process toolchain, `--job short` (3 iterations), `--memory`. Two
before/after pairs were taken on the same host; the second pair ran later on a noisier host, with
the same `Meridian.Storage.dll` builds swapped into one benchmark binary.

| Events | Pair | Before | After | Time | Allocated before → after |
|---:|---|---:|---:|---:|---:|
| 100,000 | 1 | 1.309 s ± 0.087 | 1.010 s ± 0.021 | −23% | 924.6 → 393.6 MB (−57%) |
| 400,000 | 1 | 5.290 s ± 0.091 | 4.127 s ± 0.049 | −22% | 3,704.5 → 1,571.4 MB (−58%) |
| 100,000 | 2 | 1.503 s ± 0.077 | 1.319 s ± 0.138 | −12% | 924.6 → 393.6 MB |
| 400,000 | 2 | 6.089 s ± 0.442 | 5.146 s ± 0.096 | −15% | 3,704.5 → 1,571.4 MB |

(± is the BenchmarkDotNet standard deviation.) Allocation is deterministic and the same in both
pairs. Gen0 collections fell from 7,000 to 3,000 and Gen1 from 5,000 to 1,000 per 1,000
operations at 100,000 events. Time on this shared VM varied between pairs, so read the time change
as 12–23%, not as a single number.

A stopwatch harness (not committed) alternated the two builds in two rounds, five replays each
(ranked and unranked), with one late arrival every 7 events and a third of the symbols written at
UTC−05:00. It hashed the JSON of every replayed event. Its numbers include serializing every event
for that hash, about 2.2 KB and some CPU per event, on both sides. Warm medians (replays 3–5 of
both rounds):

| Events | Before | After | Allocated before → after | Gen1 / Gen2 collections per process, before → after |
|---:|---:|---:|---:|---:|
| 100,000 | 1,393 ms | 1,240 ms (−11%) | 1,081 → 550 MB per replay | 21 / 1 → 5 / 1 |
| 400,000 | 5,791 ms | 4,940 ms (−15%) | 4,328 → 2,198 MB per replay | 79–88 / 2–5 → 33–34 / 1 |

Peak working set was ~220 MB on both sides (mostly fixture generation), except one 400k
before-run at 376 MB. Raw output: [stopwatch-ab.txt](stopwatch-ab.txt).

BenchmarkDotNet reports: [before](before-report-github.md), [after](after-report-github.md),
[before, second pair](before-rerun-report-github.md), [after, second pair](after-rerun-report-github.md).

## Equivalence

- Replayed events are identical: the harness digests were `8C520B857BA09E06` (100,000 events) and
  `47411A5C4373055E` (400,000 events) for every replay, ranked and unranked, before and after.
- The spool is internal. Its JSON is written with `HighPerformanceOptions` (compact, default
  encoder), exactly as before, and is parsed back with the same options; only the transport changed
  from UTF-16 strings to UTF-8 bytes.
- Lines are split on LF only. Writers emit digits, tabs and compact JSON, which escapes every
  control character, so a raw CR, tab or LF cannot occur inside the event JSON. A final line
  without LF is still returned, as `ReadLineAsync` did.
- Malformed spool keys and events raise the same `InvalidDataException` messages.
- `JsonlReplayerSpoolEquivalenceTests.LongAndMultiByteLines_ReplayUnchangedThroughEverySpoolStage`
  (new) replays 320 events whose venues include 150,000- and 40,000-character text and multi-byte
  characters (more than twice the 64 KiB buffers), across many runs, 2- and 16-way merges and
  several pages, against an independent in-memory oracle. The existing oracle tests (dense ties,
  mixed offsets, negative and filtered ranks, 2–16-way merges), window tests, page-boundary,
  consumer-disposal, cancellation and spool-permission tests all pass unchanged.

## Commands

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*JsonlReplayerBenchmarks*" --job short --memory --inProcess
dotnet test tests/Meridian.Storage.Tests/Meridian.Storage.Tests.csproj -c Release
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj -c Release
```

## Still open

- Source reading still decodes each source line to a `string` and re-encodes it to UTF-8 for
  validation. Reading the source as bytes would need its own decision on CRLF, whitespace-only and
  invalid-UTF-8 lines, which today fail with a source position.
- Each event is still deserialized at the source, serialized into its run and deserialized again on
  read-back. Spooling the validated source bytes would remove a round trip but changes which JSON
  is replayed.
- A 4,096-record sort chunk holds its events until the run is written, so they survive into Gen1.
