# Preserve fund balance precision

Migration 023 expands the six balance fields into a separate, append-only table keyed by the existing snapshot UUID. The account and its tenant still come from the parent. Both projection and exception tables hold internal evidence. Give no reporting login direct access to them.

## Expand and capture

Deploy migration 023 before the writer. Creating the foreign keys takes SHARE ROW EXCLUSIVE on the snapshot table, blocking concurrent writes briefly. A two-second lock timeout aborts the migration on contention and applies through the runner transaction, including any later pending fund-account scripts. There is no rewrite of snapshots, journals, audit records or hashes.

In the expansion build, each accepted insert with six representable amounts writes both representations atomically. The existing `numeric(24,6)` fields remain authoritative during expansion. New `Observed` rows hold source decimals through ten places, including nulls and negative amounts. The parent still bounds the integer range. PostgreSQL rejects a value that overflows the parent after rounding. Replayed snapshot IDs cannot attach an observation or replace evidence.

During capture only, an observation with any amount finer than ten places goes to `account_balance_precision_exceptions` in the same transaction. The exception retains all six source decimals without scale coercion. Its compatibility mirror remains readable. Backfill skips these IDs and the parity gate counts them separately. Any exception blocks cutover pending a decision on precision. Never infer lost digits from the six-place mirror.

## Backfill and compare

Run `database/operations/check_balance_snapshot_amounts.sql` through psql with `-X -v schema=fund_accounts` as the maintenance owner. Inventory missing IDs against the rollout timestamp and retained sources before classifying them as six-place history. The parity query scans the tables under ACCESS SHARE. It prints counts without financial values.

Use a fresh autocommit transaction per batch. Start at NULL and supply the returned `through_id` as the next UUID. Stop at zero examined rows. Persist the cursor only after commit. A retry of the same batch is safe. Each call examines at most the requested number (1 through 5,000), holds row locks only through commit and skips existing projections. It never updates the parent. Sweep again after old writers have drained to catch UUIDs that committed behind the cursor.

```sql
select * from fund_accounts.backfill_balance_snapshot_amounts(null, 500);
```

`Legacy6` means the original six-place value, including any historical rounding. Repeat the parity check. Require zero missing rows, zero precision exceptions, zero mismatched mirrors and zero mismatched backfills. Stop on an exception or a discrepancy and keep reading the parent. Do not edit an observation to make the check pass.

## Switch to exact reads and writes

1. Rehearse both migrations on a populated disposable restore. Complete the sweep, drain old writers and compare the six amounts across accounts, currencies and timestamps. Test treasury cash ladders, reconciliation thresholds and close evidence. An earlier observation, including an over-scale exception, never changes the accounting result of its parent. For a fresh installation the empty-history gate is immediate.
2. Apply migration 024 in a maintenance window. Adding a non-null flag with a constant default needs ACCESS EXCLUSIVE on the snapshot table through commit. Supported PostgreSQL versions avoid a table rewrite. The two-second lock timeout limits lock acquisition. A failure rolls back the DDL. Verify that every pre-switch flag is false and that a retry of a historical ID leaves its flag untouched. No journal, posting hash or prior snapshot amount is recalculated.
3. Run the new store only after 024. The ordinary writer and transactional bank sync both reject any amount that would require rounding beyond ten places. Exact trailing zeroes are valid. An identical retry of a capture-only precision exception is a no-op only when the authorized account, ID, metadata, timestamps and all six retained source amounts agree. The compatibility mirror still limits the integer range. Both writes must succeed in one transaction. An exact parent without a matching observation or with a different six-place mirror fails at commit. The service needs SELECT and INSERT on both relations and no right to alter protected evidence or disable triggers.
4. Latest and history reads use all six exact values only when the winning insert set the flag. They preserve nulls and reject a missing exact record. Earlier parents, including pre-switch observations and backfilled rows, always retain their stored six-place results. Check old IDs and the first new IDs through each caller. Compare legacy and exact reads on a disposable restore before enabling production traffic. Keep deployment and accounting approval records together.

## Contract and recovery

After the rollout and rollback window, the owner can execute `select fund_accounts.activate_exact_balance_writes()` once to prohibit new six-place-only snapshots. This explicit step adds the `new_snapshots_require_exact_amounts` check under a short ACCESS EXCLUSIVE lock. It applies to new inserts and updates. It is deliberately NOT VALID so the old six-place records remain intact. Never validate it over the historical population or backfill the flag. Retain the old representation for historical evidence. No source columns are dropped.

If a read discrepancy appears, stop dependent publication, set the .NET AppContext switch `Meridian.Storage.UseLegacyBalanceSnapshotReads` to true and restart affected readers together. This emergency mode reads the compatibility copy, including for new snapshots, and therefore can change downstream numbers. Do not republish prior results. Diagnose and compare the retained exact observations before resuming. The writer still preserves precision and rejects lossy input. Before the contract step the old binary can also write the six-place format. After it, reverting the writer requires a new reviewed forward migration to drop the new check under ACCESS EXCLUSIVE with traffic drained. Re-sweep legacy IDs afterwards. Never delete or alter an observation, a migration, an applied checksum or historical accounting output.

Run `bash database/tests/balance_snapshot_upgrade.sh` for synthetic populated upgrades, rollback, backfill resumption, parity, capture-only history, mismatched or missing exact records, migration reapplication and contract activation and reversal. The script interrupts the disposable PostgreSQL process during an uncommitted write. After restart it checks the exact value, rounded mirror, exception and active write constraint. It repeats the checks in a fresh database after a custom-format dump and restore.
