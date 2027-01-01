# Preserve fund balance precision

Migration 023 expands the six balance fields into a separate, append-only table keyed by the existing snapshot UUID. The account and its tenant still come from the parent. Both projection and exception tables hold internal evidence. Give no reporting login direct access to them.

## Expand and capture

Deploy migration 023 before the writer. Creating the foreign keys takes SHARE ROW EXCLUSIVE on the snapshot table, blocking concurrent writes briefly. A two-second lock timeout aborts the migration on contention and applies through the runner transaction, including any later pending fund-account scripts. There is no rewrite of snapshots, journals, audit records or hashes.

In the expansion build, each accepted insert with six representable amounts writes both representations atomically. The existing `numeric(24,6)` fields remain authoritative during expansion. New `Observed` rows hold source decimals through ten places, including nulls and negative amounts. The parent still bounds the integer range. PostgreSQL rejects a value that overflows the parent after rounding. Replayed snapshot IDs cannot attach an observation or replace evidence.

During capture only, an observation with any amount finer than ten places goes to `account_balance_precision_exceptions` in the same transaction. The exception retains all six source decimals without scale coercion. Its compatibility mirror remains readable. Backfill skips these IDs and the parity gate counts them separately. Any exception blocks cutover pending a decision on precision. Never infer lost digits from the six-place mirror.

## Backfill and compare

Rehearse on a disposable restore first. Configure a verified maintenance service outside the repository, with a direct connection to the intended primary and a distinct login with full visibility. Keep credentials in the secret manager. Supply the database, login and schema from the approved change record independently of the service configuration. Set `EXPECTED_STAGE` to `023` for an expansion-only deployment and `024` once migration 024 has run, including later releases. Check migration receipts and checksums with the runner first. The batch and strict check require the expected filenames and compatible schema objects. Keep `verify_balance_snapshot_stage.sql` beside both files and use `-f` so psql resolves that include. Use a fresh psql session for each command. These examples use Bash.

```bash
set -euo pipefail
target=(-XqAt -v ON_ERROR_STOP=1 -v schema=fund_accounts
        -v stage="${EXPECTED_STAGE:?}" -v database="${EXPECTED_DATABASE:?}" -v operator="${EXPECTED_LOGIN:?}")
export PGSERVICE="${MAINTENANCE_SERVICE:?}"
check=database/operations/check_balance_snapshot_amounts.sql
sweep=database/operations/advance_balance_snapshot_backfill.sql
psql "${target[@]}" -f "$check"
psql "${target[@]}" -v batch_size=500 -f "$sweep"
```

The first command reports seven counts under ACCESS SHARE. It scans all three tables, so budget a separate statement timeout and read window for the inventory. The second previews one UUID window without writing. Each batch takes ACCESS SHARE on the parent before checking the flag. Inserts require ROW EXCLUSIVE on the projection and FK checks take key-share locks on parent rows through commit. Lock acquisition fails immediately on a conflicting parent DDL lock. Other lock waits are capped at two seconds and individual batch statements at 30 seconds. Run one worker. Stop on sustained replica lag, WAL or disk pressure, unexpected row counts, a wrong identity or any failed command.

Inventory missing IDs against the rollout timestamp and retained sources before classifying them as six-place history. If an exact parent lacks its `Observed` row, recover that evidence from a verified backup. Never infer the source from the mirror. Stop on any precision exception and seek an accounting decision. Obtain owner approval for the write window and batch size before adding `apply=1`.

```bash
# Leave AFTER_ID empty on the first pass. Use only a previously confirmed cursor on resume.
after_id=${AFTER_ID:-}
while true; do
    result=$(psql "${target[@]}" -v batch_size=500 -v after_id="$after_id" -v apply=1 -f "$sweep")
    IFS='|' read -r applied examined eligible copied exceptions through_id <<<"$result"
    [[ $applied == t && $eligible == "$copied" && $exceptions == 0 ]] || exit 1
    [[ $examined != 0 ]] || break
    [[ -n $through_id && $through_id != "$after_id" ]] || exit 1
    printf 'Committed %s of %s examined through %s\n' "$copied" "$examined" "$through_id"
    after_id=$through_id
done
psql "${target[@]}" -v require_ready=1 -f "$check"
```

Choose a batch size from 1 through 5,000. Each invocation examines at most that many rows. The result identifies write mode, rows examined, eligible, copied, exceptional and the last examined UUID. An empty window ends the pass. In write mode the result arrives only after commit. Record confirmed cursors in a protected operator log. Retry a failed or ambiguous batch from the previous confirmed UUID. Existing projections and exceptions are skipped. `Legacy6` preserves the stored six-place value, including historical rounding. Neither the parent nor the exact flag changes.

Drain old writers and repeat from an empty cursor to catch commits behind the prior window. Require a successful `require_ready=1` check after the final sweep and again after switching. This gate fails on stage disagreement, orphaned evidence, unknown provenance, missing rows, precision exceptions, mismatched mirrors, mismatched historical copies and exact flags without an `Observed` projection. A zero exit status describes one consistent snapshot. Hold the writer drain across the decision. Stop on failure, retain the previous read path and investigate the source. Never edit an observation to force parity.

Run `bash database/tests/balance_snapshot_sweep.sh 16` and repeat with `17` to check preview, identity guards, cursor replay, late commits, damaged restores and the strict gate on isolated synthetic data.

## Switch to exact reads and writes

1. Rehearse both migrations on a populated disposable restore. Complete the sweep, drain old writers and compare the six amounts across accounts, currencies and timestamps. Test treasury cash ladders, reconciliation thresholds and close evidence. An earlier observation, including an over-scale exception, never changes the accounting result of its parent. For a fresh installation the empty-history gate is immediate.
2. Apply migration 024 in a maintenance window. Adding a non-null flag with a constant default needs ACCESS EXCLUSIVE on the snapshot table through commit. Supported PostgreSQL versions avoid a table rewrite. The two-second lock timeout limits lock acquisition. A failure rolls back the DDL. Verify that every pre-switch flag is false and that a retry of a historical ID leaves its flag untouched. No journal, posting hash or prior snapshot amount is recalculated.
3. Run the new store only after 024. The ordinary writer and transactional bank sync both reject any amount that would require rounding beyond ten places. Exact trailing zeroes are valid. An identical retry of a capture-only precision exception is a no-op only when the authorized account, ID, metadata, timestamps and all six retained source amounts agree. The compatibility mirror still limits the integer range. Both writes must succeed in one transaction. An exact parent without a matching observation or with a different six-place mirror fails at commit. The service needs SELECT and INSERT on both relations and no right to alter protected evidence or disable triggers.
4. Latest and history reads use all six exact values only when the winning insert set the flag. They preserve nulls and reject a missing exact record. Earlier parents, including pre-switch observations and backfilled rows, always retain their stored six-place results. Check old IDs and the first new IDs through each caller. Compare legacy and exact reads on a disposable restore before enabling production traffic. Keep deployment and accounting approval records together.

## Contract and recovery

After the rollout and rollback window, the owner can execute `select fund_accounts.activate_exact_balance_writes()` once to prohibit new six-place-only snapshots. This explicit step adds the `new_snapshots_require_exact_amounts` check under a short ACCESS EXCLUSIVE lock. It applies to new inserts and updates. It is deliberately NOT VALID so the old six-place records remain intact. Never validate it over the historical population or backfill the flag. Retain the old representation for historical evidence. No source columns are dropped.

If a read discrepancy appears, stop dependent publication, set the .NET AppContext switch `Meridian.Storage.UseLegacyBalanceSnapshotReads` to true and restart affected readers together. This emergency mode reads the compatibility copy, including for new snapshots, and therefore can change downstream numbers. Do not republish prior results. Diagnose and compare the retained exact observations before resuming. The writer still preserves precision and rejects lossy input. Before the contract step the old binary can also write the six-place format. After it, reverting the writer requires a new reviewed forward migration to drop the new check under ACCESS EXCLUSIVE with traffic drained. Re-sweep legacy IDs afterwards. Never delete or alter an observation, a migration, an applied checksum or historical accounting output.

Run `bash database/tests/balance_snapshot_upgrade.sh` for synthetic populated upgrades, rollback, backfill resumption, parity, capture-only history, mismatched or missing exact records, migration reapplication and contract activation and reversal. The script interrupts the disposable PostgreSQL process during an uncommitted write. After restart it checks the exact value, rounded mirror, exception and active write constraint. It repeats the checks in a fresh database after a custom-format dump and restore.
