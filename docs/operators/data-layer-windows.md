# Plan a data layer maintenance window

Use this procedure for an **existing** database with the preceding schema installed. The owner chooses the deployment, approves the window and decides when to reopen traffic. Test every step on an isolated restore first. A clean lock report is a point-in-time observation. Another transaction can arrive immediately.

## Define the window

1. Use each module's migration inspection to compare packaged filenames and checksums with the target receipts. Record the exact build, database and case-sensitive schema, pending scripts, owner, rollback owner, backup and tested restore point. Stop on drift, a missing prerequisite or an unreviewed script. Include any other pending scripts in the lock plan before proceeding.
2. Rehearse the **whole migration transaction** on a disposable restore with representative volume, indexes, concurrent writers and long readers. Measure from first lock acquisition through commit, including later scripts, WAL growth, replica catch-up and aborted-run cleanup. Repeat with a blocker. Use those observations to set a window, reserve time for rollback and verification, and agree on a hard stop with the owner. No fixed duration follows from a two-second lock timeout.
3. Drain affected jobs and request traffic before that window. Quiesce competing migration starters. Coordinate the WAL archive, backup and replication capacity with the database owner. Preserve journal evidence and the last compatible binary. Keep price partitioning and accounting changes in separate releases.
4. With a private, verified libpq service pointing to the primary, run the read-only check for **each** applicable action immediately before its transaction. Supply the expected database, physical schema and exact configured schema spelling independently. Reporting quotes the configured spelling. The other three modules fold it to lowercase in SQL while using the original spelling for the advisory key. Confirm all starters use identical configuration. Never put credentials in the command. This example covers a Ledger upgrade from 104 through 109.

```bash
set -euo pipefail
export PGSERVICE="${MAINTENANCE_SERVICE:?}"
for action in ledger-{105..109}; do
    psql -X -v database="${EXPECTED_DATABASE:?}" -v schema="${LEDGER_SCHEMA:?}" \
        -v configured_schema="${LEDGER_CONFIGURED_SCHEMA:?}" -v window="$action" -f database/operations/check_data_layer_locks.sql
done
```

A nonzero exit stops the procedure. Investigate missing or unexpected relations and conflicting locks, including queued DDL, outstanding prepared transactions and another migration runner. The report counts locks, which can outnumber sessions. It excludes this backend, includes prepared holders without a PID and prints no query text or tenant values. Ask the owning operator to clear the condition safely. Never kill a session, resolve a prepared transaction or disable a guard based solely on the report. Repeat after the drain.

## Match the action to its lock

These are the existing application tables at risk. The shared runner takes an exclusive transaction advisory lock first, then ensures its receipt table under ACCESS EXCLUSIVE and executes pending scripts in one transaction. The inventory checks both of these additional locks for every runner action. Separate validations, contract activation and reporting activation have their own transactions.

| Action | Existing tables and strongest requested lock | What to drain |
| --- | --- | --- |
| `ledger-103` | ACCESS EXCLUSIVE on books, book identity revisions and journal legs | Readers and writers. Historical rows stay in place under NOT VALID checks. |
| `ledger-104`, `ledger-105` | SHARE on journal entries for the normalized identity and accounting date indexes | Writers through commit. Run the posting identity preflight first. |
| `ledger-106` | ACCESS SHARE on ledger books, fund profile tenancy, accounting periods and journal entries for the view | Competing ACCESS EXCLUSIVE DDL. Provision readers separately. |
| `ledger-107`, `ledger-108` | SHARE NOWAIT on intercompany proposal links or bond coupon recognition | Writers. A conflict can roll back the entire pending set. |
| `ledger-109` | SHARE ROW EXCLUSIVE on ledger books for the declaration FK | Book writers, conflicting index work and maintenance. |
| `fund-022` | SHARE on bank statement lines for a batch index | Writers through commit. |
| `fund-023` | SHARE ROW EXCLUSIVE on balance snapshots for the projection FKs | Writers and concurrent maintenance. |
| `fund-024`, `fund-contract` | ACCESS EXCLUSIVE on balance snapshots for the flag and deferred guard, then separately for the write contract | All access, including readers. Retire old writers before the contract step. |
| `fund-025` | ACCESS EXCLUSIVE on account definition, sync history and margin snapshots for NOT VALID checks | All access. Schedule historical validation separately. |
| `fund-validate` | SHARE UPDATE EXCLUSIVE on the same three tables during constraint validation | Concurrent validation, VACUUM and conflicting DDL. Ordinary reads and writes can continue. |
| `security-089` | SHARE on option series projection | Writers through commit. |
| `reporting-017` | Runner locks only on existing objects. The migration creates new login infrastructure. | Competing migration starters. No reader activation. |
| `reporting-activate` | ACCESS EXCLUSIVE on the 18 metadata tables and both financial policy tables | All reporting access, including service jobs. Apply login isolation separately after inventorying every service. |

The check covers the named ordinary tables, receipt relations and advisory scopes for these releases. Review other pending migrations, DDL on indexes, inheritance, custom triggers, extended dependencies and resource contention separately. Do not infer that a different schema layout is safe. Keep traffic drained even between a successful inventory and the start of the runner.

## Execute and recover

- Use the packaged runner. It normally applies a 30-second table lock timeout if the connection has none, **after** the advisory wait. Individual SQL scripts can override that timeout for the rest of the transaction. For example, Ledger 103 sets three seconds, 104–106 set two seconds, and 107–108 explicitly request NOWAIT. The client command timeout and server statement timeout are separate. The runner can allow an hour or more per script. Set a bounded server statement timeout and a deployment deadline compatible with the rehearsal. Monitor elapsed time through commit.
- Never split an installed runner transaction by editing scripts or receipts. For [balance precision](balance-snapshot-precision.md), distinguish an expansion-only build from an upgrade that includes 024. Keep the old reader and writer path while completing the bounded sweep, verify parity and separately approve switching the binary. Delay the write contract until rollback to an older writer is no longer needed.
- Validate account codes with `database/operations/check_account_state_codes.sql` before running `validate_account_state_codes.sql` in autocommit. Follow the [journal reader](tenant-journal-reader.md) and [reporting login](reporting-database-isolation.md) procedures separately. Verify allowed and denied access from fresh sessions before reopening each pool.
- On timeout or refusal, stop the release. Confirm rollback and inspect receipts, constraints and index validity on a fresh connection. If the commit outcome is unknown, reconcile against the packaged checksums before retrying. Restore traffic on the last compatible binary only after verification. After commit use a reviewed forward fix or the tested recovery plan. Never reverse an applied migration by editing history. Compare journal counts, hashes, replay results, balance parity, role access and replica positions before releasing the drain.

Exercise the inventory with `bash database/tests/data_layer_locks.sh 16` and repeat with `17`. It uses isolated containers, synthetic table locks and the actual reporting migration definitions. It does not estimate a production window.
