-- Run one reviewed batch per fresh psql -X session. Default to a read-only preview.
-- A successful write reports its cursor only after COMMIT. Retrying the last confirmed
-- cursor is safe even when the client disconnected while waiting for COMMIT.
\set ON_ERROR_STOP on
\if :{?apply}
\else
    \set apply 0
\endif
\if :{?after_id}
\else
    \set after_id ''
\endif
\if :{?batch_size}
\else
    \set batch_size 500
\endif
\if :apply
    begin isolation level repeatable read read write;
\else
    begin isolation level repeatable read read only;
\endif
set local search_path = pg_catalog, pg_temp;
set local row_security = off;
set local synchronous_commit = on;
set local lock_timeout = '2s';
set local statement_timeout = '30s';
set local idle_in_transaction_session_timeout = '30s';

\ir verify_balance_snapshot_stage.sql
select true as batch_verified
from pg_proc f
where f.oid = to_regprocedure(format('%I.backfill_balance_snapshot_amounts(uuid,integer)', :'schema'))
  and not f.prosecdef and has_function_privilege(f.oid, 'EXECUTE')
  and :'apply' in ('0','1') and :'batch_size'::integer between 1 and 5000
\gset

with batch as materialized (
    select s.snapshot_id, :uses_exact as exact
    from :"schema".account_balance_snapshot s
    where s.snapshot_id >= coalesce(nullif(:'after_id','')::uuid, '00000000-0000-0000-0000-000000000000'::uuid)
      and s.snapshot_id is distinct from nullif(:'after_id','')::uuid
    order by s.snapshot_id limit :'batch_size'::integer
)
select count(*) as examined,
       coalesce((select snapshot_id::text from batch order by snapshot_id desc limit 1), '') as last_id,
       count(*) filter (where a.snapshot_id is null and e.snapshot_id is null) as eligible,
       count(*) filter (where e.snapshot_id is not null) as exceptions,
       count(*) filter (where b.exact and a.provenance is distinct from 'Observed') > 0 as missing_exact
from batch b
left join :"schema".account_balance_snapshot_amounts a using (snapshot_id)
left join :"schema".account_balance_precision_exceptions e using (snapshot_id)
\gset batch_

\if :batch_missing_exact
    do $$ begin raise exception 'A required exact observation is absent. Never reconstruct it from the six-place parent.'; end $$;
\endif
\if :apply
    -- Disagreement or concurrent interference rolls back the entire batch.
    select copied from :"schema".backfill_balance_snapshot_amounts(
        nullif(:'after_id','')::uuid, :'batch_size'::integer)
    where examined = :'batch_examined'::bigint and copied = :'batch_eligible'::bigint
      and through_id is not distinct from nullif(:'batch_last_id','')::uuid
    \gset batch_
\else
    \set batch_copied 0
\endif
commit;
select :'apply' = '1' as applied, :'batch_examined'::bigint as examined, :'batch_eligible'::bigint as eligible,
       :'batch_copied'::bigint as copied, :'batch_exceptions'::bigint as exceptions,
       nullif(:'batch_last_id','')::uuid as through_id;
