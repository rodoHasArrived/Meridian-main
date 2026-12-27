-- Remove two indexes that repeat a primary or unique key of the same table.
-- The kept index has the same columns, order and filter, and also enforces uniqueness, so every read
-- and rule is still served; every write now maintains one copy.
--
-- Lock impact: each drop briefly blocks reads and writes of its table; no table is scanned.
-- Recovery: recreate the index with its definition in migrations 004 and 002.

drop index if exists __SCHEMA__.ix_reporting_artifact_catalog_package;  -- keeps reporting_artifact_catalog_pkey
drop index if exists __SCHEMA__.ix_reporting_governed_runs_series;      -- keeps the unique key on (tenant_id, series_id, revision)
