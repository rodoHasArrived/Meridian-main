```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |----------:|---------:|---------:|------:|--------:|---------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                |  **19.65 ms** | **3.816 ms** | **2.524 ms** |  **1.02** |    **0.19** |  **31.2500** |        **-** |        **-** |  **12.84 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                |  19.51 ms | 1.260 ms | 0.833 ms |  1.01 |    0.15 | 218.7500 | 187.5000 | 187.5000 |  15.18 MB |        1.18 |
|        |             |                       |                   |           |          |          |       |         |          |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                | **123.71 ms** | **2.248 ms** | **1.176 ms** |  **1.00** |    **0.01** |        **-** |        **-** |        **-** |  **51.47 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 139.53 ms | 9.862 ms | 6.523 ms |  1.13 |    0.05 | 250.0000 | 250.0000 | 250.0000 |  61.13 MB |        1.19 |
