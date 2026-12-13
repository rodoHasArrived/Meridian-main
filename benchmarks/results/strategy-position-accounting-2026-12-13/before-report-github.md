# StrategyPositionAccountingBenchmarks: before

```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  LaunchCount=1  
WarmupCount=2  

```
| Method  | SymbolCount | JournalsPerSymbol | Mean        | Error        | StdDev     | Gen0       | Gen1      | Gen2     | Allocated  |
|-------- |------------ |------------------ |------------:|-------------:|-----------:|-----------:|----------:|---------:|-----------:|
| **Project** | **100**         | **20**                |    **17.90 ms** |     **1.998 ms** |   **1.321 ms** |   **265.6250** |  **265.6250** | **265.6250** |   **12.34 MB** |
| **Project** | **500**         | **20**                |   **498.58 ms** |   **103.013 ms** |  **68.136 ms** |          **-** |         **-** |        **-** |  **187.56 MB** |
| **Project** | **2000**        | **20**                | **7,706.97 ms** | **1,230.406 ms** | **813.837 ms** | **10000.0000** | **3000.0000** |        **-** | **2582.26 MB** |
