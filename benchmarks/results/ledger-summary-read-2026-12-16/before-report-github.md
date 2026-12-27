```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0      | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |----------:|----------:|----------:|------:|--------:|----------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                |  **47.16 ms** |  **2.990 ms** |  **1.978 ms** |  **1.00** |    **0.06** |  **545.4545** | **454.5455** | **454.5455** |  **43.04 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                |  39.62 ms |  3.803 ms |  2.516 ms |  0.84 |    0.06 |  384.6154 | 307.6923 | 307.6923 |  40.16 MB |        0.93 |
|        |             |                       |                   |           |           |           |       |         |           |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                | **436.40 ms** | **40.301 ms** | **26.657 ms** |  **1.00** |    **0.08** | **1000.0000** |        **-** |        **-** | **401.66 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 384.85 ms | 13.257 ms |  7.889 ms |  0.88 |    0.05 | 1000.0000 |        - |        - | 390.28 MB |        0.97 |
