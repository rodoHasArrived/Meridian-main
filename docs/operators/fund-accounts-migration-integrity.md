# Fund Accounts migration integrity

Inspect `fund_account_schema_migrations` with the owner before deployment. The runtime and
schema registry now refuse drift. The runner accepts identical SQL with LF or CRLF and only
the transitions recorded in `FundAccountEarlierMigrationVersions`. A matching filename, historical
receipt and reviewed replacement are all required. For a pre-checksum installation verify the
schema against a trusted backup first. Missing checksums are adopted without replay.

Verify rows in `account_definition` and reconcile historical results before upgrading.
The earliest 001 release stored results in `account_reconciliation_result`. Its replacement
creates `account_reconciliation_breaks` with a required break type. The old table and amounts
remain intact. The upgrade cannot infer a break type. Preserve that table in backups, compare
the two populations by run and require an owner decision on historical reporting. Never infer a
match or carry a result into the active break population during migration.

This policy adds no DDL. A current database takes the normal transaction and advisory lock.
Schedule a maintenance window for a recognized older build. Running its outstanding migrations
can take exclusive table locks and build indexes. Rehearse with the configured command timeout.
An unrecognized checksum aborts startup and rolls back the migration transaction. Preserve the
receipts, compare the deployed build and restore the reviewed matching package. Do not use an old
runner to bypass drift. Resolve intended SQL changes with a new migration. After a failed attempt,
check sequence values against retained rows before retrying.
