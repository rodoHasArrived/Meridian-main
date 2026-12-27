# Bank views and position coverage that loaded a whole history, December 25, 2026

Baseline: `origin/main` at `d8a92add4`. PostgreSQL 16 on the same host with default settings, .NET 10.0.0,
Release, 4-vCPU Linux VM, 15 GB. This follows [bounded reads](../bounded-reads-2026-12-25/README.md) and takes
the first three items it ranked next.

## Finding

1. **Four bank views loaded every bank line an account ever had.** The fund bank view needs the latest close, the
   latest movement and a count. The balance review needs one statement. The transfer trace and the cash-flow view
   need a window of days. The trace and the fund view do this for each account in turn.
2. **A general-ledger export with open positions loaded every journal of the book up to the date**, to total the
   accounts that carry lots. Cash and other accounts were loaded too, then ignored.

## Change

| Read | Before | After |
|---|---|---|
| Four bank views | All lines of the account | The statements and feed lines that can decide the answer |
| Open-position coverage | All journals of the book, totalled in memory | PostgreSQL totals accounts with canonical lots. Only journals of other instrument assets are read, because their role depends on their evidence |

`BankStatementEvidenceScope` names the question, and the store picks header dates first. A picked date is read whole,
with every revision, because a correction can move a line out of the window. The existing closing-balance rules still
choose between them. No rule moved to SQL.

## Results

Medians, one per round, with the range over both rounds. The builds ran in turn, after three warm-up runs (two for
positions), with a full collection before each run. Allocation is from the last run.

| Read | Before | After | Allocated |
|---|---:|---:|---:|
| Fund bank view, 600 statements of 100 lines (n = 18) | 146 and 142 ms (104–163) | 13 and 10 ms (10–17) | 24 → 0.1 MB |
| Balance review, same (n = 18) | 160 and 140 ms (106–169) | 21 and 12 ms (12–23) | 23 → 0.1 MB |
| Transfer trace lines, 35 days, same (n = 18) | 145 and 140 ms (109–178) | 21 and 15 ms (13–44) | 27 → 1.8 MB |
| Cash-flow lines, 30 days, same (n = 18) | 131 and 136 ms (99–161) | 21 and 17 ms (16–40) | 27 → 1.5 MB |
| Open-position export, 3,000 lots, 9,001 journals (n = 10) | 789 and 685 ms (643–878) | 475 and 563 ms (459–987) | 238 → 157 MB |

At 60 statements the first two took 34–42 ms before and 4 ms after. **The two window reads did not get faster there**:
the trace took 50 and 33 ms before and 36 and 41 ms after, the cash-flow lines 32 and 22 ms before and 31 and 32 ms
after. Their window covers half of that history, so there is little to leave out.

The open-position gain is moderate, and single runs overlap. Most of the remaining time reads and compares the
retained versions of each lot. These rows are different operations and do not add up.

**Costs.** No index, migration, cache or setting was added. The count in the fund view still reads the account's index,
and the cash-flow view still filters all lines by value date in the database, so both still grow slowly.

**Tried and replaced.** The first version checked every statement for lines before picking a date. It cost 7 ms at 60
statements. Only the newest candidates are checked now.

**Limits.** One shared VM, synthetic data, warm cache, one session. The bank account holds daily statements and no
feed lines. The trace and cash-flow rows time the bank read and its rule, not the whole page. CPU, peak memory and
concurrent work were not measured. These are not production predictions.

## Contract and equivalence

- **Unchanged:** amounts, rounding, revisions, competing batches, feed coverage, currency matching, tenant scope,
  cut-offs, blocker texts and their order. The export retains the blockers, so their order matters.
- Both builds gave identical digests for every workload above.
- `BankEvidence_DecidesEveryQuestionAsTheWholeHistoryDoes` compares every rule's answer from the bounded read and from
  the whole history, over three seeded histories, 23 dates and three window lengths. The histories hold corrections,
  equal revisions that compete, feeds, two currencies, lines booked outside their statement and statements without lines.
- `InventoryCoverage_EqualsTheTotalsOfTheWholeJournalHistoryAtEveryCutoff` restates the old rule over every journal and
  compares blockers in order at 54 cut-offs.
- Ten deliberate errors in the new queries each failed one of these tests: a dropped correction, a dropped covering
  statement (by booking and by value date), an empty newest statement, a dropped observation date, a lost blocker order,
  unread unproven accounts, a one-sided total, and an ignored accounting or posting cut-off.
- **One difference.** An export no longer parses journals that cannot affect its coverage, unless they fall in the
  reported period. A damaged old cash journal therefore no longer stops the export. Every posting still verifies it.
- **Rollback:** revert the commit. No data, schema or setting changed.

## Reproduce

```bash
export MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING="<disposable database>"
export MERIDIAN_LEDGER_CONNECTION_STRING="$MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING"
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --inProcess --memory \
  --filter "*BankStatementReadBenchmarks*" "*OpenPositionSnapshot*"
```

The table came from a small console harness over the same workloads, built once from each version and run in turn. It
also hashed the results. Each run creates and drops its own schema.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading only, with the effect unverified. "Earlier"
means carried from an earlier dated list and not checked again. Accept each only with identical outputs and a
reproducible saving; revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Fund bank view | Measured | Read the newest statements and a count; or keep a summary row | Medium: ambiguous statements / S | Done |
| B | Balance review | Measured | Read the reviewed statement | Medium / S | Done |
| C | Transfer trace | Measured | Read the window and what covers it | Medium: superseding statements / M | Done |
| D | Cash-flow view | Measured | The same, by value date | Medium / M | Done |
| E | Open-position coverage | Measured | Total in SQL what needs no evidence | High: role rules / M | Done |
| 1 | Lot history in the same export | Measured: most of the 0.5 s left | Compare retained text first; an earlier try saved about 10% | Medium: evidence rule / S | Needs a better idea |
| 2 | Security Master scoped rebuild | Source: `SecurityMasterRebuildOrchestrator` reads each projection back alone | Batch reader | Low, S | Next |
| 3 | Direct-lending batch | Earlier: verifies the whole ledger per journal | Verify once per transaction | Medium, M | Next, after #4813 |
| 4 | Hosted backtest studies | Source: preflight lists the data root for every run | Check once per study | Medium: readiness check / S | Next |
| 5 | Ledger amount provenance | Source: a full break-queue read per linked case | Read the queue once per request | Low, S | Next; few links per amount |
| 6 | Fund views | Source: latest balance is read once per account | Batch by account | Low, S | Next for remote databases |
| 7 | Plaid sync with shared accounts | Source: loads every bank line to look for legacy row ids | Look the ids up | Low, S | Next; rare path |
| 8 | Plaid migration | Source: loads every bank line once | None | – | Rejected: runs once |
| 9 | Bank line list endpoint | Source: returns every line without a limit | Page it | Medium: contract change / M | Needs a decision |
| 10 | Security Master conflict queue | Earlier: one write per conflict | Batch the writes | Medium, M | Next |
| 11 | Fill cash check | Earlier: grows with cash lines | Start from a checkpoint | High / M | Needs a design |
| 12 | Fill posting | Earlier: verifies the ledger for each of its posts | Verify once per fill | High: posting guard / M | Needs a decision |
| 13 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events | High: later detection / M | Open in #4813 |
| 14 | Journals with many legs | Earlier: 3.2 s for 4,000 legs in a trigger (DL-38) | Check once per journal | High / S | Needs a decision |
| 15 | Accounting-date filters | Earlier: a JSON expression no index serves (DL-39) | Stored date column | Medium: immutable journals / M | Needs a design |
| 16 | Order durability and blotter updates | Open in #4860 | – | – | Left to that PR |

**Ranked next:** 2, 4, 3, 6, 5. Browser rendering, WPF interaction (needs Windows), streaming and interference between
workloads were not measured in this pass.
