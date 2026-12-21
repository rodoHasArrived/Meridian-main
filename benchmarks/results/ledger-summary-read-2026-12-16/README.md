# Strategy-run ledger summary on December 16, 2026

`LedgerReadService.BuildSummaryAsync` builds the strategy-run ledger read model with Security Master
enrichment. The browser and WPF workstations reach it through the strategy-run ledger, portfolio,
reconciliation and Security Master workbench reads. Three costs grew faster than the run:

- **Identity requests compared every trial-balance line with every accounting position.** For each
  symbol and financial-account line, `BuildLookupRequests` composed a key string for *every*
  accounting position to find that line's positions, so the request build cost lines × positions
  and allocated a string per pair. The positions are now grouped by the same key once per summary,
  with the same case-insensitive comparer, keeping position order.
- **Each line's identity was read from Security Master on its own.** The ledger read issued one
  current-security read per line with a security id. It now uses the existing
  `IBatchSecurityReferenceLookup` contract the same way `PortfolioReadService` already does:
  ids are prepared in bounded groups of 256 (`ICurrentSecurityBatchReader.MaxBatchSize`) and each
  request is still validated individually. A prepared miss takes the same identifier fallback.
- **The position projector re-posted the whole journal.** `StrategyPositionAccountingProjector`
  posted every journal to a fresh ledger just to read account balances, although the caller already
  held the `Ledger` those journals came from. A new `Project(IReadOnlyLedger, ...)` overload skips
  that replay for a concrete `Ledger` and accumulates the balances itself, in journal order exactly
  as the replay did. Any other `IReadOnlyLedger`, and the existing journal overload, still post
  every journal and fail on an invalid population as before.

Baseline: `origin/main` at `fed90d9b`.

## Results

One run before and two after on the same host, same build settings and same command. The before
run used the new benchmark against the unchanged `origin/main` sources. The intermediate run has
only the identity index and batch lookup. The second after run (rerun) is on the final sources and
shows the run-to-run spread on this host.

Host: Intel Xeon 2.30 GHz, 4 cores, Ubuntu 24.04 container, .NET 10.0.100, Release, BenchmarkDotNet
0.15.8 in-process toolchain, `warmupCount 2, iterationCount 10`. This is a shared development VM;
compare the ratios, not the absolute times.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*LedgerSummaryReadBenchmarks*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

| Benchmark | Size | Before | Identity index + batch | After | After (rerun) | Change (first after) | Allocated before | Allocated after |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `Final` | 250 symbols × 2 accounts, 5,000 journals | 47.16 ms ± 1.98 | 35.96 ms ± 0.62 | 21.72 ms ± 1.06 | 18.39 ms ± 0.32 | −54% | 43.04 MB | 12.84 MB |
| `AsOf` | same, cut at the midpoint | 39.62 ms ± 2.52 | 28.60 ms ± 0.94 | 23.06 ms ± 0.60 | 21.55 ms ± 0.20 | −42% | 40.16 MB | 15.18 MB |
| `Final` | 1,000 symbols × 2 accounts, 20,000 journals | 436.4 ms ± 26.7 | 243.5 ms ± 13.6 | 184.6 ms ± 11.6 | 151.9 ms ± 6.8 | −58% | 401.66 MB | 51.47 MB |
| `AsOf` | same, cut at the midpoint | 384.9 ms ± 7.9 | 203.9 ms ± 3.2 | 163.6 ms ± 2.8 | 151.6 ms ± 7.2 | −57% | 390.28 MB | 61.13 MB |

(± is the BenchmarkDotNet standard deviation over 10 iterations.) The two after runs differ by up to 18% in
time on this shared host; allocation is identical. Allocation per summary fell by 62–87%. Before,
4× the symbols cost 9.3× the time and allocation; after, 8.3–8.5× the time and 4.0× the
allocation. The remaining time growth was not attributed further (see "Not changed").

**Security Master reads per summary.** The benchmark lookup counts the reads a store-backed lookup
would issue. Every trial-balance line in the workload carries one security id.

| Size | Before | After |
|---|---|---|
| 500 lines (250 × 2) | 500 single-id reads | 2 batch reads |
| 2,000 lines (1,000 × 2) | 2,000 single-id reads | 8 batch reads |

The timings above answer from memory, so they exclude database time. With PostgreSQL behind
`SecurityMasterSecurityReferenceLookup`, each avoided read is a round trip; this was not measured
against a database here. Lines without a security id, and ids the batch does not return, still take
one identifier read each, as before.

**Workload.** `LedgerSummaryReadWorkload` builds a trading-policy ledger with one long position per
symbol in each of two financial accounts, bought on ten days, with complete native-unit and
currency evidence and a retained security id. The benchmark setup fails unless every trial-balance
security resolves, so the whole lookup path is measured. `AsOf` cuts the run at its midpoint, which
still replays the journal once into a historical ledger (unchanged).

**Unchanged path.** `StrategyPositionAccountingBenchmarks` measures the journal overload, which
still validates by posting every journal and reads that ledger's balances exactly as before. Its
allocation on the final sources (6.37, 35.72 and 143.87 MB at 100, 500 and 2,000 symbols) equals
the 2026-12-13 record; times are within host noise
([report](journal-overload-unchanged-report-github.md)).

## Financial equivalence

- `StrategyPositionAccountingProjectorEquivalenceTests` already keeps the pre-index projector
  verbatim. The seeded theory now also requires the ledger overload to return the identical
  positions, evidence references and basis text (value and scale). A new theory posts journals
  out of time order, so the ledger's own running totals and first-seen account order differ from
  journal order, and still requires identical output. Another test shows an `IReadOnlyLedger` that
  is not a `Ledger` is projected through the validating path, and a repeated journal still fails
  with `LedgerValidationException`.
- `LedgerReadServiceSecurityLookupEquivalenceTests` keeps the previous request build verbatim as an
  oracle and requires the identical canonical requests, in order, over ten seeded populations
  (native trade journals and metadata-only journals, case- and whitespace-variant symbols and
  accounts, missing accounts, missing, empty, conflicting and unresolvable ids, with and without an
  as-of cut). It also requires the batch and single-read lookups to produce the identical summary,
  and that 258 identities are prepared as groups of 256 and 2 with no single-id reads. Switching
  the new index to an ordinal comparer fails 5 of its 11 cases.

Why the projector shortcut is safe: `Ledger` is sealed and admits a journal only through `Post`,
which runs `LedgerInterop.ValidateJournalEntry` and the balance check before indexing it; a bound
ledger adds policy checks. The replay used an unbound ledger, which runs only those first two
checks, so it could not reject a concrete ledger's journal. Balances are summed line by line in
journal order from zero, so each decimal total is accumulated in the same order as the replay.

## Not changed

- The `AsOf` path still posts the cut journal into a new ledger so balances reuse the ledger's
  validation and normal-balance rules.
- `PortfolioReadService.BuildLookupRequests` still filters every accounting position for each
  symbol, comparing strings without allocating. It was not measured here.
- Per-account work inside the projector, the journal line projection and remaining GC pressure at
  20,000 journals were not attributed further.

Raw reports: [before](before-report-github.md),
[identity index and batch only](after-identity-index-and-batch-report-github.md),
[after](after-report-github.md), [after rerun](after-rerun-report-github.md).

## Correction (2026-12-20)

The workload's synthetic security ids hashed to about ten distinct codes, so the absolute times
above include dictionary collision cost that production ids do not incur. The before/after
comparisons used the same fixture on both sides. See
[ledger-summary-fixture-ids-2026-12-20](../ledger-summary-fixture-ids-2026-12-20/README.md).
