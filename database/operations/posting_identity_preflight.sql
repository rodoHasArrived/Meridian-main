-- psql -X -v schema=ledger -f database/operations/posting_identity_preflight.sql
-- Read-only. Run as the maintenance principal across all aggregates.
-- Only counts leave the database. Any collision blocks the new index.
\set ON_ERROR_STOP on
begin read only;
select count(*) as conflicting_keys, coalesce(sum(uses),0) as conflicting_journals
from (
    select count(*) as uses
    from :"schema".journal_entries
    where nullif(btrim(metadata ->> 'idempotencyKey'), '') is not null
    group by aggregate_id, lower(btrim(metadata ->> 'idempotencyKey'))
    having count(*) > 1
) collisions;
commit;
