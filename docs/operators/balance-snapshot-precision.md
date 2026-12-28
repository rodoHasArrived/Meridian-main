# Preserve fund balance precision

Migration 023 expands the six balance fields into a separate, append-only table keyed by the existing snapshot UUID. The account and its tenant still come from the parent. Both projection and exception tables hold internal evidence. Give no reporting login direct access to them.

## Expand and capture

Deploy migration 023 before the writer. Creating the foreign keys takes SHARE ROW EXCLUSIVE on the snapshot table, blocking concurrent writes briefly. A two-second lock timeout aborts the migration on contention and applies through the runner transaction, including any later pending fund-account scripts. There is no rewrite of snapshots, journals, audit records or hashes.

Each accepted insert with six representable amounts writes both representations atomically. The existing `numeric(24,6)` fields remain authoritative during expansion. New `Observed` rows hold source decimals through ten places, including nulls and negative amounts. The parent still bounds the integer range. PostgreSQL rejects a value that overflows the parent after rounding. Replayed snapshot IDs cannot attach an observation or replace evidence.

An observation with any amount finer than ten places goes to `account_balance_precision_exceptions` in the same transaction. The exception retains all six source decimals without scale coercion. Its compatibility mirror remains readable. Backfill skips these IDs and the parity gate counts them separately. Any exception blocks cutover pending a decision on precision. Never infer lost digits from the six-place mirror.

## Backfill and compare

Run `database/operations/check_balance_snapshot_amounts.sql` through psql with `-X -v schema=fund_accounts` as the maintenance owner. Inventory missing IDs against the rollout timestamp and retained sources before classifying them as six-place history. The parity query scans the tables under ACCESS SHARE. It prints counts without financial values.

Use a fresh autocommit transaction per batch. Start at NULL and supply the returned `through_id` as the next UUID. Stop at zero examined rows. Persist the cursor only after commit. A retry of the same batch is safe. Each call examines at most the requested number (1 through 5,000), holds row locks only through commit and skips existing projections. It never updates the parent. Sweep again after old writers have drained to catch UUIDs that committed behind the cursor.

```sql
select * from fund_accounts.backfill_balance_snapshot_amounts(null, 500);
```

`Legacy6` means the original six-place value, including any historical rounding. Repeat the parity check. Require zero missing rows, zero precision exceptions, zero mismatched mirrors and zero mismatched backfills. Stop on an exception or a discrepancy and keep reading the parent. Do not edit an observation to make the check pass.

## Switch and contract

This expansion keeps all accounting and reconciliation readers on the original fields. The switch is a separate accounting decision. Compare the exact and legacy values for each currency, account and timestamp first. Check reconciliation decisions, close evidence and retry behavior on a disposable restore. Historical reads must continue to use their recorded precision. A reader rollback returns to the parent without deleting observations. A writer rollback leaves gaps for a new sweep.

Contract only after every writer and reader has moved and the recovery window has closed. Enforce completeness for new rows and retain the old representation for historical evidence. Any removal of a column needs another reviewed migration, an ACCESS EXCLUSIVE window and a rehearsed restore. This change removes no data.

Run `bash database/tests/balance_snapshot_upgrade.sh` for the populated upgrade, rollback, resumption, parity and mutation checks on synthetic PostgreSQL.
