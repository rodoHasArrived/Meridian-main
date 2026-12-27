```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method  | Symbols | LotsPerSymbol | Mean     | Error    | StdDev   | Gen0    | Allocated |
|-------- |-------- |-------------- |---------:|---------:|---------:|--------:|----------:|
| **Compare** | **100**     | **25**            | **10.30 ms** | **2.839 ms** | **1.878 ms** | **31.2500** |   **6.33 MB** |
| **Compare** | **400**     | **25**            | **46.67 ms** | **7.572 ms** | **5.008 ms** | **62.5000** |  **25.35 MB** |
