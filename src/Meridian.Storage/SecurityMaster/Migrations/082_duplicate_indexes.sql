-- Remove two indexes that repeat a unique key or unique index of the same table.
-- The kept index has the same columns, order and filter, and also enforces uniqueness, so every read
-- and rule is still served; every write now maintains one copy.
--
-- Lock impact: each drop briefly blocks reads and writes of its table; no table is scanned.
-- Recovery: recreate the index with its definition in migrations 001 and 021.

drop index if exists __SCHEMA__.ix_security_events_security_id_sequence;  -- keeps the unique key on (security_id, stream_version)
drop index if exists __SCHEMA__.ix_corporate_actions_supersedes;          -- keeps ux_corporate_actions_single_successor
