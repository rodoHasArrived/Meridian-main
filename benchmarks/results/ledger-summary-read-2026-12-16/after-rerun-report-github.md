```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.30GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | SymbolCount | FinancialAccountCount | JournalsPerSymbol | Mean      | Error     | StdDev   | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated | Alloc Ratio |
|------- |------------ |---------------------- |------------------ |----------:|----------:|---------:|------:|--------:|---------:|---------:|---------:|----------:|------------:|
| **Final**  | **250**         | **2**                     | **10**                |  **18.39 ms** |  **0.545 ms** | **0.324 ms** |  **1.00** |    **0.02** |  **31.2500** |        **-** |        **-** |  **12.84 MB** |        **1.00** |
| AsOf   | 250         | 2                     | 10                |  21.55 ms |  0.298 ms | 0.197 ms |  1.17 |    0.02 | 218.7500 | 187.5000 | 187.5000 |  15.18 MB |        1.18 |
|        |             |                       |                   |           |           |          |       |         |          |          |          |           |             |
| **Final**  | **1000**        | **2**                     | **10**                | **151.89 ms** | **10.269 ms** | **6.792 ms** |  **1.00** |    **0.06** |        **-** |        **-** |        **-** |  **51.47 MB** |        **1.00** |
| AsOf   | 1000        | 2                     | 10                | 151.64 ms | 10.895 ms | 7.206 ms |  1.00 |    0.06 | 250.0000 | 250.0000 | 250.0000 |  61.13 MB |        1.19 |
