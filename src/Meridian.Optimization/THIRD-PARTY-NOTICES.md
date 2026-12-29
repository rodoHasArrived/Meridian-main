# Third-party component record — Meridian.Optimization

## HiGHS (via `Highs.Native`)

| Field | Value |
| --- | --- |
| Upstream repository | https://github.com/ERGO-Code/HiGHS |
| Package | `Highs.Native` 1.16.1 on nuget.org, published 2026-12-02 by ERGO-Code (package is repository-signed by nuget.org) |
| Upstream commit (from the package nuspec) | `ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da` |
| Package SHA-512 (NuGet cache) | `4zLSRI0PLIKpg6C9qbDVEuSoF/BCJeH8X6pH2RK6QKwJxsEeuKXzOtfaZuYlXyyy9OtJ2bpkPGK6p+8GXE86Nw==` |
| License | MIT (`LICENSE.txt` at the commit above; nuspec license expression `MIT`) |
| Copyright | Copyright (c) 2026 HiGHS |
| Contents used | `lib/netstandard2.0/Highs.Native.dll` (managed wrapper generated from `highs/interfaces/highs_csharp_api.cs`) and `runtimes/<rid>/native/highs.{dll,so,dylib}` for win-x64/x86/arm64, linux-x64/arm64/arm, osx-x64/arm64 |
| Transitive dependencies | None declared (netstandard2.0 group is empty) |
| Integration mechanism | Native .NET package dependency, consumed only by `Solvers/HighsOptimizationBackend.cs` |
| Upstream capabilities used | Dual simplex/IPM (LP), active-set QP, and branch-and-cut MIP (`highs/mip/HighsMipSolver.cpp` at the commit above). Consumers: minimum variance, cash-flow matching, asset-liability dedication, `LotRelief/LotReliefOptimizer` (integer lot quantities), and `Portfolio/ExpectedShortfallPortfolio` (probability-weighted scenario LP). |
| Modification status | Unmodified. Meridian adds four `DllImport`s against the documented HiGHS C API (`Highs_versionMajor/Minor/Patch`, `Highs_githash`) to record the loaded runtime version |
| Redistribution obligations | Keep the MIT notice below with distributions that include the native library. The exact upstream text is also retained in `THIRD-PARTY-NOTICES.HiGHS.txt`, copied to build output and package content. |
| Known restrictions | No mixed-integer QP; QP solver is active-set (convex only). The inspected wrapper supports `run(CancellationToken)`; Meridian's current adapter calls `run()` and bounds solves by `time_limit`, then discards cancelled results. Binding cooperative interruption is separate follow-up work. |
| Measured package footprint (2026-12-20) | NuGet archive 24,305,393 bytes; linux-x64 native library 7,269,144 bytes; all eight RID native assets 67,314,428 bytes. No native dependency is added by the expected-shortfall workflow. |

### Upgrade procedure

1. Review the new release notes and the `highs_csharp_api.cs` diff at the new commit.
2. Update `Directory.Packages.props`, the `PackageVersion`/`UpstreamCommit` constants in
   `Solvers/HighsOptimizationBackend.cs`, and this file.
3. Run `dotnet test tests/Meridian.QuantScript.Tests --filter "FullyQualifiedName~Optimization"` and
   `dotnet test tests/Meridian.Optimization.Tests` (includes the lot-relief MIP and dominance suite).
   `Probe_ReportsReviewedHighsRuntimeVersionAndProvenance` fails if the loaded native runtime does
   not match the reviewed version, so a silent bump cannot pass.
4. Independent review is required for solver upgrades because they can change recommended weights
   and holdings.

### Expected-shortfall acquisition (2026-12-20)

The new workflow reuses the unmodified pinned LP solver, model loading, status reporting and dual
evidence through the existing adapter. Exact source references are
[`highs_csharp_api.cs`](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs),
[`Highs.cpp`](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/lp_data/Highs.cpp),
[`TestLpSolvers.cpp`](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/check/TestLpSolvers.cpp),
and the [`Highs.Native` package template](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/nuget/Highs.csproj.in).
The package and license were re-inspected for this batch. No dependency version changes or new
runtime packages are introduced. Riskfolio-Lib and PyPortfolioOpt source informed the reviewed
financial formulation; their code is not copied, linked or executed. Meridian supplies its own
typed input admission, model translation, weighted-tail verification, provenance and QuantScript
entry point. See the [assessment](../../docs/engineering/open-source-acquisition-2026-12-20/README.md)
for the source/reuse distinction, measurement and validation limits.

Regression ownership: `ExpectedShortfallPortfolioTests`, `ExpectedShortfallFailureTests`,
`ExpectedShortfallGeneratedTests`, `ExpectedShortfallPrecisionTests`, and the two isolated-worker expected-shortfall cases in
`ScriptRunnerTests`. Review probability/confidence semantics, original decimal/currency constraints,
source-availability declarations and the distinction between analytical allocation and authority.

### Whole-unit allocation (2026-12-22)

`WholeUnitAllocator` reuses the same pinned branch-and-cut solver as lot relief; no version or package
changes. PyPortfolioOpt's MIT-licensed
[`DiscreteAllocation.lp_portfolio`](https://github.com/PyPortfolio/PyPortfolioOpt/blob/a6638d2e06dae6f444fd022cfd4b3c528902a85b/pypfopt/discrete_allocation.py)
informed the absolute-deviation formulation; its code is not copied, linked or executed. Regression
ownership: `WholeUnitAllocatorTests` (exhaustive enumeration of about 1,000 seeded cases) and the whole-unit case in `ScriptRunnerTests`.

### License text

```text
MIT License

Copyright (c) 2026 HiGHS

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Math.NET Numerics — managed symmetric eigendecomposition

Reviewed 2026-12-10. This is a production analytical input-validation dependency,
used by the existing optimization and QuantScript minimum-variance workflows.
It does not supply ledger postings, order authorization or an independent
certificate of global optimality.

| Field | Value |
| --- | --- |
| Upstream repository | [mathnet/mathnet-numerics](https://github.com/mathnet/mathnet-numerics) |
| Exact package and reviewed source | NuGet `MathNet.Numerics` **5.0.0**; upstream tag `v5.0.0` resolves to `4435308e1b0efcb40dc483140059a4e3a2204044`. The package nuspec identifies the repository but does **not** contain a source commit; the tag was inspected separately. |
| Package archive SHA-512 | `/Xe2FnBUMd5xpysjipVPBqKyhge2Lu04vTXRvHeRDSW6UKNkzqeVFnC5QUyyteoBGxGLoZIkB+IRE2x/kNEFtQ==` (NuGet package cache `.nupkg.sha512`). |
| Package integrity evidence | `dotnet nuget verify --all` succeeded for the downloaded package and reported a NuGet.org repository signature. This establishes signature/package integrity; an independently reproduced build linking the binary to the reviewed source was **not** performed. The verifier's signed-content hash and the archive SHA-512 above are different hash subjects. |
| License and copyright | MIT; [exact-version license](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/LICENSE.md), `Copyright (c) 2002-2022 Math.NET`. The nuspec license expression is `MIT`. |
| Incorporated package asset | Unmodified `lib/net6.0/MathNet.Numerics.dll`, resolved for Meridian's `net10.0` project. No upstream source files are copied into Meridian. |
| Exact implementation reused | [`ManagedLinearAlgebraProvider.Double.cs`](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Providers/LinearAlgebra/ManagedLinearAlgebraProvider.Double.cs): `EigenDecomp(true, ...)`, `SymmetricTridiagonalize` and `SymmetricDiagonalize`. The symmetric path supplies the Householder reduction and eigensystem algorithm. |
| Public API and integration owner | `ManagedLinearAlgebraProvider.Instance.EigenDecomp` is called directly by [`QuadraticMatrixAnalyzer`](QuadraticMatrixAnalysis.cs). Meridian owns input validation, normalization, the numerical error budget, independent residual/orthogonality checks and result admission. |
| Modification status | Unmodified package. Meridian's adapter and tests are original integration code; they are not described as copied upstream implementation. |
| Runtime selection | The adapter explicitly selects the managed provider. It does not change Math.NET's process-global provider and does not select or load MKL, OpenBLAS or another native provider. The actual assembly version is recorded and must equal `5.0.0.0`. |
| Transitive dependencies | The resolved `net6.0` dependency group is empty. The package's `.NETFramework4.6.1` group declares `System.ValueTuple` 4.4.0, but that group is not used by this integration. |
| Financial and numerical assumptions | Binary64 arithmetic, not exact decimal arithmetic. The supplied nonzero matrix is normalized by its maximum absolute entry. Relative symmetry is checked at `1e-12`; the analysis uses the symmetric average of entries within that tolerance. This analytical copy does not replace or modify the submitted financial coefficients. Eigenvalue, residual and orthogonality tolerances are reported explicitly. |
| No financial matrix repair | No diagonal shift, eigenvalue clipping, covariance shrinkage or replacement matrix is applied. A matrix outside the declared numerical admissibility criteria is refused. The all-zero matrix has an exact analytical shortcut and reports no loaded assembly version because no eigensolver is loaded or run. |
| Unavailability and failures | Missing/incompatible assembly loading produces an explicit `EngineUnavailable` result. Non-finite or non-real spectral evidence, excessive residuals and loss of orthogonality produce numerical failure. These outcomes do not silently fall back to the removed hand-written matrix test or admit a financial recommendation. |
| Security evidence | The scoped `dotnet list src/Meridian.Optimization/Meridian.Optimization.csproj package --vulnerable --include-transitive --format json` check returned no reported vulnerabilities from the configured NuGet source for the resolved graph on 2026-12-10. This is a point-in-time advisory query, not a full repository security audit or a guarantee that no vulnerability exists. |
| Redistribution obligations | Keep the MIT copyright, permission notice and disclaimer in distributions containing `MathNet.Numerics.dll`. The exact text is retained in [`THIRD-PARTY-NOTICES.MathNet.txt`](THIRD-PARTY-NOTICES.MathNet.txt), configured to copy to build output and package content. Installers must preserve it. No endorsement rights are asserted. |
| Upstream regression evidence | [`EvdTests.cs`](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics.Tests/LinearAlgebraTests/Double/Factorization/EvdTests.cs) includes identity, random symmetric matrix, singular-rank and solve scenarios. Its source was inspected; the upstream suite was not executed as part of this acquisition. |
| Meridian regression locations | [`QuadraticMatrixAnalysisTests.cs`](../../tests/Meridian.Optimization.Tests/QuadraticMatrixAnalysisTests.cs) uses closed-form spectra, reproducible Gram matrices, singular covariance, scale changes, invalid numerics, assembly unavailability and version evidence. [`OptimizationNumericalSafetyTests.cs`](../../tests/Meridian.Optimization.Tests/OptimizationNumericalSafetyTests.cs) covers financial allocation and non-finite objective/admission outcomes. Execution results belong in the assessment and PR; source presence alone is not a passing test result. |
| Review boundary | Level 2. Review the relative-symmetry mapping, eigenvalue/error budget, normalization, unchanged solver coefficients and financial scenario expectations. Meridian independently checks finite arithmetic, feasibility and objective arithmetic; global optimality remains solver-reported. Independent human review remains required before merge. |

### Math.NET upgrade procedure

1. Inspect the target release/tag, exact license, managed `EigenDecomp` implementation,
   runtime assets and dependency groups. Verify the package signature and record the
   new archive SHA-512; do not treat a repository signature as source-build reproducibility.
2. Update the central version in `Directory.Packages.props`, the reviewed package/source
   constants and assembly-version check in `QuadraticMatrixAnalysis.cs`, this record,
   the reference index and the redistributed MIT notice together. Keep managed-provider
   selection explicit; adding a native provider is a separate integration decision.
3. Regenerate the repository's applicable NuGet lock profiles and run the affected
   project build, `tests/Meridian.Optimization.Tests`, the existing integration tests in
   `tests/Meridian.QuantScript.Tests`, and the package vulnerability query. Re-run missing-assembly and unsupported-version
   scenarios as well as the financial fixtures.
4. Investigate changed eigenvalues, residuals, feasibility outcomes or recommendations
   against independent expectations. Do not widen a tolerance or repair covariance
   merely to accommodate a version change. Record any convention or policy change
   separately and obtain independent review before treating it as accepted behavior.
