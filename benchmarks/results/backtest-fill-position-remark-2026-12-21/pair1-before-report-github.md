```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4


```
| Method                                  | Job        | Toolchain              | IterationCount | LaunchCount | WarmupCount | Symbols | Days | Mean      | Error     | StdDev    | Gen0      | Gen1      | Gen2      | Allocated |
|---------------------------------------- |----------- |----------------------- |--------------- |------------ |------------ |-------- |----- |----------:|----------:|----------:|----------:|----------:|----------:|----------:|
| ReplayDailyBars_ReadingPositionsEachBar | ShortRun   | Default                | 3              | 1           | 3           | 10      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_SizingToEquityEachBar   | ShortRun   | Default                | 3              | 1           | 3           | 10      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_ReadingPositionsEachBar | ShortRun   | Default                | 3              | 1           | 3           | 40      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_SizingToEquityEachBar   | ShortRun   | Default                | 3              | 1           | 3           | 40      | 250  |        NA |        NA |        NA |        NA |        NA |        NA |        NA |
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  |  90.74 ms |  1.425 ms |  2.459 ms |  500.0000 |  500.0000 |  500.0000 |  64.08 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  | 126.09 ms |  2.526 ms |  7.447 ms |  600.0000 |  600.0000 |  400.0000 |  83.11 MB |
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 530.90 ms | 10.413 ms | 19.813 ms | 2000.0000 | 2000.0000 | 1000.0000 | 346.33 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 661.69 ms | 12.647 ms | 16.444 ms | 2000.0000 | 2000.0000 | 1000.0000 | 476.18 MB |

Benchmarks with issues:
  BacktestReplayBenchmarks.ReplayDailyBars_ReadingPositionsEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=10, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_SizingToEquityEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=10, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_ReadingPositionsEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=40, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_SizingToEquityEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=40, Days=250]
