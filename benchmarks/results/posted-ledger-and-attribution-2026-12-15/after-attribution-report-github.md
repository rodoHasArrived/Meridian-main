```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method         | Symbols | Mean      | Error     | StdDev    | Allocated  |
|--------------- |-------- |----------:|----------:|----------:|-----------:|
| **MonthOverMonth** | **250**     |  **5.360 ms** | **0.9177 ms** | **0.6070 ms** |  **559.38 KB** |
| **MonthOverMonth** | **1000**    | **21.815 ms** | **1.2776 ms** | **0.7603 ms** | **2175.12 KB** |
