-- Lock impact: metadata-only nullable column on revisions, with a brief table lock.
-- Recovery: older readers can ignore this column. Retain decisions when rolling back a host.
-- The policy used to stage a non-current provider value must survive ranking changes
-- and host restarts before independent approval. Older proposals carry only a marker.
alter table __SCHEMA__.security_master_revisions
    add column if not exists candidate_decision jsonb null;
