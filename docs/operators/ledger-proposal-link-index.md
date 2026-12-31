# Intercompany proposal link history

Ledger migration 107 indexes proposal, tenant, recording time and request ID. The last two
columns are descending. This matches the latest-link lookup in
`PostgresIntercompanyProposalStore` and the journal proposal reader. The proposal ID leads
so a foreign key probe can use it alone. The request primary key remains authoritative for
idempotency. The migration changes no link, ordering rule, grant or journal.

## Rollout and recovery

- Apply earlier ledger ordinals first. Rehearse with representative link fan-out on a
  disposable restore. Check free space, WAL capacity and replica lag. Verify that the name
  `ix_intercompany_proposal_links_latest` is unused.
- Drain link writers. The ordinary build takes SHARE until the migration transaction
  commits. Readers can proceed. The explicit SHARE request uses NOWAIT and fails
  immediately on conflicting writers or maintenance. Later writers wait until commit.
  This does not limit advisory or catalog lock waits, build time or subsequent scripts.
- A lock refusal or name collision aborts the transaction. Check receipts and the catalog,
  clear the contention or investigate the conflicting object, then retry the unchanged
  package. To retire a committed index use a new forward migration in a window for an
  exclusive lock. Do not change applied scripts or receipts.
- Run `bash database/tests/proposal_link_history.sh` from the repository root for a
  disposable PostgreSQL 16.14 rehearsal. It tests writer contention, rollback, retry,
  missing links, equal timestamps, a cross-tenant distractor and all stored link columns.

## Measurement

On a shared host a synthetic PostgreSQL 16.14 fixture contained 10,000 proposals and
10,500 links. For 250 selected proposals, the original correlated query visited about
2,625,000 child rows. The ordered index visited 250. Returned rows were identical,
including the 25 ties decided by request ID. The medians of six alternating measured
runs after warm-up were 590.993 and 6.505 ms. A separate 250-link insert followed by
rollback went from 24.090 to 28.186 ms and median WAL rose from 60,336 to 88,209.5
bytes. These are server-side EXPLAIN ANALYZE results on synthetic data. Check the
workload and the trade-off on the intended deployment.
