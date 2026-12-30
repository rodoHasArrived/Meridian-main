# Journal accounting date index

This is an optional rollout for installations with frequent short civil-date searches. Schedule the migration separately from enabling the application switch. Migration 105 builds the index whenever the ledger runner applies it, even when the switch is off. Land the normalized posting identity migration 104 first.

## Decide whether to deploy

Run `bash database/experiments/journal_accounting_date.sh` from the repository root. The script uses an isolated PostgreSQL 16.14 container, 50,000 synthetic journal headers, four aggregates and 900 posting days. It varies explicit, missing and malformed effective dates, compares predicate truth for every header, checks the original row JSON and rolls the DDL back. It uses the baseline header schema and global sequence, omitting the rest of the store. It measures a header selection and a separate append to a copy of the table before and after the index. It does not measure end-to-end posting.

One run on a shared build host produced the following observations. Each cell compares the baseline with the candidate. Timing is the median of four measured executions after a warmup. Blocks are the minimum shared hits plus reads, counting repeated touches. WAL is the minimum reported by PostgreSQL. These numbers depend on cache state, hardware and concurrent activity.

| Workload | Execution ms | Shared blocks | WAL bytes |
|---|---:|---:|---:|
| One day | 128.424 → 0.768 | 834 → 127 | 0 → 0 |
| 28 days | 112.931 → 20.952 | 834 → 181 | 0 → 0 |
| Wide range | 191.444 → 378.426 | 834 → 965 | 0 → 0 |
| Append 1,000 headers | 77.573 → 93.299 | 10,068 → 12,065 | 539,685 → 619,850 |

The extra writes and poor broad-range result matter. Require representative disposable-database plans and acceptable append, index build, WAL, replication and recovery budgets before adopting this migration. Inspect the share of malformed dates. They stay on the compatibility path. If the write interruption does not fit the maintenance window, defer the migration and leave the switch disabled.

## Rollout

1. **Expand.** Verify the existing ledger migration history and take a tested backup. Drain writers. The runner applies `V_ledger_105__journal_accounting_date.sql` in one transaction. The two-second lock timeout bounds lock acquisition. It does not limit build time. A regular index build holds a SHARE lock on journal entries until commit. Reads can continue. Inserts, updates and deletes wait.
2. **Backfill.** PostgreSQL populates the expression index during that scan and maintains it on append. No journal row is updated. No new attribute enters whole-row JSON, journal content hashes or replay. Canonical ISO dates use the civil date. Absent or space-only values use the UTC posting day. Noncanonical text maps to a null projection and still undergoes the original comparison. Check index validity, refresh statistics, compare ordered journal IDs, totals and hashes, and verify function execution privileges for application roles that use the switch.
3. **Switch.** Once every reader database and replica has the migration, enable the .NET AppContext switch `Meridian.Storage.UseIndexedJournalDateRanges` in a canary and restart that reader. Compare read results and write costs again. Only inclusive windows of 1–31 days with finite Npgsql bounds get the extra predicate. The original text predicate remains authoritative. Unbounded, reversed, wide and DateOnly endpoint windows retain the old path.
4. **Contract.** Retain the source metadata and compatibility predicate indefinitely for legacy and malformed values. There is no shadow column or source field to remove. Replacing the date semantics or changing the immutable function requires a new migration and a rebuilt index.

## Recovery

An interrupted transaction rolls the DDL back. Confirm runner history before retrying with writers drained. For read discrepancies, disable the switch and restart all enabled readers. This leaves the physical index and its write cost in place. To retire it after all consumers have reverted, use a new forward migration during a maintenance window to drop the index and then the function, checking dependents first. A transactional index drop needs an ACCESS EXCLUSIVE lock on the table. Never change the original migration or rewrite journal metadata to repair an index.
