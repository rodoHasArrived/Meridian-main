# Rolling statistics and latency sampling probe

Run on an idle host with the repository SDK. Record the runtime, CPU allocation and concurrent workload when comparing results.

```sh
dotnet run -c Release --project benchmarks/Meridian.Rolling.Probe -- --legacy
```

The probe uses one million seeded synthetic returns. For windows of 20, 252 and 1,000 observations it checks each full-window mean and sample standard deviation against a direct calculation with a tolerance of 1e-12. The optional `--legacy` comparison also reproduces the earlier LINQ window enumeration and list copies. It allocates many gigabytes over the full run. Allocations include the returned array and exclude input generation. The probe times the kernels only. It excludes charting, return-point construction, hosted scripts and storage.

The implementation builds prefix and suffix aggregates once per block. It takes O(n) total work and O(window) scratch space. A block transition can take O(window) time, so this is an amortized bound. A full-length window needs no scratch array. A nonpositive window is invalid. Warmup positions are NaN and the sample deviation of one observation retains the existing zero convention.

For each latency stride, a seeded sampler counts the selected positions in the block. A periodic slowdown at any single position can be represented. A fixed stride would observe only one position. The probe measures selection cost alone. It cannot establish the performance of a live pipeline. A partial block can contribute zero or one observation, and rare events may still be missed.
