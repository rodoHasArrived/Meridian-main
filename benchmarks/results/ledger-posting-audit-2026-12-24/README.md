# Ledger posting audit check on December 24, 2026

Baseline: `origin/main` at `1e3aca05`. PostgreSQL 16.16 on the same host with default settings (loopback
TCP, `shared_buffers=128MB`), .NET 10.0.0, Release, 4-vCPU Xeon 2.10 GHz Linux container, 15 GB.

## Finding

Every durable posting, period save and automation-grant change first verifies the whole ledger audit
chain while holding its lock. It hashes every retained audit event, then compares every retained
journal and leg with the snapshot in its event. The cost therefore grows with the life of the ledger:
one post took 1.0 s with 1,000 journals retained and 10.8 s with 10,000, and other posts wait for it.

`EXPLAIN ANALYZE` of the comparison (9.7 s at 10,000 journals) put 6.2 s in one filter. The retained
snapshot was cast from text to `jsonb` inside a per-column filter, so it was parsed about 20 times for
each journal.

## Change

| Step | Comparison query, 10,000 journals |
|---|---:|
| Before | 9.7 s |
| Parse each snapshot once per row | 4.2 to 4.5 s |
| Accept a journal that still renders to exactly its retained text; compare the rest column by column | 1.3 to 1.6 s |

The hash check also stopped decoding each snapshot to a string and encoding it again. It hashes the
UTF-8 bytes PostgreSQL sends. This is most of the allocation saving.

**What is still checked.** Everything: each event and link, the head, the genesis inventory, and every
journal, leg, period, close event and grant, on every post. Equal text means equal columns, values and
legs, so the shortcut cannot accept a journal the full comparison would refuse. No hash, stored format,
message, lock, isolation level or schema changed, and nothing is cached.

## Results

`LedgerPostingAuditBenchmarks`: four legs and 12 lineage tags per journal, 6.5 KB per snapshot. Setup
chains the audit events with its own copy of the hash format and fails unless the store verifies all of
them. Means of 5 iterations before and 7 after, one warmup, same binaries except the storage assembly.

| Benchmark | Journals retained | Before | After | Change |
|---|---:|---:|---:|---:|
| `PostJournal` | 1,000 | 973 ms ± 28, 22.1 MB | 151 ms ± 5, 3.2 MB | −85% time, −86% allocated |
| `PostJournal` | 10,000 | 10,823 ms ± 1,616, 216.8 MB | 1,212 ms ± 22, 28.3 MB | −89% time, −87% allocated |
| `VerifyAudit` | 1,000 | 1,045 ms ± 60, 21.7 MB | 120 ms ± 2, 2.8 MB | −88% time |
| `VerifyAudit` | 10,000 | 9,059 ms ± 320, 216.3 MB | 1,253 ms ± 64, 27.8 MB | −86% time |

± is one standard deviation. Raw reports: [before](before-report-github.md), [after](after-report-github.md).

**Journals older than a later column.** When a ledger migration adds a journal or leg column, earlier
journals no longer render to their retained text and take the full comparison. With both tables given an
extra column, the query took 14.1 s before (one run) and 5.3 to 6.2 s after (three runs) at 10,000 journals.

**Limits.** One shared VM, synthetic journals, local database, warm cache, no concurrent posts. Query
rows are `psql` timings, not benchmark runs. These are not production predictions.

**Still open.** The cost still grows with retained journals: about 0.12 s per 1,000. See item 1 below.

## Reproduce

```bash
MERIDIAN_LEDGER_CONNECTION_STRING="<disposable database>" \
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*LedgerPostingAudit*" \
  --inProcess --memory --warmupCount 1 --iterationCount 5
```

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading only, with the timing
unverified. "Earlier" means carried over from the 2026-12-23 lists and not checked again. Accept each only with
identical outputs and a reproducible saving; revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Any ledger post | Measured: 6.2 of 9.7 s | Parse each snapshot once | Low, S | Done |
| B | Any ledger post | Measured: 4.3 to 1.4 s | Exact-text acceptance before the full comparison | Low, S | Done |
| C | Any ledger post | Measured: 217 MB per post | Hash snapshot bytes as received | Low, S | Done |
| 1 | Any ledger post | Measured: 1.2 s left at 10,000 journals | Verify only the head and new events on a post, and everything on a schedule and at close. The accounting-configuration chain already checks only its head on append. | High: an old edit would be found later, not by the next post / M | Needs an owner decision |
| 2 | Any ledger post after a column is added | Measured: 5.3 s on the full comparison | Remove later columns once per journal, then compare text | Medium, S | Next |
| 3 | Direct-lending batch with several journals | Source: `PostgresDirectLendingStateStore` appends each journal separately, and each append verifies everything | Verify once per transaction | Medium: must stay under the same lock / M | Next |
| 4 | Posting a journal with many lines | Source: one insert command per leg | `NpgsqlBatch` | Medium, S | Needs a baseline with network latency |
| 5 | Posting a journal with many lines | Source: the per-leg balance trigger adds up the whole entry for every leg | Rely on the per-entry seal trigger, which checks the same total | High: removes a database guard / S | Needs a baseline |
| 6 | Reading a period or book | Source: `CreateJournalEntryReadCommand` returns the entry's metadata again with every leg | Read entries and legs separately | Medium, M | Needs a baseline |
| 7 | Period-end open positions | Source: `ReportingOpenPositions` serializes both sides of every lot version | Compare the retained text first | Medium: evidence rule / S | Needs a baseline |
| 8 | Period-end open positions | Source: filters all lots for each account | Look up by account | Low, S | With 7 |
| 9 | Security Master conflict queue | Earlier: loads the universe and writes each conflict separately | Batch the writes | Medium, M | Next |
| 10 | Backtest and paper comparison | Source: `StrategyRunFillAttribution.Compare` filters all orders per symbol and side, then all pairs per symbol | Group once | Low, S | Needs a wide universe |
| 11 | Strategy review queue | Source: counts folded runs for each listed run | Count by group once | Low, S | Needs many runs |
| 12 | Servicer statement import | Source: searches every retained batch for each position row | Set of row hashes | Low, S | Needs a long history |
| 13 | Family office overview | Source: up to four awaited reads per account | Read in one batch | Low, M | Needs a baseline |
| 14 | Durable backtest journals | Earlier: every close stores the full input history | Reference one retained history | High: hash-chained format / M | Needs a format decision |
| 15 | Fund register review | Earlier: builds an input digest it does not use | Skip the digest | Medium, S | Deferred |
| 16 | Consolidation | Earlier: serializes large evidence several times for hashes | Hash one serialized form | High: retained hashes / M | Deferred |
| 17 | Statement and holdings imports | Earlier: diagnostics filtered per row | Look up by row | Low, S | Low value |
| 18 | Skipping journals verified earlier by the same process | Would leave almost no per-post cost | Track row versions | High: a cache that can hide an edit | Rejected |

**Ranked next:** 1 (once decided), 3, 2, 7 with 8, 9, 6. Startup, WPF, browser rendering, streaming and
interference between workloads were not measured in this pass.
