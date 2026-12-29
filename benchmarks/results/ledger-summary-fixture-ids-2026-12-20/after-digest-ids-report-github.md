```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |----------:|----------:|----------:|------:|--------:|---------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                |  **14.56 ms** |  **1.733 ms** |  **1.146 ms** |  **1.01** |    **0.11** |  **31.2500** |        **-** |        **-** |  **12.84 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                |  18.61 ms |  1.585 ms |  1.048 ms |  1.29 |    0.12 | 218.7500 | 187.5000 | 187.5000 |  15.18 MB |        1.18 |
|        |             |                       |                   |           |           |           |       |         |          |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                |  **91.29 ms** | **15.425 ms** | **10.203 ms** |  **1.01** |    **0.17** |        **-** |        **-** |        **-** |  **51.47 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 104.57 ms |  6.506 ms |  4.303 ms |  1.16 |    0.15 | 428.5714 | 285.7143 | 285.7143 |  61.13 MB |        1.19 |
