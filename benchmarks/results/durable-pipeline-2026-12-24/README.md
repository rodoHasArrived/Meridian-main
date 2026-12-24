# Durable live pipeline on December 24, 2026

Baseline: `a4b2bc5c`. Host: 4 vCPU Intel Xeon 2.30 GHz VM, 15 GB, ext4, Ubuntu 24.04, .NET 10.0.0,
Release, Server GC. A 50 KB append plus fsync on this disk takes 0.30 ms at p50 and 3.8 ms at p99, which
is faster than most consumer drives; the flush counts below matter more on a slower one.

## Finding

1. With no storage profile set, the default profile turned gzip on even when the configuration said
   `"Compress": false`. A compressed append copies the whole file, and the pipeline flushed every batch,
   so each batch of about 100 events cost as much as the day file was large. Live events that arrive
   while the queue is full are dropped.
2. Without compression, every batch still fsynced each symbol file it touched and the dedup ledger,
   although the write-ahead log already held the batch on disk (`O_SYNC`, confirmed with `strace`).

## Measurements

Synthetic trades of 446 bytes as JSONL, WAL and dedup on, 50 symbols unless stated. "Before" is the
default configuration at the baseline.

| Measurement | Before | After |
|---|---:|---:|
| 50,000 events as fast as accepted | 5,250–5,480/s | 34,400–36,000/s |
| The same with compression off | 9,630–10,500/s | – |
| One symbol, day file already 150 MB | 231–234/s | 13,600/s |
| One symbol, empty day file | 8,750/s | 13,900/s |
| Publish to on-disk log at 3,000/s, p50 / p99 | 25.3 / 242.7 ms | 0.16 / 0.94 ms |
| Publish to on-disk log at 10,000/s, p50 / p99 | 20.6 / 359.9 ms (compression off) | 0.21 / 1.42 ms |
| 150,000 events at 50,000/s, dropped | 52% (45% with compression off) | 0% |
| Allocated per event at 3,000/s | 56.6 KB | 4.2 KB |

The one-symbol rows publish 5,000 events, so they include start-up. The "after" rates count an event when
it is on disk in the log and handed to storage; "before" counted it once storage was flushed too.
`--durable-pipeline` waits for the final flush and commit: 37,700/s over 50 symbols, with 0.0034 data-file
flushes per event against 0.31 before.

The cost is disk space: the open day is plain, 446 bytes per event against 71 to 330 compressed.

## Crash check

A process publishing continuously was killed with `SIGKILL` 24 times, some of them during start-up and
recovery, each time restarting on what was left. After every kill a copy of the data was recovered and
compared with the log as it stood before recovery: no event the log held was missing and none was stored
twice. With the recovery check for already stored events disabled, the same loop reported up to 1,446
duplicates, so it can see the fault. A `SIGKILL` keeps the operating system's cache; power loss was not
tested and rests on `O_SYNC` and the flush order.

## Other paths changed the same day

| Path | Before | After |
|---|---:|---:|
| Paper fill, fills 1–100 of a session, p50 | 11.3 ms, 3.4 MB | 3.4 ms, 1.2 MB |
| Paper fill, fills 501–600, p50 | 35.1 ms, 25.9 MB | 4.6 ms, 1.5 MB |
| Order dispatch journal append, 40,000 retained entries, p50 | 1.45 ms | 0.12 ms |

Not measured: the `/bars` early stop, the alert worker cursor, the cross-provider comparison and the
WebSocket receive loop. Their results are covered by tests, their speed is not.

## Reproduce

```bash
dotnet build benchmarks/Meridian.Benchmarks -c Release
DOTNET_gcServer=1 dotnet benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll --durable-pipeline
```

The rate-limited, burst and `SIGKILL` runs used a scratch harness over the same composition.
