# Fund account enum checks

Fund Accounts migration 025 checks seven fields the store already writes with
`Enum.ToString()` and reads with case-sensitive `Enum.Parse`. The checks use
the C collation for exact names. A numeric enum spelling, extra space or change
in case is invalid. Provider capabilities, external IDs, currencies and free-text
messages remain unchanged.

## Before upgrading

Apply in ordinal order after the snapshot migrations (023 and 024). Include the
checks in a disposable upgrade rehearsal with a restored copy. Use the same
database and schema selection as the Fund Accounts store. With psql connected
to that database, set the schema and run the read-only preflight.

```psql
\set schema fund_accounts
\i database/operations/check_account_state_codes.sql
```

The query returns one count per column without account data. It scans the
three tables under ordinary read locks. Expect seven zeros. Hold rollout on
any exception. Confirm deployed importers and background workers emit the
named values. Do not normalize historical evidence in place. In particular a
legacy row with an invalid code can fail an unrelated update once 025 is
installed. Escalate exceptions for a domain decision before continuing.

## Deployment and recovery

The migration installs `NOT VALID` checks in one transaction. Each table needs
a brief `ACCESS EXCLUSIVE` lock until commit. Lock waits time out after two
seconds per acquisition. There is no table rewrite, data backfill or startup
validation scan. A lock timeout or unexpected constraint definition rolls back
the transaction. Investigate the blocker or drift and retry in a quiet window.

All inserts and updates are checked immediately. Re-run preflight. As the
owner, validate outside a transaction block in a maintenance window.

```psql
\i database/operations/validate_account_state_codes.sql
```

Each validation scans existing rows under `SHARE UPDATE EXCLUSIVE`, allowing
ordinary DML. Completed checks stay validated if a later check fails. Resolve
the cause and rerun. Existing application versions writing these names can
remain deployed. If a writer needs another code, stop that writer. Review a
forward migration expanding the affected check and the corresponding reader
before resuming. Keep the original migration, statements and journals intact.
Run `bash database/tests/account_state_codes.sh` for an isolated PostgreSQL
upgrade, rejection, validation and restore exercise.
