```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host]   : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4


```
| Method                                  | Job        | Toolchain              | IterationCount | LaunchCount | WarmupCount | Symbols | Days | Mean      | Error      | StdDev    | Gen0      | Gen1      | Gen2      | Allocated |
|---------------------------------------- |----------- |----------------------- |--------------- |------------ |------------ |-------- |----- |----------:|-----------:|----------:|----------:|----------:|----------:|----------:|
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  |  85.54 ms |   3.480 ms |  9.350 ms |         - |         - |         - |  59.94 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 10      | 250  | 109.77 ms |   2.164 ms |  3.958 ms |  600.0000 |  600.0000 |  400.0000 |  74.94 MB |
| ReplayDailyBars_ReadingPositionsEachBar | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 355.45 ms |   7.057 ms | 17.835 ms | 1000.0000 | 1000.0000 | 1000.0000 | 261.93 MB |
| ReplayDailyBars_ReadingPositionsEachBar | ShortRun   | Default                | 3              | 1           | 3           | 10      | 250  | 365.24 ms | 295.631 ms | 16.205 ms |         - |         - |         - |  61.59 MB |
| ReplayDailyBars_ReadingPositionsEachBar | ShortRun   | Default                | 3              | 1           | 3           | 40      | 250  | 406.46 ms | 610.516 ms | 33.464 ms | 1000.0000 | 1000.0000 | 1000.0000 | 261.88 MB |
| ReplayDailyBars_SizingToEquityEachBar   | ShortRun   | Default                | 3              | 1           | 3           | 10      | 250  | 418.08 ms | 181.499 ms |  9.949 ms | 1000.0000 | 1000.0000 | 1000.0000 |  77.48 MB |
| ReplayDailyBars_SizingToEquityEachBar   | Job-JWQWGO | InProcessEmitToolchain | Default        | Default     | Default     | 40      | 250  | 587.23 ms |  11.713 ms | 32.844 ms | 3000.0000 | 3000.0000 | 2000.0000 | 308.31 MB |
| ReplayDailyBars_SizingToEquityEachBar   | ShortRun   | Default                | 3              | 1           | 3           | 40      | 250  | 643.87 ms | 688.081 ms | 37.716 ms | 3000.0000 | 3000.0000 | 2000.0000 | 308.25 MB |
