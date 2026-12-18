```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method  | SymbolCount | JournalsPerSymbol | Mean       | Error      | StdDev     | Gen0     | Gen1     | Gen2     | Allocated |
|-------- |------------ |------------------ |-----------:|-----------:|-----------:|---------:|---------:|---------:|----------:|
| **Project** | **100**         | **20**                |   **7.440 ms** |  **0.5343 ms** |  **0.3534 ms** | **250.0000** | **250.0000** | **250.0000** |   **6.37 MB** |
| **Project** | **500**         | **20**                |  **46.703 ms** |  **4.6710 ms** |  **3.0896 ms** | **555.5556** | **555.5556** | **555.5556** |  **35.72 MB** |
| **Project** | **2000**        | **20**                | **254.435 ms** | **21.6334 ms** | **14.3092 ms** | **500.0000** | **500.0000** | **500.0000** | **143.87 MB** |
