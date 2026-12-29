```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  LaunchCount=1  
WarmupCount=2  

```
| Method                             | PositionCount | HistoryRuns | Mean         | Error        | StdDev     | Gen0       | Gen1       | Allocated   |
|----------------------------------- |-------------- |------------ |-------------:|-------------:|-----------:|-----------:|-----------:|------------:|
| **BuildPositionChecks**                | **500**           | **4**           |     **42.81 ms** |     **9.941 ms** |   **6.576 ms** |   **307.6923** |   **153.8462** |    **77.62 MB** |
| SaveWithFirstObservationContinuity | 500           | 4           |     12.67 ms |     2.405 ms |   1.591 ms |    31.2500 |          - |    14.65 MB |
| **BuildPositionChecks**                | **2000**          | **4**           |    **826.48 ms** |   **139.103 ms** |  **92.008 ms** |  **4000.0000** |  **1000.0000** |  **1230.45 MB** |
| SaveWithFirstObservationContinuity | 2000          | 4           |    104.20 ms |    23.736 ms |  15.700 ms |   200.0000 |          - |    58.56 MB |
| **BuildPositionChecks**                | **8000**          | **4**           | **10,752.87 ms** | **1,486.897 ms** | **983.490 ms** | **78000.0000** | **11000.0000** | **19645.78 MB** |
| SaveWithFirstObservationContinuity | 8000          | 4           |    542.83 ms |    66.592 ms |  39.628 ms |          - |          - |   234.25 MB |
