# Reads that loaded a whole history for one answer, December 25, 2026

Baseline: `origin/main` at `9f501e3da`. PostgreSQL 16 on the same host with default settings, .NET 10.0.0,
Release, 4-vCPU Linux VM, 15 GB.

## Finding

Three reads took more as history grew, although the answer they give does not.

1. **Every automated fill** loaded each journal that ever touched the account's cash, to total one balance.
2. **Every account reconciliation run**, which also follows each broker sync, loaded every bank line the account
   ever had, to use one statement date.
3. **The classification drift report** sent one query per active security.

## Change

| Read | Before | After |
|---|---|---|
| Fill cash check | All journals with a cash line, totalled in memory | One total per account identity, summed by PostgreSQL |
| Account reconciliation, and the bank lines beside a provider reconciliation | All lines, filtered by statement date in memory | Filtered by the same header date in the query |
| Drift report | One query per security | One query per 256 securities, with the reader the rebuild already uses |

## Results

Medians, with the range over both rounds. The builds ran in turn, two rounds each, after three warm-up runs, with a
full collection before each run. The two medians are one per round.

| Read | Before | After | Allocated |
|---|---:|---:|---:|
| Fill cash check, 901 journals (n = 14) | 57 and 63 ms (53–74) | 6.4 and 6.3 ms (4.9–25.8) | 7.9 → 0.02 MB |
| Fill cash check, 9,001 journals (n = 14) | 260 and 267 ms (223–310) | 41 and 33 ms (29–63) | 77.0 → 0.01 MB |
| Account reconciliation, 60 statements of 100 lines (n = 18) | 71 and 61 ms (56–82) | 8.5 and 8.2 ms (7.4–9.6) | 2.6 → 0.1 MB |
| Account reconciliation, 600 statements of 100 lines (n = 18) | 145 and 165 ms (132–194) | 5.8 and 5.6 ms (4.6–7.2) | 22.7 → 0.1 MB |
| Drift report, 1,000 securities (n = 10) | 390 and 423 ms (361–490) | 153 and 158 ms (133–204) | 30.6 → 27.5 MB |
| Drift report, 5,000 securities (n = 10) | 2,010 and 2,251 ms (1,763–2,267) | 535 and 480 ms (465–638) | 153 → 135 MB |
| Drift report, 1,000 securities, database 2 ms away (n = 3, one round) | 3,656 ms (3,617–3,670) | 179 ms (167–218) | 30.6 → 27.5 MB |

"2 ms away" is the local database behind a delaying proxy. The rows are different operations and do not add up.

**Tried and removed.** Period-end open positions compare each lot version with the one before it by parsing and
serializing both. Comparing the retained text first cut allocation from 238 to 175 MB at 3,000 lots, but the time
only from 888 and 980 ms to 798 and 878 ms, with overlapping ranges. That did not justify touching an evidence
rule. The benchmark stays, as the baseline for opportunity 1.

**Costs.** No index, migration, cache or setting was added. The database now does the summing: the fill check
still reads every cash line of the account, so it still grows, about seven times more slowly.

**Limits.** One shared VM, synthetic data, warm cache, no concurrent work, one session. Peak memory and CPU use were
not measured. The fill rows time the cash check alone. A fill also posts to the ledger, which took about
1.2 s per post at 10,000 journals when [last measured](../ledger-posting-audit-2026-12-24/README.md), so a whole
fill gets faster by much less than the check. If PR #4820 lands, posting stops growing that way. These are not production predictions.

## Contract and equivalence

- **Unchanged:** amounts, rounding, account identity, accounting-date and posting-time cut-offs, currency proof,
  tenant scope, statement revisions, refusals and their messages. No activity is still not a zero balance.
- Both builds gave identical digests for every workload above: balances, reconciliation outcomes and drift entries.
- `LedgerAccountActivityTests` compares the database total with the full-history total for six accounts that
  share a name or differ only in spelling, at four cut-offs, over 60 seeded journals. It also covers lines
  without currency detail, lines in another currency, another tenant and another book.
- The statement-date read must return what the shared header rule selects, in the same order, for corrections, feeds
  and lines booked on other dates. It runs against the PostgreSQL and in-memory services.
- An event stream that cannot be read fails its group, which is then read one security at a time. The report counts
  exactly that stream, as before.
- **One difference.** The fill check no longer parses unrelated fields of old journals, so a journal with damaged
  metadata no longer stops the fill at this step. On this baseline the post that follows still verifies every
  retained journal before it writes. Open PR #4820 moves that check to a schedule, where such damage is still found.
- **Rollback:** revert the commit. No data, schema or setting changed.

## Reproduce

```bash
export MERIDIAN_LEDGER_CONNECTION_STRING="<disposable database>"
export MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING="$MERIDIAN_LEDGER_CONNECTION_STRING"
export MERIDIAN_SECURITY_MASTER_CONNECTION_STRING="$MERIDIAN_LEDGER_CONNECTION_STRING"
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --inProcess --memory \
  --filter "*LedgerPositionHistoryBenchmarks*" "*ReconcileAccount*" "*ClassificationDriftReport*"
```

The tables came from a small console harness over the same workloads, built once from each version and run in turn.
It also hashed the results. Each run creates and drops its own schema.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading only, with the effect unverified.
"Earlier" means carried from an earlier dated list and not checked again. Accept each only with identical outputs
and a reproducible saving; revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Automated fill cash check | Measured | Total in SQL; or read only cash lines | Medium: accounting read / S | Done |
| B | Account reconciliation run | Measured | Filter by statement date | Medium: superseding statements / S | Done |
| C | Classification drift report | Measured | Existing batch reader | Low, S | Done |
| D | Period-end open positions | Measured: about 10% faster, within the noise | Compare text first; look lots up by account | Medium: evidence rule / S | Removed |
| 1 | Period-end open positions | Measured: 0.9 s at 9,001 journals. Source: it loads every journal of the book to total carrying accounts | Total in SQL the lines whose role does not depend on metadata | High: role rules / M | Next |
| 2 | Fund bank view | Source: `ReadFundBankSnapshotsAsync` loads every bank line of every account for the latest line and a count | Read the latest statement and count in SQL | Medium: ambiguous statements / M | Next |
| 3 | Bank balance review, cash-transfer trace, Plaid sync | Source: each loads every bank line of an account | Read by statement; the trace needs superseding statements | Medium, M | Next |
| 4 | Fill cash check | Measured: still grows with cash lines | Start from the last balance checkpoint | High: must prove currency for the skipped lines / M | Needs a design |
| 5 | Fill posting | Source: a fill with a commission and fees makes one post for each, and each post verifies the ledger | Verify once per fill | High: posting guard / M | Needs an owner decision |
| 6 | Security Master scoped rebuild | Source: reads each rebuilt projection back one at a time | Batch reader | Low, S | Next |
| 7 | Security Master conflict queue | Earlier: one write per conflict | Batch the writes | Medium, M | Next |
| 8 | Ledger amount provenance | Earlier: full break-queue read per evidence pointer (DL-44) | Read the queue once per request | Low, S | Next |
| 9 | Open account breaks | Earlier: reads runs once per account, no screen found | Batch the reads | Low, S | Rejected: no user effect |
| 10 | Direct-lending batch | Earlier: verifies the whole ledger per journal | Verify once per transaction | Medium, M | Next |
| 11 | Lending and journal rows | Earlier: one insert per row (DL-37) | Set-based inserts | Medium, M | Needs a baseline |
| 12 | Journals with many legs | Earlier: 3.2 s for 4,000 legs in a trigger (DL-38) | Check once per journal | High: a posting guard / S | Needs a decision |
| 13 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events | High: later detection / M | Open in #4813 and #4820 |
| 14 | Hosted backtest studies | Earlier: lists the data root for every run | Check once per study | Medium: readiness check / S | Next |
| 15 | Accounting-date filters | Earlier: a JSON expression no index serves (DL-39) | Stored date column | Medium: immutable journals / M | Needs a design |
| 16 | Stored charts, quality scores, dedup memory | Measured in open PR #4832 | – | – | Left to that PR |

**Ranked next:** 2, 1, 6, 10, 8. Browser rendering, WPF interaction (needs Windows), host startup, streaming and
interference between workloads were not measured in this pass.
