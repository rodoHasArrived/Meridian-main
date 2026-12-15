```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.80GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | Runs | ReceiptsPerRun | OtherJournalsPerRun | Mean       | Error     | StdDev    | Gen0       | Gen1      | Gen2      | Allocated  |
|------- |----- |--------------- |-------------------- |-----------:|----------:|----------:|-----------:|----------:|----------:|-----------:|
| **Load**   | **20**   | **25**             | **100**                 |   **128.8 ms** |  **52.51 ms** |  **31.25 ms** |  **7333.3333** |  **666.6667** |  **333.3333** |  **123.27 MB** |
| **Load**   | **60**   | **25**             | **100**                 | **1,563.1 ms** | **370.74 ms** | **220.62 ms** | **66000.0000** | **3000.0000** | **2000.0000** | **1074.92 MB** |
