```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=7  WarmupCount=1  

```
| Method      | Journals | Mean       | Error     | StdDev   | Allocated |
|------------ |--------- |-----------:|----------:|---------:|----------:|
| **PostJournal** | **1000**     |   **150.5 ms** |  **11.96 ms** |  **5.31 ms** |   **3.19 MB** |
| VerifyAudit | 1000     |   120.4 ms |   5.43 ms |  2.41 ms |   2.81 MB |
| **PostJournal** | **10000**    | **1,211.5 ms** |  **50.11 ms** | **22.25 ms** |  **28.31 MB** |
| VerifyAudit | 10000    | 1,252.8 ms | 179.81 ms | 64.12 ms |  27.81 MB |
