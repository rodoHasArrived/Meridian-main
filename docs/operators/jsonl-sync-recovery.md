# Recover an unconfirmed JSONL write

A failed physical file flush can leave complete lines in the filesystem cache
even if the storage device lost them. Retrying the same handle cannot establish
which write survived. The plain append sink closes that handle and stops
accepting events for the life of the sink. The first error can also surface on
idle close or shutdown. A directory flush failure can be retried because the
file barrier already succeeded.

## Stop and preserve evidence

1. Stop intake for the affected root. Retain the first I/O error, affected paths,
   provider and sequence range. Inspect the composite delivery backlog for any
   secondary destination that still needs the events.
2. Dispose the failed sink. Check shutdown errors. Keep other collectors,
   retention, manual compaction and compression away from the root.
3. Preserve the WAL, durable deduplication data, backlog, checkpoint, day
   files, archives, checksum sidecars and seals together. Never move a
   checkpoint past the failure or truncate a shared day file to an earlier
   length. Another writer can own a later durable record.
4. Diagnose the storage problem and validate the media before recovery. If
   the WAL or committed prefix is suspect, recover from a verified independent
   copy first. WAL recovery only covers records still available to it.

## Recover before admitting live traffic

Use the normal startup recovery path with a new sink and the same paths,
identity policy and enabled destinations. Keep one recovery owner. For a
checkpointed plain sink, recovery checks stored identities, replays missing
events and forces surviving bytes and directory entries to disk. A torn final
line is excluded from stored identities. An unreadable archive or a repeated
I/O error requires investigation before proceeding.

Verify the replayed sequence range, destination counts and outstanding
deliveries before resuming intake. Check that the affected WAL range is
committed and the archive is readable. Where event identities or the
checkpointed sink are unavailable, reconcile duplicates explicitly before
republishing downstream data.

The byte comparison is transient. It covers the unconfirmed range, including
other appenders' intervening bytes, and creates no persistent checksum or new
file format. Cooperating writers must use the source append lease. Do not edit
active files in place or replace a file while recovery is reading it.
