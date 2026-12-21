```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean     | Error     | StdDev    | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |---------:|----------:|----------:|------:|--------:|---------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                | **16.54 ms** |  **1.711 ms** |  **1.018 ms** |  **1.00** |    **0.08** |  **62.5000** |  **31.2500** |        **-** |  **12.84 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                | 17.90 ms |  1.817 ms |  1.202 ms |  1.09 |    0.10 | 281.2500 | 250.0000 | 187.5000 |  15.18 MB |        1.18 |
|        |             |                       |                   |          |           |           |       |         |          |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                | **87.37 ms** | **18.634 ms** | **12.326 ms** |  **1.02** |    **0.20** | **200.0000** |        **-** |        **-** |  **51.48 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 88.41 ms | 17.489 ms | 11.568 ms |  1.03 |    0.19 | 400.0000 | 200.0000 | 200.0000 |  61.15 MB |        1.19 |
