```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Job=ShortRun  Toolchain=InProcessEmitToolchain  IterationCount=3  
LaunchCount=1  WarmupCount=3  

```
| Method           | EventsPerSymbol | Mean    | Error   | StdDev   | Gen0       | Gen1       | Allocated  |
|----------------- |---------------- |--------:|--------:|---------:|-----------:|-----------:|-----------:|
| **ReplayAllSymbols** | **5000**            | **1.309 s** | **1.581 s** | **0.0867 s** |  **7000.0000** |  **5000.0000** |  **924.57 MB** |
| **ReplayAllSymbols** | **20000**           | **5.290 s** | **1.656 s** | **0.0908 s** | **28000.0000** | **17000.0000** | **3704.52 MB** |
