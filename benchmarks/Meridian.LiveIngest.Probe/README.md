# Live ingest probe

Runs the live event pipeline end to end as the host composes it: write-ahead log, dedup ledger and
JSONL day files. The BenchmarkDotNet pipeline benchmarks isolate stages over a bare channel and
cannot show what waiting on the disk costs.

```bash
dotnet run -c Release --project benchmarks/Meridian.LiveIngest.Probe -- --symbols 500 --events 200000
dotnet run -c Release --project benchmarks/Meridian.LiveIngest.Probe -- --symbols 100 --rate 2000 --events 12000
```

| Option | Default | Meaning |
| --- | --- | --- |
| `--symbols` | 100 | Symbols the events are spread over; each has its own day file |
| `--events` | 100000 | Events to publish |
| `--rate` | 0 | Events offered per second. 0 publishes as fast as the pipeline accepts |
| `--batch` | 5000 | Pipeline batch size |
| `--save-point-ms` | 1000 | Save-point interval. 0 syncs the sink after every batch |
| `--root` | temp directory | Where to write. Use the disk you want to measure |

`--batch 100 --save-point-ms 0` is the pipeline as it was before
[save points](../../docs/engineering/pipeline-save-points.md).

Latency without `--rate` is mostly time spent queued. Results depend on what `fsync` costs on the disk;
check with `fio --fsync=1` before comparing hosts. CI does not run this probe. It gates the number of
syncs instead, in `EventPipelineSavePointTests`, because a count does not vary between runners.
