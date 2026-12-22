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

## Expected-shortfall integration mode

The optional `expected-shortfall` mode measures the complete production allocation workflow,
including input capture, the HiGHS solve, original model verification and independent decimal
financial verification. It preserves the default numerical-admission probe above.

```bash
dotnet build benchmarks/Meridian.Optimization.Probe -c Release -m:1 -nodeReuse:false -p:UseSharedCompilation=false
dotnet run --project benchmarks/Meridian.Optimization.Probe -c Release --no-build --no-restore -- expected-shortfall > expected-shortfall-probe.json
```

The fixture generator has version `seeded-common-plus-idiosyncratic-return-grid-v1` and base seed
`20261220`. It creates 8-asset/64-scenario and 32-asset/256-scenario joint return matrices. Each
scenario has an explicit probability, and a fully invested USD portfolio has asset and aggregate
group constraints. The fixed data cutoff is December 20, 2026; all data is labelled synthetic.
The output retains the generator inputs, confidence, financial budgets, solver tolerances,
calculation version and actual runtime/package identity.

The first complete 8-by-64 call is reported separately as cold latency within the process.
Each size then receives three warmups and nine measured solves. Median, minimum and maximum
elapsed times and current-thread managed allocation bytes are reported with all measured
statuses, allocation/scenario/check counts and verified objectives. A failed verification or
unavailable solver remains visible and makes the process exit nonzero; no partial financial
result is treated as a successful benchmark sample.

Fixture generation and process startup are outside the timer. Managed allocation excludes
native solver memory and work on other threads. Shared-host scheduling, JIT and native thread
scheduling affect results. This is a reproducible local measurement, with no claim of comparative
speedup, production capacity or worst-case execution time. Recorded results and limitations belong
in the [2026-12-20 acquisition assessment](../../docs/engineering/open-source-acquisition-2026-12-20/README.md).

For a numerical failure investigation, `expected-shortfall-diagnostics` runs the same 32-by-256
fixture once and emits the original LP, native primal/dual vectors, original financial inputs and
compensated per-coordinate stationarity residuals. It also reports the local dual-term magnitude
and the historical eight-ULP zero-cost allowance for comparison; these diagnostics never change
the production verification decision. This is a synthetic capture, with no account data.

```bash
dotnet run --project benchmarks/Meridian.Optimization.Probe -c Release --no-build --no-restore -- expected-shortfall-diagnostics > expected-shortfall-diagnostics.json
```
