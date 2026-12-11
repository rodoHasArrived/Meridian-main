# Optimization numerical admission probe

This bounded, synthetic microprobe compares the complete new admission boundary (normalization,
Math.NET EVD, residuals, orthogonality and diagnostics) with the prior shifted Cholesky check.
It reuses the production Optimization project and adds no benchmark package. It is separate from
the full application BenchmarkDotNet suite so it can run without compiling application hosts.

```bash
dotnet run --project benchmarks/Meridian.Optimization.Probe -c Release > admission-probe.json
```

The JSON records first-call latency, warmed median/minimum/maximum elapsed time, current-thread
allocation bytes, runtime/platform, and a negative control. The legacy check is copied for
measurement from `OptimizationProblem.MatrixChecks` at
`b4c642ce4ae16a7c7e3a678830e0eb335618fa66`; it is never used by production optimization.
Each synthetic covariance is a common-factor outer product plus positive diagonal risk.

This is a local microbenchmark, not a throughput guarantee: it excludes process startup,
HiGHS solving, dataset acquisition and UI rendering. It includes all numerical-admission overhead.
Shared-host scheduling and JIT affect timing; no speedup is claimed. Recorded results and their
interpretation belong in the [acquisition assessment](../../docs/engineering/open-source-acquisition-2026-12-10/README.md).
