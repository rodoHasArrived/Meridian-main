```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  InvocationCount=1  IterationCount=5  
UnrollFactor=1  WarmupCount=1  

```
| Method                   | Securities | Mean       | Error      | StdDev      | Allocated |
|------------------------- |----------- |-----------:|-----------:|------------:|----------:|
| **LoadAll**                  | **1000**       | **1,011.4 ms** |   **774.3 ms** |   **201.08 ms** |  **15.81 MB** |
| ValidateOne              | 1000       |   815.4 ms |   838.5 ms |   217.74 ms |   16.5 MB |
| ValidateOneWithDuplicate | 1000       |   706.5 ms |   302.4 ms |    46.80 ms |   16.5 MB |
| **LoadAll**                  | **5000**       | **7,844.2 ms** | **5,203.1 ms** | **1,351.23 ms** |  **79.11 MB** |
| ValidateOne              | 5000       | 5,950.7 ms |   788.1 ms |   204.65 ms |  82.48 MB |
| ValidateOneWithDuplicate | 5000       | 9,403.6 ms | 2,402.8 ms |   623.99 ms |  82.48 MB |
