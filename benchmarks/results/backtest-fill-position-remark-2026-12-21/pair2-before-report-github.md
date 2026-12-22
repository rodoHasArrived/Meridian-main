```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4


```
| Method                                  | Job        | Toolchain              | IterationCount | LaunchCount | WarmupCount | Symbols | Days | Mean      | Error     | StdDev    | Median    | Gen0      | Gen1      | Gen2      | Allocated |
|---------------------------------------- |----------- |----------------------- |--------------- |------------ |------------ |-------- |----- |----------:|----------:|----------:|----------:|----------:|----------:|----------:|----------:|
| ReplayDailyBars_ReadingPositionsEachBar | ShortRun   | Default                | 3              | 1           | 3           | 10      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_SizingToEquityEachBar   | ShortRun   | Default                | 3              | 1           | 3           | 10      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_ReadingPositionsEachBar | ShortRun   | Default                | 3              | 1           | 3           | 40      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_SizingToEquityEachBar   | ShortRun   | Default                | 3              | 1           | 3           | 40      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  |  83.01 ms |  2.523 ms |  6.692 ms |  81.35 ms |         - |         - |         - |  64.07 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  | 132.61 ms |  2.762 ms |  8.142 ms | 135.16 ms |  600.0000 |  600.0000 |  400.0000 |  83.11 MB |
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 501.34 ms |  9.427 ms | 10.478 ms | 501.16 ms | 2000.0000 | 1000.0000 | 1000.0000 | 346.33 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 646.18 ms | 12.378 ms | 14.255 ms | 647.60 ms | 2000.0000 | 1000.0000 | 1000.0000 |  476.2 MB |

Benchmarks with issues:
  BacktestReplayBenchmarks.ReplayDailyBars_ReadingPositionsEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=10, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_SizingToEquityEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=10, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_ReadingPositionsEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=40, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_SizingToEquityEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=40, Days=250]
