```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |----------:|----------:|----------:|------:|--------:|---------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                |  **21.72 ms** |  **2.022 ms** |  **1.058 ms** |  **1.00** |    **0.07** | **156.2500** | **125.0000** |        **-** |  **12.84 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                |  23.06 ms |  0.908 ms |  0.601 ms |  1.06 |    0.06 | 312.5000 | 250.0000 | 187.5000 |  15.18 MB |        1.18 |
|        |             |                       |                   |           |           |           |       |         |          |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                | **184.64 ms** | **17.558 ms** | **11.613 ms** |  **1.00** |    **0.08** |        **-** |        **-** |        **-** |  **51.47 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 163.62 ms |  4.235 ms |  2.801 ms |  0.89 |    0.05 | 250.0000 | 250.0000 | 250.0000 |  61.13 MB |        1.19 |
