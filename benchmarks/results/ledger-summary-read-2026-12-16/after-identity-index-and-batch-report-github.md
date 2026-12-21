```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |----------:|----------:|----------:|------:|--------:|---------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                |  **35.96 ms** |  **1.181 ms** |  **0.618 ms** |  **1.00** |    **0.02** | **533.3333** | **466.6667** | **466.6667** |  **24.05 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                |  28.60 ms |  1.413 ms |  0.935 ms |  0.80 |    0.03 | 437.5000 | 406.2500 | 375.0000 |  21.18 MB |        0.88 |
|        |             |                       |                   |           |           |           |       |         |          |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                | **243.50 ms** | **20.603 ms** | **13.628 ms** |  **1.00** |    **0.08** | **500.0000** | **500.0000** | **500.0000** |  **96.81 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 203.93 ms |  5.393 ms |  3.209 ms |  0.84 |    0.05 | 333.3333 | 333.3333 | 333.3333 |  85.42 MB |        0.88 |
