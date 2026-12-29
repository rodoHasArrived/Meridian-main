```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method         | Symbols | Mean      | Error      | StdDev    | Allocated  |
|--------------- |-------- |----------:|-----------:|----------:|-----------:|
| **MonthOverMonth** | **250**     |  **16.07 ms** |   **4.054 ms** |  **2.681 ms** |   **529.4 KB** |
| **MonthOverMonth** | **1000**    | **305.36 ms** | **104.078 ms** | **68.841 ms** | **2072.11 KB** |
