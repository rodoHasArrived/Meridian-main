```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method  | Symbols | LotsPerSymbol | Mean       | Error     | StdDev    | Gen0      | Gen1      | Allocated  |
|-------- |-------- |-------------- |-----------:|----------:|----------:|----------:|----------:|-----------:|
| **Compare** | **100**     | **25**            |   **105.2 ms** |  **42.12 ms** |  **27.86 ms** |  **200.0000** |         **-** |   **79.75 MB** |
| **Compare** | **400**     | **25**            | **3,052.8 ms** | **806.45 ms** | **533.42 ms** | **4000.0000** | **1000.0000** | **1215.23 MB** |
