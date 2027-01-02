# Direct Lending migration integrity

Inspect `direct_lending_schema_migrations` with the owner before deployment. The runtime and
schema registry now refuse drift. The runner accepts identical SQL with LF or CRLF and only
the transitions recorded in `DirectLendingEarlierMigrationVersions`. A matching filename, historical
receipt and reviewed replacement are all required. For a pre-checksum installation verify the
schema against a trusted backup first. Missing checksums are adopted without replay.

The runner orders scripts by full filename, including both 005 and all three 006 files.
Rehearse on a restored copy with a populated `loan_event`. Compare event IDs, versions, payloads
and positions across two starts. Verify that the next position exceeds all stored positions, that
`ux_outbox_message_topic_message_key` exists and that 015 retired its five duplicate indexes.
Before upgrading, inspect all outbox rows, including processed rows. The unique index spans
both processed and pending messages. Run this in the selected Direct Lending schema.

```sql
SELECT topic, message_key, count(*) AS occurrences
FROM outbox_message
GROUP BY topic, message_key
HAVING count(*) > 1;
```

If any rows return, stop the rollout and preserve the messages for owner reconciliation.
The first historical operations script used an invalid expression in a UNIQUE constraint.
A receipt for that version needs investigation. If 015 is already recorded, inspection and
startup refuse missing or superseded 005 operations receipts before any SQL script can run.
Replaying 005 operations alone would recreate five indexes retired by 015.

This policy adds no DDL. A current database takes the normal transaction and advisory lock.
Schedule a maintenance window for a recognized older build. Running its outstanding migrations
can take exclusive table locks and build indexes. Rehearse with the configured command timeout.
An unrecognized checksum aborts startup and rolls back the migration transaction. Preserve the
receipts, compare the deployed build and restore the reviewed matching package. Do not use an old
runner to bypass drift. Resolve intended SQL changes with a new migration. After a failed attempt,
check sequence values against retained rows before retrying.
