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
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  |  88.13 ms |  1.750 ms |  3.653 ms |  500.0000 |  500.0000 |  500.0000 |  59.15 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  | 105.96 ms |  2.091 ms |  2.719 ms |  666.6667 |  666.6667 |  500.0000 |  74.15 MB |
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 425.01 ms |  5.408 ms |  5.059 ms | 2000.0000 | 2000.0000 | 1500.0000 | 256.07 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 582.59 ms | 11.585 ms | 32.866 ms | 2000.0000 | 2000.0000 | 1000.0000 | 305.03 MB |

Benchmarks with issues:
  BacktestReplayBenchmarks.ReplayDailyBars_ReadingPositionsEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=10, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_SizingToEquityEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=10, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_ReadingPositionsEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=40, Days=250]
  BacktestReplayBenchmarks.ReplayDailyBars_SizingToEquityEachBar: ShortRun(IterationCount=3, LaunchCount=1, WarmupCount=3) [Symbols=40, Days=250]
