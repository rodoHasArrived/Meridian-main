# Intercompany close performance, 2026-12-23

**Reviewed baseline:** `origin/main` at `2acd52f67c6e6ae8e3bdfe91e69f024d735a81cf`. Synthetic engineering study; document ingestion excluded.

## Finding

Preparing the elimination draft at period close did not scale. With 500 intercompany journals it took 12 to 28 seconds. With 1,000 it had not finished after about four minutes. `ConsolidationService.BuildDraftAsync` attaches the whole source population to every proposed line. `AccountingJournalDraftService` then sorted that list again for each line and searched the merged list linearly for each link, so cost grew with lines × links².

The same workflow also repeated reads and scans for every journal line:

- The balance schedule and the governed consolidation read an arrangement history and a legal revision for each intercompany line. Each history read re-verifies a retained hash chain, and in PostgreSQL opens a connection.
- Attributions, reversal originals, posted eliminations and historical FX facts were found by linear scan.
- The confirmation summary behind the close gate computed the selected book's schedule again for every arrangement.

## Contract

- **Unchanged:** amounts, decimal scale and rounding, rows, matches, blockers, issues, evidence order and content hashes, refusal of ambiguous identities, scope and tenancy checks, leases, and staleness detection.
- **Lifetime:** every index and memo lives for one read. Nothing is shared between requests, and a refused or failed resolution is not retained.
- **Accepted timing difference:** a confirmation summary reads each book once. A posting that lands during the summary is reported by the next summary.
- **Rollback:** revert the commit. No data, schema, configuration or contract changed.

## Results

Linux 6.18, 4 vCPU Xeon 2.1 GHz, 15 GB, .NET 10.0.100 Release, tiered compilation off, warm process, 7 repetitions after 3 warmups unless noted. Ten affiliates, one arrangement each, up to 60 economic dates; one journal in five uses a legacy attribution and one in ten is reversed. Figures are medians.

| Workload | Baseline | Changed | Reads, baseline → changed |
| --- | ---: | ---: | ---: |
| Elimination draft, 250 journals and 50 fees | 3,462 ms (3 runs) | 25 ms | none |
| Elimination draft, 500 journals and 100 fees | 28,187 ms (1 run; 12.5 to 17.4 s with tiering on) | 51 ms | none |
| Elimination draft, 1,000 journals and 200 fees | not finished after about 4 minutes | 104 ms | none |
| Elimination draft, 5,000 journals and 1,000 fees | not attempted | 548 ms (5 runs) | none |
| Balance schedule, 2,000 journals, PostgreSQL 16 arrangement store | 3,064 ms (2,875 to 3,235) | 454 and 459 ms (424 to 519) | 4,400 → 601 |
| Balance schedule, 5,000 journals, in-memory store | 1,455 ms, 599 MB allocated | 277 ms, 108 MB | 11,000 → 601 |
| Governed consolidation, 5,000 journals and 1,000 fees, elimination already posted | 4,717 ms, 2,156 MB | 2,153 ms, 792 MB | 13,000 → 601 |

"Reads" counts arrangement histories; legal revisions fall by the same number. The consolidation baseline includes the draft fix, because the baseline cannot build the draft needed to populate the elimination book. Schedule hashes, draft lines, evidence links, matches and normalized consolidation evidence were identical between versions at every size both completed.

**Limits.** PostgreSQL ran on the same machine, so network latency is excluded; journals and legal agreements came from memory. The confirmation summary was checked by read count, not timed. An earlier fixture correlated counterparty with date and overstated the schedule gain; these figures use the corrected one. They are not production predictions.

Reproduce the in-memory workloads with:

```bash
dotnet run -c Release --project benchmarks/Meridian.Benchmarks -- --filter '*IntercompanyCloseBenchmarks*'
```

Regression tests assert read and enumeration counts, not wall-clock time.

## Opportunities reviewed

Only the first five were measured. The rest are source observations and need a baseline before any change. Each should be accepted only with identical outputs and a reproducible saving, and reverted otherwise.

| # | Workflow and evidence | Change, or a smaller alternative | Risk / effort |
| --- | --- | --- | --- |
| 1 | **Done.** Elimination draft evidence merge, `AccountingJournalDraftService` | Hash set, and skip the shared header list | Low / S |
| 2 | **Done.** Per-line arrangement reads, `IntercompanyBalanceScheduleService`, `ConsolidationService.Governed` | Resolve once per revision and date | Medium / S |
| 3 | **Done.** Posted elimination scans, `ConsolidationService.Matching` | Index balances by group | Medium / S |
| 4 | **Done.** Attribution, reversal and FX fact scans | Lookups that keep duplicates | Low / S |
| 5 | **Done, read count only.** Confirmation summary, `IntercompanyBalanceConfirmationService` | One schedule per book per summary | Low / S |
| 6 | Arrangement history is still read once per date | Reuse one history per arrangement; or resolve from a leased snapshot | Medium / S |
| 7 | Refused arrangements are asked for again on every line | Retain refusals for one read, after deciding how transient failures behave | Medium / S |
| 8 | Consolidation serializes large evidence several times for hashes | Hash one serialized form; or hash a stream | High, hashes are retained evidence / M |
| 9 | Each elimination line repeats every evidence link | Attach only the line's own sources | High, changes retained evidence / M |
| 10 | Obligation monitor builds the whole schedule twice to detect change | Compare source versions first | High, staleness control / M |
| 11 | Backtest and paper fills, `StrategyRunFillAttribution.Compare`, scans all orders for each symbol and side | Group once | Low / S |
| 12 | Strategy review queue, `StrategyRunReviewQueueService`, counts folded runs for each listed run | Count by group once | Low / S |
| 13 | Reporting positions, `PostgresLedgerJournalStore.ReportingOpenPositions`, filters all lots for each account | Lookup by account | Low / S |
| 14 | Servicer statement import, `DirectLendingServicerStatementService`, searches every retained batch for each position row | Hash set of row hashes for the scope | Low / S |
| 15 | Coupon recognition, `BondCouponRecognitionClosingHistory`, rebuilds each period's prefix for each row | One ordered pass per period | Medium / M |
| 16 | Holdings import, `HoldingsReconciliation`, filters all diagnostics for each row | Lookup by row number | Low / S |
| 17 | Package validation, `PortableDataPackager.Validation`, searches the manifest for each archive entry | Dictionary that keeps the first path | Low / S |
| 18 | Quality report, `DataQualityReportGenerator`, filters gaps, errors and anomalies for each symbol | Group by symbol | Low / S |
| 19 | Journal file staging, `JournalFileStaging`, filters all issues for each unattributed row | Lookup by row number | Low / S |

**Next, in order:** 11 and 13 (large populations, low risk), 6, 14, then 8. Startup, WPF, browser rendering, streaming and cross-workload interference were not measured in this pass; the [December 10 portfolio](runtime-performance-opportunities-2026-12-10.md) remains the queue for them.
