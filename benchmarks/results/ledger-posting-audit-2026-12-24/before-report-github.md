```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.100
  [Host] : .NET 10.0.0 (10.0.0, 10.0.25.52411), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  IterationCount=5  WarmupCount=1  

```
| Method      | Journals | Mean        | Error      | StdDev      | Gen0      | Allocated |
|------------ |--------- |------------:|-----------:|------------:|----------:|----------:|
| **PostJournal** | **1000**     |    **973.0 ms** |   **107.0 ms** |    **27.79 ms** |         **-** |  **22.13 MB** |
| VerifyAudit | 1000     |  1,045.4 ms |   384.8 ms |    59.54 ms |         - |  21.66 MB |
| **PostJournal** | **10000**    | **10,822.9 ms** | **6,222.4 ms** | **1,615.94 ms** | **1000.0000** | **216.77 MB** |
| VerifyAudit | 10000    |  9,058.8 ms | 2,065.3 ms |   319.61 ms | 1000.0000 | 216.33 MB |
