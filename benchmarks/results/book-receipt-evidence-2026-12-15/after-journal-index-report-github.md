```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.80GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=10  WarmupCount=2  

```
| Method | Runs | ReceiptsPerRun | OtherJournalsPerRun | Mean     | Error     | StdDev    | Gen0      | Gen1     | Gen2    | Allocated |
|------- |----- |--------------- |-------------------- |---------:|----------:|----------:|----------:|---------:|--------:|----------:|
| **Load**   | **20**   | **25**             | **100**                 | **19.04 ms** |  **4.583 ms** |  **2.727 ms** |  **375.0000** |  **93.7500** | **31.2500** |   **6.23 MB** |
| **Load**   | **60**   | **25**             | **100**                 | **88.69 ms** | **21.274 ms** | **14.072 ms** | **1000.0000** | **833.3333** |       **-** |  **18.69 MB** |
