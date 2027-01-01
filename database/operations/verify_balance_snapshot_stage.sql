-- Included inside the caller's transaction. Use psql -X -f, which resolves \ir
-- relative to the calling file. A stage must come from the approved change record.
-- \gset fails when the query returns no row, including on truncated identifiers.
select n.oid as schema_oid
from pg_namespace n
where current_database()::text = :'database' and session_user::text = :'operator' and current_user = session_user
  and n.nspname::text = :'schema' and n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
  and :'stage' in ('023','024') and not pg_is_in_recovery() and current_setting('fsync') = 'on'
\gset
lock table :"schema".account_balance_snapshot, :"schema".account_balance_snapshot_amounts,
           :"schema".account_balance_precision_exceptions in access share mode nowait;
-- Require agreement between the rollout plan, migration receipts and installed
-- objects. A missing flag alone is never evidence of an expansion-only deployment.
with parent as (
    select format('%I.account_balance_snapshot', :'schema')::regclass as id
), flag as (
    select a.* from pg_attribute a join parent p on a.attrelid = p.id
    where a.attname = 'use_exact_amounts' and not a.attisdropped
), guards as (
    select t.* from pg_trigger t join parent p on t.tgrelid = p.id
    where t.tgname in ('check_exact_snapshot_amounts','retain_exact_snapshot_amounts')
), receipts as (
    select filename from :"schema".fund_account_schema_migrations
)
select :'stage' = '024' as has_exact_flag,
    exists (select from receipts where filename = '023_balance_snapshot_amounts.sql')
    and case :'stage'
        when '023' then
            not exists (select from receipts where filename >= '024')
            and not exists (select from flag)
            and not exists (select from guards)
            and not exists (select from pg_proc where pronamespace = :'schema_oid'::oid
                            and proname in ('activate_exact_balance_writes','check_exact_snapshot_amounts'))
        when '024' then
            exists (select from receipts where filename = '024_exact_balance_reads.sql')
            and exists (select from flag where atttypid = 'boolean'::regtype and attnotnull)
            and exists (select from guards where tgname = 'check_exact_snapshot_amounts'
                        and tgfoid = to_regprocedure(format('%I.check_exact_snapshot_amounts()', :'schema'))
                        and tgdeferrable and tginitdeferred and tgtype = 5 and tgenabled in ('O','A'))
            and exists (select from guards where tgname = 'retain_exact_snapshot_amounts'
                        and tgfoid = to_regprocedure(format('%I.reject_snapshot_amount_mutation()', :'schema'))
                        and tgtype = 19 and tgenabled in ('O','A'))
    end as stage_verified
\gset
\if :stage_verified
\else
    do $$ begin raise exception 'Unexpected balance migration stage or incomplete restore. Verify receipts, flag and guards.'; end $$;
\endif
\if :has_exact_flag
    \set uses_exact 's.use_exact_amounts'
\else
    \set uses_exact 'false'
\endif
