# StrategyPositionAccountingBenchmarks: after

```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  LaunchCount=1  
WarmupCount=2  

```
| Method  | SymbolCount | JournalsPerSymbol | Mean       | Error      | StdDev     | Gen0     | Gen1     | Gen2     | Allocated |
|-------- |------------ |------------------ |-----------:|-----------:|-----------:|---------:|---------:|---------:|----------:|
| **Project** | **100**         | **20**                |   **6.934 ms** |  **0.2867 ms** |  **0.1896 ms** | **265.6250** | **265.6250** | **265.6250** |   **6.37 MB** |
| **Project** | **500**         | **20**                |  **42.001 ms** |  **4.1825 ms** |  **2.7664 ms** | **846.1538** | **692.3077** | **615.3846** |  **35.72 MB** |
| **Project** | **2000**        | **20**                | **274.997 ms** | **15.8031 ms** | **10.4528 ms** | **500.0000** | **500.0000** | **500.0000** | **143.86 MB** |
