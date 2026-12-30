# Fund Structure migration integrity

Inspect `fund_structure_schema_migrations` with the owner before deployment. The runtime and
schema registry now refuse drift. The runner accepts identical SQL with LF or CRLF and only
the transitions recorded in `FundStructureEarlierMigrationVersions`. A matching filename, historical
receipt and reviewed replacement are all required. For a pre-checksum installation verify the
schema against a trusted backup first. Missing checksums are adopted without replay.

Check the current organization, entity and parent-link counts on a restored copy before
starting the upgrade. The earlier 001 release predates the added legal form, lifecycle and
ownership columns. Verify the five fields by name after upgrade. The order of columns can
differ on a database upgraded with ALTER TABLE. Never replace retained entity records to
match a fresh deployment.

This policy adds no DDL. A current database takes the normal transaction and advisory lock.
Schedule a maintenance window for a recognized older build. Running its outstanding migrations
can take exclusive table locks and build indexes. Rehearse with the configured command timeout.
An unrecognized checksum aborts startup and rolls back the migration transaction. Preserve the
receipts, compare the deployed build and restore the reviewed matching package. Do not use an old
runner to bypass drift. Resolve intended SQL changes with a new migration. After a failed attempt,
check sequence values against retained rows before retrying.
