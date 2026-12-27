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
| **LoadAll**                  | **1000**       |  **58.718 ms** | **23.7070 ms** | **6.1566 ms** |  **5706.05 KB** |
| ValidateOne              | 1000       |   3.761 ms |  0.8532 ms | 0.2216 ms |    52.38 KB |
| ValidateOneWithDuplicate | 1000       |   5.123 ms |  7.2430 ms | 1.1209 ms |    73.07 KB |
| **LoadAll**                  | **5000**       | **135.608 ms** | **20.3504 ms** | **3.1492 ms** | **26421.26 KB** |
| ValidateOne              | 5000       |   2.690 ms |  1.2847 ms | 0.1988 ms |    47.18 KB |
| ValidateOneWithDuplicate | 5000       |   3.034 ms |  2.2084 ms | 0.5735 ms |    67.66 KB |
