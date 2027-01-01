-- Run as the ledger owner using psql -X -v schema=... -v reader=... -v tenant=...
-- Use a dedicated existing LOGIN. No roles, passwords or broad grants are created.
\set ON_ERROR_STOP on
begin;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
select r.oid as reader_oid
from pg_roles r join pg_namespace n on n.nspname::text = :'schema'
where r.rolname::text = :'reader' and r.rolcanlogin
  and not (r.rolsuper or r.rolbypassrls or r.rolcreaterole or r.rolcreatedb or r.rolreplication)
  and not exists (select 1 from pg_database where datname = current_database() and datdba = r.oid)
  and not exists (select 1 from pg_auth_members where member = r.oid or roleid = r.oid)
  and not has_database_privilege(r.oid, current_database(), 'CREATE')
  and not has_schema_privilege(r.oid, n.oid, 'CREATE')
  and not exists (
      select 1 from pg_class c where c.relnamespace = n.oid and c.relkind in ('r','v','p','m','f')
        and (has_any_column_privilege(r.oid, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES')
             or has_table_privilege(r.oid, c.oid, 'DELETE, TRUNCATE, TRIGGER'
                 || case when current_setting('server_version_num')::int >= 170000 then ', MAINTAIN' else '' end)))
  and not exists (
      select 1 from pg_class c where c.relnamespace = n.oid
        and case when c.relkind = 'S'
            then has_sequence_privilege(r.oid, c.oid, 'USAGE, SELECT, UPDATE')
            else false end)
  and not exists (
      select 1 from pg_proc p where p.pronamespace = n.oid and p.prosecdef
        and has_function_privilege(r.oid, p.oid, 'EXECUTE'))
  and exists (
      select 1 from pg_class v where v.relnamespace = n.oid and v.relname = 'tenant_journal_headers'
        and v.relkind = 'v' and 'security_barrier=true' = any(v.reloptions))
  and exists (
      select 1 from :"schema".fund_profile_tenancy f where lower(btrim(f.tenant_id)) = :'tenant')
\gset

insert into :"schema".journal_reader_logins (login_oid, login_name, tenant_id)
values (:reader_oid, :'reader', :'tenant');
grant usage on schema :"schema" to :"reader";
grant select (ledger_book_id, period_id, journal_entry_id, occurred_at)
    on :"schema".tenant_journal_headers to :"reader";
commit;
