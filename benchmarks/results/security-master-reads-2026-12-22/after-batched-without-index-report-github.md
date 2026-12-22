```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  InvocationCount=1  IterationCount=5  
UnrollFactor=1  WarmupCount=1  

```
| Method                   | Securities | Mean       | Error      | StdDev    | Allocated   |
|------------------------- |----------- |-----------:|-----------:|----------:|------------:|
| **LoadAll**                  | **1000**       |  **58.412 ms** | **22.3018 ms** | **3.4512 ms** |  **5705.76 KB** |
| ValidateOne              | 1000       |   3.558 ms |  0.9011 ms | 0.2340 ms |    52.38 KB |
| ValidateOneWithDuplicate | 1000       |   6.482 ms |  1.1239 ms | 0.2919 ms |    74.76 KB |
| **LoadAll**                  | **5000**       | **160.547 ms** | **24.9726 ms** | **6.4853 ms** | **26421.52 KB** |
| ValidateOne              | 5000       |   4.088 ms |  0.9453 ms | 0.2455 ms |     49.9 KB |
| ValidateOneWithDuplicate | 5000       |   6.689 ms |  5.1255 ms | 1.3311 ms |    70.07 KB |
