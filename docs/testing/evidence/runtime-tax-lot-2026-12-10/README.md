# Runtime tax-lot performance evidence — 2026-12-10

This compact packet supports the [performance review](../../../engineering/runtime-performance-tax-lot-review-2026-12-10.md). It records local synthetic development measurements, not production certification.

| Evidence | Contents |
|---|---|
| [Measurements](measurements.json) | All ten before/after cases: duration statistics, allocation and GC diagnostics |
| [Iteration samples](benchmark-samples.json) | All 400 final BDN Result samples: 20 overhead-adjusted iteration means per case per phase; zero Result samples discarded |
| [Financial cases](financial-tests.json) | All 241 matching test identities and outcomes: 241 passed before and after, zero failed/skipped; original counters and raw TRX hashes |
| [Before receipt](before-run.json) / [after receipt](after-run.json) | Exact source/binary hashes, environment, arguments and process diagnostics |
| [Dependency provenance](dependencies.json) | Cached assembly hashes and the boundary of the focused build evidence |
| [Validation summary](validation-summary.json) | Actual commands, outcomes, generation results and capacity limitations |
| [Raw archive manifest](raw-archive-manifest.json) | Archive identity and SHA-256/size for each full BDN export, original TRX and raw build/test log |
| [Overlap receipt](pr-overlap.json) | Refreshed open-PR changed-path evidence |

The full raw receipt archive is supplied separately with task completion. It is not committed and no public CI-artifact URL is claimed. The manifest pins its bytes; compact summaries do not replace full error/log detail. Normal hosted test artifacts remain a separate source of validation.

Reproduction uses the committed production, benchmark and xUnit sources. The focused local host recipes are [benchmark project](TaxLotBenchmarks.csproj.txt), [benchmark entry point](BenchmarkProgram.cs.txt), [test project](TaxLotTests.csproj.txt), and the [capture runner](measurement-runner.py). The [baseline adjustment source](baseline-adjuster.cs.txt) preserves the measured c9cad46 implementation. The full report explains the financial oracle, warm/shared-runner limitations, allocation tradeoff and commands.

Full Project includes Apply; their gains must not be added. The P95 values describe iteration means, not production request tails. The focused test assembly is named Meridian.Tests for compatibility but includes only the ten files listed in its project recipe.
