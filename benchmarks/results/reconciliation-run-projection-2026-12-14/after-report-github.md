```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  LaunchCount=1  
WarmupCount=2  

```
| Method                             | PositionCount | HistoryRuns | Mean         | Error       | StdDev      | Gen0     | Gen1     | Allocated   |
|----------------------------------- |-------------- |------------ |-------------:|------------:|------------:|---------:|---------:|------------:|
| **BuildPositionChecks**                | **500**           | **4**           |     **787.9 μs** |    **164.0 μs** |    **108.5 μs** |   **1.9531** |        **-** |   **894.33 KB** |
| SaveWithFirstObservationContinuity | 500           | 4           |  11,018.1 μs |  1,930.0 μs |  1,276.5 μs |  46.8750 |  31.2500 | 14424.77 KB |
| **BuildPositionChecks**                | **2000**          | **4**           |   **5,050.8 μs** |    **895.4 μs** |    **592.3 μs** |   **7.8125** |        **-** |  **3597.01 KB** |
| SaveWithFirstObservationContinuity | 2000          | 4           |  65,853.6 μs |  9,918.1 μs |  6,560.2 μs | 222.2222 | 111.1111 |    57666 KB |
| **BuildPositionChecks**                | **8000**          | **4**           |  **25,832.9 μs** |  **4,760.9 μs** |  **3,149.1 μs** |  **31.2500** |        **-** | **13984.92 KB** |
| SaveWithFirstObservationContinuity | 8000          | 4           | 223,255.2 μs | 36,983.9 μs | 22,008.5 μs | 500.0000 |        - | 230691.8 KB |
