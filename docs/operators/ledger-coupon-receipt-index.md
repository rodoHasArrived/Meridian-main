# Coupon receipt chain lookup

Ledger 108 adds a partial B-tree on non-null `previous_receipt_id`. The latest recognition
read looks for any successor of a receipt. Its inner lookup has no book, account or lot
restriction. The existing scoped unique expression still prevents forks. The receipt ID,
posting order, accounting precision, payload and write protection are unchanged.

## Rollout and recovery

1. Apply earlier ledger ordinals first. Rehearse on a disposable restore with the expected
   number of receipts and successors. Record the plan, build time, free space, WAL and
   replica lag. Check that the new index name is unused.
2. Drain recognition writers. The ordinary index build takes SHARE until commit.
   Reads remain available. NOWAIT refuses this table lock immediately on conflicting
   writers or maintenance. Later writers wait through commit. The request does not limit
   advisory or catalog lock waits, the build time or later scripts in the transaction.
3. On lock refusal or name conflict the transaction rolls back. Preserve the receipts.
   Investigate the conflict and retry the reviewed package. To retire the committed
   index, use a forward migration and plan for an exclusive lock.
4. Run `bash database/tests/coupon_receipt_lookups.sh` in the repository root. This
   uses disposable PostgreSQL 16.14 to exercise a populated upgrade and an aborted
   build, compare every stored receipt and check successor, fork and rewrite behavior.

## Evidence and decision

A synthetic PostgreSQL 16.14 fixture used 30,000 receipts in 10,000 chains. One warm-up
preceded eight timed EXPLAIN ANALYZE executions per layout with rotating order on a
shared host. Results agreed across the original, predecessor-only, journal-only and
two-index layouts. The table compares the original with the predecessor-only layout.
Append samples used 250 rows and transaction rollback. They exclude commit latency.

| Median | Original | Predecessor index |
| --- | ---: | ---: |
| Latest receipt, shared blocks | 597 | 17 |
| Latest receipt, ms | 12.587 | 0.269 |
| First receipts, WAL bytes | 136,722.5 | 136,722.5 |
| First receipts, ms | 39.532 | 62.054 |
| Successors, WAL bytes | 140,952 | 160,618 |
| Successors, ms | 59.252 | 69.240 |

The journal index helped the separate correction check. Adding both raised median
WAL for first receipts to 155,940 bytes and successors to 179,641.5 bytes. Leave
that index out until correction frequency and the write budget are known. Elapsed
times under contention are illustrative. Recheck the trade-off on target hardware.
