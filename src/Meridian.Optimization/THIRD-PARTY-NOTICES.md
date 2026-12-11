# Third-party component record — Meridian.Optimization

## HiGHS (via `Highs.Native`)

| Field | Value |
| --- | --- |
| Upstream repository | https://github.com/ERGO-Code/HiGHS |
| Package | `Highs.Native` 1.16.0 on nuget.org, published 2026-11-11 by ERGO-Code (package is repository-signed by nuget.org) |
| Upstream commit (from the package nuspec) | `f3f113d230429a8c0014b12ab0dd1a3847e58c55` |
| Package SHA-512 (NuGet cache) | `fWVYZGNTZ6RUtAYcTpY+Y3wqHiBCmPB5tQi82mDmvcXswWJs0+YbfqH2nqrTnVbXi55axARl0zufPB4wHhbR2Q==` |
| License | MIT (`LICENSE.txt` at the commit above; nuspec license expression `MIT`) |
| Copyright | Copyright (c) 2026 HiGHS |
| Contents used | `lib/netstandard2.0/Highs.Native.dll` (managed wrapper generated from `highs/interfaces/highs_csharp_api.cs`) and `runtimes/<rid>/native/highs.{dll,so,dylib}` for win-x64/x86/arm64, linux-x64/arm64, osx-x64/arm64 |
| Transitive dependencies | None declared (netstandard2.0 group is empty) |
| Integration mechanism | Native .NET package dependency, consumed only by `Solvers/HighsOptimizationBackend.cs` |
| Modification status | Unmodified. Meridian adds four `DllImport`s against the documented HiGHS C API (`Highs_versionMajor/Minor/Patch`, `Highs_githash`) to record the loaded runtime version |
| Redistribution obligations | Keep the MIT notice below with distributions that include the native library |
| Known restrictions | No mixed-integer QP; QP solver is active-set (convex only); the wrapper exposes no interrupt callback, so solves are bounded by `time_limit` rather than cancellation |
| Approximate footprint | ~7 MB native library per platform (≈61 MB for all RIDs in a portable build) |

### Upgrade procedure

1. Review the new release notes and the `highs_csharp_api.cs` diff at the new commit.
2. Update `Directory.Packages.props`, the `PackageVersion`/`UpstreamCommit` constants in
   `Solvers/HighsOptimizationBackend.cs`, and this file.
3. Run `dotnet test tests/Meridian.QuantScript.Tests --filter "FullyQualifiedName~Optimization"`.
   `Probe_ReportsReviewedHighsRuntimeVersionAndProvenance` fails if the loaded native runtime does
   not match the reviewed version, so a silent bump cannot pass.
4. Independent review is required for solver upgrades because they can change recommended weights
   and holdings.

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
