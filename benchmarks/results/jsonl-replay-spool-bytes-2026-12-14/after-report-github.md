```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Job=ShortRun  Toolchain=InProcessEmitToolchain  IterationCount=3  
LaunchCount=1  WarmupCount=3  

```
| Method           | EventsPerSymbol | Mean    | Error    | StdDev   | Gen0       | Gen1      | Allocated  |
|----------------- |---------------- |--------:|---------:|---------:|-----------:|----------:|-----------:|
| **ReplayAllSymbols** | **5000**            | **1.010 s** | **0.3797 s** | **0.0208 s** |  **3000.0000** | **1000.0000** |  **393.57 MB** |
| **ReplayAllSymbols** | **20000**           | **4.127 s** | **0.8844 s** | **0.0485 s** | **12000.0000** | **7000.0000** | **1571.39 MB** |
