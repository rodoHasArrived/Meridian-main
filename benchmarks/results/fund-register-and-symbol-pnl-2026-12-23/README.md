# Fund unit register and symbol profit-and-loss on December 23, 2026

Baseline: `origin/main` at `861a15d23`.

## Findings

**Fund unit register.** `FundUnitRegisterState.View` answers a register read, the class list and every
register command, and each class in the capital liquidity ladder. It re-prices every approved dealing and
distribution and rebuilds every retained statement. Each of those re-validated the class's whole
movement history. Each statement also added up the whole class's holdings again for every investor
in every distribution. A class with 500 investors and ten years of monthly dealings took 17 seconds
per read.

**Symbol profit-and-loss in the general-ledger export.** `GeneralLedgerSymbolPnlBuilder.Build`
re-validated the approved close-price set for every symbol. The approval covers the whole set, so each check
serialized and hashed every price. Lots, disposals, securities and prices were also scanned
once per symbol or lot. At 400 symbols this sheet was most of the export's time.

## Change

1. `FundUnitMovementRegister.Normalize` returns a read-only list it recognizes. Given that list again
   for the same currency, it returns it without checking it again.
2. `FundUnitRegisterState` keeps its normalized movements until the next event. A dealing takes the
   units held before its date from them. A strike that leaves out an *earlier* dealing, or a history
   that contradicts itself later, is still normalized on its own.
3. `FundInvestorUnitStatementBuilder` works out holdings once per record date and groups flows by investor.
4. `GeneralLedgerSymbolPnlBuilder` checks the price approval once per export and looks up lots,
   disposals, securities and prices by key.

Nothing is cached between requests. The kept values live as long as one folded register or one export.
No calculation, rounding, digest, message or stored format changes.

## Equivalence

A harness ran the baseline and changed assemblies over the same seeded inputs and wrote each result
as JSON, or the exception type and message. All 24,305 outputs were byte-identical (about 2,200 of them
exceptions). They cover:

- 40 register histories with corrections, withdrawals, rejections, open proposals and, in a fifth of
  them, withdrawals or corrections that contradict later redemptions: views, reviews, strikes, allocations,
  statements, retention blockers and comparisons.
- 300 random movement and distribution sets, valid and invalid.
- 200 symbol books with mixed-case symbols and accounts, missing or tampered approvals, duplicate
  or missing securities, coverage blockers, closed lots and missing disposal evidence.

`FundUnitRegisterStateReuseTests` compares each reuse with the same activity priced on its own.
`GeneralLedgerSymbolPnlTests` adds hand-worked multi-symbol and multi-account books. Two tests assert
that allocation per entitlement and per symbol does not grow with the population. Both fail on the baseline.

## Measurements

Host: 4-vCPU Intel Xeon 2.10 GHz shared Linux container, 15 GB RAM, .NET SDK 10.0.100, Release, warm.
BenchmarkDotNet in-process, 2 warm-up and 10 measured iterations. Both runs used one benchmark build
with only the two changed assemblies swapped. Mean ± half the 99.9% confidence interval.

| Benchmark | Size | Before | After |
|---|---|---:|---:|
| `FundUnitRegisterBenchmarks.View` | 100 investors, 24 months, 20 orders | 53.8 ± 6.9 ms, 25.6 MB | 16.1 ± 1.1 ms, 12.8 MB |
| `FundUnitRegisterBenchmarks.View` | 250 investors, 60 months, 40 orders | 1,471 ± 178 ms, 290.6 MB | 151 ± 9 ms, 122.4 MB |
| `FundUnitRegisterBenchmarks.Statement` | 100 investors, 24 months, 20 orders | 17.3 ± 1.1 ms, 3.6 MB | 1.3 ± 0.3 ms, 0.8 MB |
| `FundUnitRegisterBenchmarks.Statement` | 250 investors, 60 months, 40 orders | 346 ± 4 ms, 19.6 MB | 4.7 ± 0.2 ms, 2.9 MB |
| `GeneralLedgerSymbolPnlBenchmarks.Build` | 100 symbols, 5 lots each | 55.0 ± 2.7 ms, 39.6 MB | 2.3 ± 0.2 ms, 1.8 MB |
| `GeneralLedgerSymbolPnlBenchmarks.Build` | 400 symbols, 5 lots each | 815 ± 36 ms, 606.9 MB | 10.6 ± 0.7 ms, 7.0 MB |

Larger sizes and the whole export came from the harness: one warm-up, a full collection before each
run, and the median of *n* runs.

| Operation | Size | Before | After |
|---|---|---:|---:|
| Fold and view | 500 investors, 120 months, 50 orders | 16,812 ms, 1,621 MB (n=3) | 749 ms, 576 MB (n=3) |
| Fold and state one year | 500 investors, 120 months, 50 orders | 2,533 ms, 71 MB (n=3) | 12 ms, 8.7 MB (n=3) |
| Whole general-ledger export | 400 symbols | 971 ms, 714 MB (n=7) | 268 ms, 118 MB (n=7) |
| Whole general-ledger export | 2,000 symbols | 18,637 ms, 15,510 MB (n=1) | 1,218 ms, 582 MB (n=3) |

Peak working set of the 2,000-symbol process fell from 1,051 to 700 MB, and of the largest register
process from 244 to 159 MB.

Limits:

- Synthetic data on one shared host. Compare ratios, not absolute times.
- The figures cover computing the result. They leave out reading, decoding and verifying
  retained register events, the export's database reads, HTTP, and rendering.
- The harness times are higher than BenchmarkDotNet's at the same size because it warms up once.
- Added memory is one array of movements per folded register and one lookup per population per export.

## Other opportunities reviewed

"Measured" means measured in this pass. "Seen in source" means confirmed by reading, with no timing.
Ranked by expected effect, confidence, effort and risk.

| # | Opportunity | Evidence | Smaller alternative | Risk and effort | Decision |
|---|---|---|---|---|---|
| 1 | Reuse normalized movements across a register's reviews and statements | Measured: 1.5 s per view at five years | Cap history (hides activity) | Low, small | Done |
| 2 | Work out holders once per record date | Measured: nearly all of a 346 ms statement | Cheaper fold only | Low, small | Done |
| 3 | Validate a price approval once per export | Measured: most of an 815 ms sheet | None | Low, small | Done |
| 4 | Look up lots, disposals, securities and prices by key | Measured together with 3 | Leave the scans | Low, small | Done |
| 5 | Review an activity without building its input digest | Seen in source: each review sorts and hashes the whole history and then ignores the digest; the largest view still allocates 576 MB | Reuse one digest prefix | Medium: a result without its digest must not escape | Next |
| 6 | Compare lot versions without serializing both | Seen in source: two JSON strings per lot version in `PostgresLedgerJournalStore.ReportingOpenPositions` | Compare references first | Medium: evidence rule | Needs a database baseline |
| 7 | Group open lots by account in the same reader | Seen in source: accounts × lots | None | Low, small | With 6 |
| 8 | Hash the export dataset as a stream | Measured: 582 MB still allocated at 2,000 symbols; the share of the hash was not isolated | Pool the buffer | Low, medium | Next |
| 9 | Build class capital events once per book read | Seen in source: `FundUnitRegisterService.Compare` rebuilds every class's events for each class | None | Low, small | Next |
| 10 | Index receipts by call in `FundCapitalLiquidityLadder` | Seen in source: calls × receipts | None | Low, small | Needs a large fund |
| 11 | Set of accounting symbols in `ReconciliationRunService` | Seen in source: positions × accounting positions, twice per run | None | Low, small | Needs a baseline |
| 12 | Index allocations by receipt in `LoanCashReconciliation` | Seen in source: receipts × allocations per loan | None | Low, small | Low value: one loan |
| 13 | Group journals by period in `BondCouponRecognitionClosingHistory` | Seen in source: whole history filtered, and one period read, per closing entry | Group only | Medium, small | Needs a long history |
| 14 | Index diagnostics by row in the holdings rejection file | Seen in source: rejected rows × diagnostics | None | Low, small | Needs a large bad file |
| 15 | Index flows by time in `StrategyPositionAccountingProjector` | Seen in source: journals × flows, only for asset events | None | Low, small | Low value |
| 16 | Keep register views between requests | Would avoid all remaining work | HTTP validators | High: stale or cross-scope authority | Rejected |
| 17 | Index `BrokerCustodianMatchingPipeline.Match` | Seen in source: quadratic, but only tests call it | Remove it | Low | Rejected: no user effect |

Not examined with measurements in this pass: cold startup, streaming, PostgreSQL plans, browser rendering,
and WPF interaction (needs Windows).

## Reproduce

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*FundUnitRegister*" "*GeneralLedgerSymbolPnl*" --inProcess --memory --warmupCount 2 --iterationCount 10
```
