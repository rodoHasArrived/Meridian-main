-- Remove an index that repeats the unique key of the legacy intercompany attributions.
-- The kept index has the same columns, order and filter, and also enforces uniqueness, so every read
-- and rule is still served; every write now maintains one copy.
--
-- Lock impact: each drop briefly blocks reads and writes of its table; no table is scanned.
-- Recovery: recreate the index with its definition in V_ledger_064.

drop index if exists __SCHEMA__.ix_legacy_intercompany_attribution_scope;  -- keeps the unique key on the same five columns
