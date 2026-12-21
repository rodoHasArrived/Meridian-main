# Ledger summary benchmark fixture ids on December 20, 2026

The 2026-12-16 pass left one item open: at 1,000 symbols, `LedgerSummaryReadBenchmarks` cost
8.3–8.5× the 250-symbol time for 4× the work, and the remainder was not attributed. This pass
attributes it to the benchmark fixture, not the product.

Baseline: `origin/main` at `c5390856`. No product source changes in this pass.

## Finding

`LedgerSummaryReadWorkload.SecurityId` built each synthetic security id from the symbol index:
bytes 0–3 held `index + 1` and bytes 8–11 held `0x5EC0_0000 + index`. `Guid.GetHashCode` is the
XOR of the id's four 32-bit words, so the hash was `(index + 1) ^ (0x5EC0_0000 + index)`. The low
bits of `(index + 1) ^ index` take only a handful of values, and the whole population folded into
about ten hash codes.

Security ledger accounts carry the security id, and `LedgerAccount.GetHashCode` hashes it. Every
dictionary keyed by a security account (the ledger's own account totals, and the projector's
account totals and journal index) then degraded to a linear scan within a bucket, so the benchmark
grew quadratically where the product does not.

Production security ids do not have this shape. Security Master mints them with `Guid.NewGuid()`,
and the deterministic ids in `src/` are SHA-256 or MD5 digests. A search of `src/` for
`new Guid(` with structured integer arguments found none. The other benchmark fixtures were checked:
they draw ids from a seeded `Random` or use `new Guid(i + 1, …)` with constant remaining words,
which hash to distinct values.

## Fix

- `SecurityId(symbol)` is now the first 16 bytes of the SHA-256 digest of
  `ledger-summary-benchmark:{symbol}`. It stays deterministic, and the in-memory lookup still
  derives the same id from the symbol.
- `GlobalSetup` now fails if the synthetic ids hash to fewer than 99% distinct codes, so a
  degenerate fixture cannot report a result again.

## Isolated effect (same process, interleaved)

These numbers come from a scratch harness that builds the benchmark's security accounts with the
old and new ids. It times ten passes of `TryGetValue` plus an indexer set into a
`Dictionary<LedgerAccount, decimal>`, which is the projector's per-line pattern. The table shows the
median of 31 runs, averaged over 3 interleaved rounds.

| Symbols × 2 accounts | Distinct hash codes, old ids | Distinct hash codes, new ids | Old ids | New ids |
|---|---:|---:|---:|---:|
| 250 (500 accounts) | 16 | 500 | 1.72 ms | 0.40 ms |
| 1,000 (2,000 accounts) | 20 | 2,000 | 23.46 ms | 1.59 ms |
| 2,000 (4,000 accounts) | 22 | 4,000 | 89.26 ms | 3.38 ms |

With the old ids, 4× the accounts cost 13.6× and 8× the accounts cost 52×. With the new ids the
cost grows linearly.

## Benchmark before and after the fixture change

All runs used the same host, the same product code and the same command. The host was an Intel
Xeon 2.30 GHz with 4 cores, running .NET 10.0.100 in Release with BenchmarkDotNet 0.15.8, the
in-process toolchain, `warmupCount 2` and `iterationCount 10`. It is a shared VM.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*LedgerSummaryReadBenchmarks*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

| Benchmark | Size | Index-derived ids | Digest ids, run 1 | Digest ids, run 2 | Digest ids, final sources |
|---|---|---:|---:|---:|---:|
| `Final` | 250 × 2 | 19.65 ms | 16.54 ms | 15.78 ms | 14.56 ms |
| `AsOf` | 250 × 2 | 19.51 ms | 17.90 ms | 16.37 ms | 18.61 ms |
| `Final` | 1,000 × 2 | 123.71 ms | 87.37 ms | 66.46 ms | 91.29 ms |
| `AsOf` | 1,000 × 2 | 139.53 ms | 88.41 ms | 86.42 ms | 104.57 ms |

Allocation is the same in every run: 12.84 / 15.18 / 51.47 / 61.13 MB, ±0.01 MB. Hash collisions
cost probe time, not allocation. At 1,000 symbols, `Final` fell from 123.7 ms to between 66 and
91 ms, a 26–46% reduction. The digest-id runs differ by up to 37% among themselves, which is host
noise, so their 1,000-to-250 ratios (4.2×, 5.3× and 6.3×) are too noisy to quote as a scaling
figure. The isolated table above is the precise measure of the collision cost. Reports:
[before](before-index-derived-ids-report-github.md),
[after, run 1](after-digest-ids-run1-report-github.md),
[after, final](after-digest-ids-report-github.md).

**Correction to the 2026-12-16 record.** Its absolute times and its "8.3–8.5× for 4× the work"
were measured with the degenerate ids. Its before/after ratios came from the same fixture on both
sides, so they compare like with like. They still include the collision cost, though, in the ledger
the workload posts to and in the dictionaries keyed by security account.

## Optimization tried and rejected

With the corrected fixture, a thread-time trace of `BuildSummaryAsync` at 2,000 symbols showed
`StrategyPositionAccountingProjector.IsValuation` running up to four times per journal. It ran
twice in `LedgerReadService` and twice per position account in the projector. The trace also
showed two hash lookups per line in the projector's indexes. A change collapsed this to one
valuation pass per summary and one per account, removed the per-key delegate, and used
`CollectionsMarshal.GetValueRefOrAddDefault`. It cut allocation by 3% (51.47 → 49.87 MB). Timing
did not resolve on this host:

| Harness, 1,000 × 2, median of 40 | Before, round 1 | After, round 1 | Before, round 2 | After, round 2 |
|---|---:|---:|---:|---:|
| `BuildSummaryAsync` (no lookup) | 62.95 ms | 62.47 ms | 72.38 ms | 48.84 ms |
| `Project(ledger)` | 38.90 ms | 46.49 ms | 50.79 ms | 42.20 ms |

A BenchmarkDotNet rerun pair also swapped order: `Final` at 1,000 symbols ran 66.5 ms before and
93.2 ms after. With no reproducible gain, the change was reverted rather than kept as unmeasured
complexity.

## Not changed

- At 1,000 symbols, `StrategyPositionAccountingProjector.Project` is still about half of the
  summary. It projects a position per security account, and its work grows with the journal.
- `AsOf` still re-posts the cut journal into a historical ledger.
