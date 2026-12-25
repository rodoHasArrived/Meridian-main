# Stored-data reads and the dedup ledger on December 24, 2026

Baseline: `a6823f540`. Host: 4 vCPU Intel Xeon 2.10 GHz VM, 15 GB, ext4, Ubuntu 24.04, .NET 10.0.0,
Release, Server GC. Synthetic seed-42 trades, about 440 bytes a line. Before and after ran on the same
host with the same scratch harness. The numbers are in
[BOTTLENECK_REPORT.md](../../BOTTLENECK_REPORT.md).

## Charts

- One-minute bars of one symbol, five timed runs after two warm-ups, a new query service for each "first
  read". Runs vary by 15–30%.
- `HistoricalBarsReaderEquivalenceTests` keeps the replaced line reader and compares every returned bar
  over 150 randomized sets of files: repeated and escaped properties, damaged lines, mixed sources,
  numeric and text values, gzip, byte order marks and missing final newlines.
- One difference is intended. A line that is valid JSON but not an object used to fail its whole file; it
  is now skipped like any other malformed line.
- For comparison, DuckDB 2.0.1 read the 676 MB file in 394 ms with four threads, without VWAP or sources.

## Dedup ledger

- Two million Alpaca-shaped trades committed in batches of 500 as fast as accepted.
- The remaining worst commit is the same with compaction switched off (247 and 323 ms), so it is not the
  rewrite. It is on the checkpoint, not the consumer, and grows with the number of entries.
- A process committing continuously with a low compaction threshold was killed with `SIGKILL` 18 times,
  17 of them while a rewrite was in progress. No committed identity was missing and none appeared that was
  never committed. A `SIGKILL` keeps the operating system's cache; power loss was not tested and rests on
  the flush before the rename.

## Backtest replay, profiled only

40 symbols × 250 daily bars with 4,012 fills take about 0.6 s warm. Time is spread over reading and
ordering stored events (about 15%), verifying input evidence (13%) and garbage collection. No single
change stood out, so none was made. Pull request #4732 removes a sort and merge pass from the replay.

## Reproduce

```bash
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*HistoricalBarsBenchmarks*" --inProcess --warmupCount 1 --iterationCount 5
```

The quality, ledger and kill runs used a scratch harness over the same public types.
