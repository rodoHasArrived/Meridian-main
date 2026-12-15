```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.80GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | Runs | ReceiptsPerRun | OtherJournalsPerRun | Mean     | Error     | StdDev   | Gen0      | Gen1     | Gen2    | Allocated |
|------- |----- |--------------- |-------------------- |---------:|----------:|---------:|----------:|---------:|--------:|----------:|
| **Load**   | **20**   | **25**             | **100**                 | **15.36 ms** |  **0.817 ms** | **0.540 ms** |  **406.2500** | **109.3750** | **46.8750** |   **6.23 MB** |
| **Load**   | **60**   | **25**             | **100**                 | **59.82 ms** | **10.135 ms** | **6.703 ms** | **1100.0000** | **800.0000** |       **-** |   **18.7 MB** |
