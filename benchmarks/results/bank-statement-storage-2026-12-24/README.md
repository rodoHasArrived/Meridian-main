# Bank and custodian statement storage on December 24, 2026

Baseline: `origin/main` at `f209bddd`. PostgreSQL 16.16 on the same host with default settings
(`shared_buffers=128MB`, `synchronous_commit=on`), .NET 10.0.0, Release, 4-vCPU Linux VM, 15 GB.

## Finding

1. **Reading a bank account's statements grew with the square of its history.** Bank reconciliation and
   balance reassessment check every retained close of the account. For each statement the query looked up
   its lines by `batch_id`. The only index that starts with that column skips lines without a source order,
   so PostgreSQL could not use it and read far more lines than the statement holds.
2. **Storing a statement sent one command per line**, each carrying up to about 2.5 KB of SQL to parse. On a remote
   database every line also waited for a round trip.

## Change

| Step | Before | After |
|---|---|---|
| Statement lines by batch | Partial index, not usable | Plain index on `batch_id` (migration `022`) |
| Storing bank and custodian lines | One command per line | One command per 1,000 lines, in the same transaction |

The conflict rules are the same SQL. A line identity repeated in one delivery starts a new command, so it is
still compared with its first occurrence. A refused line still rolls the whole statement back.

## Results

Medians with their range. Two warm-up runs, then the measured runs, with a full collection before each.

| Reading bank activity, 100 lines per statement | Before | After |
|---|---:|---:|
| 50 statements (n = 9) | 48.6 ms (30.0–54.2) | 27.2 ms (24.0–33.6) |
| 250 statements (n = 9) | 628 ms (562–832) | 46.6 ms (31.4–50.1) |
| 600 statements (n = 7 before, 9 after) | 3,465 ms (2,942–4,329) | 62.2 ms (59.5–100.8) |

| Storing one statement | Before | After | Allocated |
|---|---:|---:|---:|
| Bank, 1 line (n = 40) | 5.5 ms (4.3–7.8) | 4.8 ms (3.7–10.6) | 0.03 → 0.04 MB |
| Bank, 10 lines (n = 40) | 15.4 ms (11.6–24.9) | 5.7 ms (4.7–8.0) | 0.15 → 0.04 MB |
| Bank, 1,000 lines (n = 7) | 719 ms (696–766) | 38.9 ms (37.0–43.2) | 13.2 → 0.37 MB |
| Bank, 5,000 lines (n = 7) | 3,302 ms (3,245–3,733) | 227 ms (182–245) | 65.9 → 1.4 MB |
| Custodian, 1,000 lines (n = 7) | 598 ms (589–657) | 75.2 ms (70.2–108.3) | 11.7 → 6.2 MB |
| Custodian, 5,000 lines (n = 7) | 3,033 ms (2,932–3,334) | 228 ms (205–413) | 56.8 → 29.4 MB |
| Bank, 1,000 lines, database 2 ms away (n = 5) | 4,461 ms (4,328–4,562) | 60.6 ms (59.9–69.9) | |
| Custodian, 1,000 lines, database 2 ms away (n = 5) | 3,874 ms (3,795–4,054) | 116 ms (80–118) | |

One line costs the same within the noise. The two tables do not add up to one saving: they are different
operations. "2 ms away" is the local database behind a delaying proxy.

**Costs.** The index took 7.3 MB and 0.7 s to build for one million lines, beside a 129 MB table. The build
blocks writes to the table, not reads. The insert timings above include keeping the index up to date.

**Limits.** One shared VM, synthetic data, one account, warm cache and no concurrent work. The 600-statement
baseline was measured in one session only. CPU use and peak memory were not measured. These are not production predictions.

## Equivalence

- Both builds stored the same seeded statements. The digests of all 54,010 bank and 54,000 custodian rows,
  every column included, were identical.
- Tests cover statements longer than one command, unknown against zero values, refusal in the last command,
  repeated identities, feed supersession and a repeated source order. Another requires the same number of
  commands for 10 and 900 lines.
- **One difference.** If a command holds both a refused line and a later line that repeats a source order, the
  caller now gets the database error instead of the refusal. Publication then records `Retryable` rather
  than `Conflict`. Nothing is stored either way. No code path was found that can create such rows; it takes a
  manual edit.

## Reproduce

```bash
MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING="<disposable database>" \
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*BankStatement*" \
  --inProcess --memory --warmupCount 2 --iterationCount 7
```

The tables came from a small console harness over the same `BankStatementStorageWorkload`, which also hashed
the stored rows. Each run creates and drops its own schema.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading only, with the effect unverified.
"Earlier" means carried from an earlier dated list and not checked again. Accept each only with identical outputs
and a reproducible saving; revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Bank reconciliation and balance reassessment | Measured: 3.5 s at 600 statements | Index `batch_id`; or group all lines in one scan, which leaves the other by-batch reads slow | Low, S | Done |
| B | Bank statement import and feed delivery | Measured: 0.7 ms per line | Set-based insert; or `NpgsqlBatch`, which still parses each line's SQL | Medium, S | Done |
| C | Custodian statement import | Measured: 0.6 ms per line | As B | Low, S | Done |
| 1 | Account reconciliation run | Source: `PostgresFundAccountService.ReconcileAccountAsync` loads every bank line the account ever had to find one date | Read only the statements that can hold the date, keeping corrections | Medium: superseding statements / M | Next |
| 2 | Bank activity read | Source: it checks every close to decide whether one statement is current | Check only that date | Medium: authority rule / S | Next, if A is not enough |
| 3 | Custodian import | Source: each line's JSON holds its descriptive fields twice; still 6 KB allocated per line | Store them once | Medium: retained format / M | Deferred |
| 4 | Replacing the partial unique index with a full one | Measured: same size, 39 MB per million lines, and would serve A alone | Keep both, 7 MB more | Medium: drops a guard's index, needs a policy waiver / S | Rejected |
| 5 | Open account breaks | Source: reads runs once per account, but no screen was found that uses it | Batch the reads | Low, S | Rejected: no user effect |
| 6 | Automated fills | Earlier: loads the account's whole cash history for one balance (DL-36) | Sum in SQL | Medium: accounting read / M | Next |
| 7 | Direct-lending batch | Earlier: verifies the whole ledger per journal | Verify once per transaction | Medium, M | After #4759 and #4769 |
| 8 | Lending and journal rows | Source: still one insert per row (DL-37) | Set-based inserts | Medium: row counts and sequences / M | After #4769 |
| 9 | Journals with many legs | Earlier: 3.2 s for 4,000 legs in a trigger (DL-38) | Check once per journal | High: a posting guard / S | Needs a decision |
| 10 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events | High: later detection / M | Needs an owner decision |
| 11 | Period-end open positions | Source: serializes both sides of each lot version and filters all lots per account | Compare text first; look up by account | Medium, S | Needs a baseline |
| 12 | Security classification drift report | Earlier: one query per active security (DL-44) | Batch by id list | Low, M | Next |
| 13 | Security Master conflict queue | Earlier: one write per conflict | Batch the writes | Medium, M | Next |
| 14 | Hosted backtest studies | Earlier: lists the data root for every run | Check once per study | Medium: readiness check / S | After #4733 |
| 15 | Host startup | Measured in open PR #4777 | – | – | Left to that PR |
| 16 | Live ingest | Measured in open PRs #4730 and #4732 | – | – | Left to those PRs |

**Ranked next:** 1, 6, 12, 7, 11. Browser rendering, WPF interaction (needs Windows) and interference between
workloads were not measured in this pass.
