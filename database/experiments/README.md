# Dated price partition rehearsal

Run `python database/experiments/price_layout.py` with Docker. It creates an isolated PostgreSQL 16.14 container, applies the relevant pricing migrations against a stub securities parent, compares the original, indexed and partitioned tables and removes the container. The script accepts no connection string. The transaction rolls back after testing.

The input represents 40 securities × 3 sources × 1,461 daily observations, totaling 175,320 rows. For sizing, 10,000 securities × 3 daily sources × 250 trading days would add 7.5 million observations a year. This is a scenario, not a forecast. Only the latest-price query mirrors the application. The month count is a hypothetical reporting workload.

## Local observations

Ten measured executions after one warm-up per read, server execution time from EXPLAIN ANALYZE with per-node timing off. Load is a single sorted INSERT including foreign-key checks. Other builds shared the host. Use these as plan diagnostics and repeat at deployment scale before making capacity decisions.

| Layout | Latest per source median ms | Month median ms | Load ms | Minimum month shared hits |
| --- | ---: | ---: | ---: | ---: |
| Existing | 12.33 | 24.35 | 8620 | 2518 |
| Extra descending index | 16.43 | 32.02 | 11759 | 2518 |
| Annual UTC range | 15.76 | 6.59 | 10592 | 676 |

Annual partitions pruned all other years for the month scan. The open-ended latest query retained a sort in all three layouts and could still visit every prior year. Keep the current production table and indexes. Reconsider only with a measured volume or expiry requirement and representative query mix. Do not partition journal tables by date. That would require changing globally unique keys and their referencing foreign keys.

## Rollout if justified

1. Expand through a new Security Master migration. Create an empty partitioned sibling, explicit UTC bounds, a default partition, matching unique key including price_as_of, FK, permissions, comments and constraints. LIKE does not copy foreign keys or grants. Check incoming references and dependencies separately. Keep the existing table authoritative.
2. Establish transactional change capture before backfill. Copy bounded date windows in key order. Preserve null price_exact and every recorded timestamp. Reconcile both directions and verify conflict semantics, query plans and restore on a populated clone.
3. Switch only after a write fence, final delta reconciliation and dependency review. Renaming needs ACCESS EXCLUSIVE on both relations and does not retarget dependencies. Abort on lock timeout. Maintain reverse capture for rollback and reconcile writes before switching back.
4. Contract only after a restore drill and the rollback window. Precreate future bounds before the default collects rows. Moving rows out of a default partition and attaching a child can lock and scan the default. Never detach financial evidence as an automatic retention action.
