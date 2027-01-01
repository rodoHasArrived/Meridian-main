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

## Rehearse the application queries

```bash
python database/experiments/price_workload.py > heap-first.json
python database/experiments/price_workload.py --annual-first > annual-first.json
python database/experiments/price_workload.py --postgres 17 --securities 12 --basket 4 --sources 3 --years 6 --hours 6 > intraday.json
```

These commands create a new PostgreSQL container with networking disabled. They never use an application connection. Run from the checkout root with enough Docker disk for two indexed tables, temporary data, a sort and WAL. Use `--memory` to put the disposable database on a 4 GiB tmpfs if needed. Compare only like storage, hardware and PostgreSQL versions. Memory-backed results cannot establish disk or commit latency.

Each run uses the shipped price migrations and the current SQL bodies of `GetRawPricesAsync`, the OTC late-data check and `RecordRawPriceAsync`. Extraction fails if a statement or its parameters become ambiguous. Both layouts use the same FK, exact decimals, legacy nulls, mixed recording delays, quote evidence and conflict key. The first year leaves the exact-price, currency and quote-evidence columns null. The check compares every retained column, checks the monthly total, winning observations and late-data results against the synthetic input, accepts an identical retry, refuses a different exact price that rounds to the same mirror and checks that a May scan prunes other years. The experiment rolls back.

- Tune `--securities`, `--years`, `--sources`, `--hours` between observations and `--basket` using approved totals. The synthetic calendar includes weekends and has no missing observations. The default is 40 securities, three sources, four calendar years and eight securities per OTC check. One third of latest lookups target the same security. The experiment refuses more than 1,500,000 generated observations. Use an appropriately sized disposable restore for larger decisions.
- Each prepared statement runs with forced custom and generic plans. After one warm-up per layout and plan mode, an even `--samples` count alternates the first layout. Run twice in opposite load orders. Keep the raw JSON, version, storage selection and workload parameters. The seed load is a single measurement per layout in each run.
- Compare median planning plus execution time **within** a query shape, along with separate planning, execution, shared block accesses and statement WAL bytes from `EXPLAIN ANALYZE`. Block accesses include repeat hits. WAL varies with cache and checkpoint history. A single transaction excludes commit barriers, client fetches, application deserialization, contention and replica lag. The month count is a pruning diagnostic. It is not an application traffic weight.

## Collect aggregate inputs

The owner can run `price_workload_profile.sql` with `psql -X -v database="$EXPECTED_DATABASE" -v schema="$SECURITY_SCHEMA" -v days=30 -f database/experiments/price_workload_profile.sql` using an already verified service. The schema must be the physical catalog name. Budget a read window for full scans and distinct counts. The report uses READ ONLY, a two-second lock timeout and a two-minute statement timeout. It returns totals, never security identifiers, prices or SQL. It counts retained observations by recording day over complete UTC days. A retry or rejected write does not add a row. Total history spans the first through last observed UTC dates, including gaps.

If the server already has `pg_stat_statements` and the operator already has statistics visibility, `-v statements=1` also returns cumulative top-level statement counts for the unquoted, schema-qualified query shapes. No extension is installed or reset by the profile. Capture two reports across a representative interval and compare deltas only if the database, reset timestamp and eviction count are unchanged. Reject missing or decreasing counters. A null means no matching statement was available. Comments, quoted SQL, role filtering, incomplete tracking and changed statements can make these estimates incomplete. Latest counts combine current and historical lookups. Retention counts combine writes and retries. Unclassified reads can include diagnostics. Confirm the mix and basket sizes with application counters before using it. Keep private configuration out of the results.

Run `bash database/tests/price_workload_profile.sh 16` and repeat with `17` for the aggregate checks. These fixtures enable statement statistics only on their isolated servers.

## Decide whether to proceed

Leave the current heap authoritative while evidence is mixed. Review the actual mix, including closes and corrections. Compare both custom and generic plans for each critical path, sustained concurrent writes, disk and WAL usage, tail latency and replica recovery on disposable restores. A faster month count alone cannot justify altering the table. Get an explicit owner decision, rehearsed rollback, UTC boundary and default-partition checks, and a tested lock window before preparing any cutover.

## Rollout if justified

1. Expand through a new Security Master migration. Create an empty partitioned sibling, explicit UTC bounds, a default partition, matching unique key including price_as_of, FK, permissions, comments and constraints. LIKE does not copy foreign keys or grants. Check incoming references and dependencies separately. Keep the existing table authoritative.
2. Establish transactional change capture before backfill. Copy bounded date windows in key order. Preserve null price_exact and every recorded timestamp. Reconcile both directions and verify conflict semantics, query plans and restore on a populated clone.
3. Switch only after a write fence, final delta reconciliation and dependency review. Renaming needs ACCESS EXCLUSIVE on both relations and does not retarget dependencies. Abort on lock timeout. Maintain reverse capture for rollback and reconcile writes before switching back.
4. Contract only after a restore drill and the rollback window. Precreate future bounds before the default collects rows. Moving rows out of a default partition and attaching a child can lock and scan the default. Never detach financial evidence as an automatic retention action.
