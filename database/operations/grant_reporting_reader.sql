-- Run as the schema owner with psql -X -v schema=... -v reader=... -v tenant=...
-- Use an existing dedicated LOGIN with no role memberships or reporting rights.
-- This script never creates a role, password or credential.
\set ON_ERROR_STOP on
begin;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';

-- \gset requires exactly one row. Refuse a privileged or pre-granted login,
-- or a schema that has not completed the owner-only RLS cutover.
select r.oid as reader_oid
from pg_roles r join pg_namespace n on n.nspname::text = :'schema'
where r.rolname::text = :'reader'
  and r.rolcanlogin and not (r.rolsuper or r.rolbypassrls or r.rolcreaterole or r.rolcreatedb or r.rolreplication)
  and not exists (select 1 from pg_database where datname = current_database() and datdba = r.oid)
  and not exists (select 1 from pg_auth_members where member = r.oid or roleid = r.oid)
  and not has_database_privilege(r.oid, current_database(), 'CREATE')
  and not has_schema_privilege(r.oid, n.oid, 'CREATE')
  and not exists (
      select 1 from pg_class c where c.relnamespace = n.oid and c.relkind in ('r', 'v', 'p', 'm', 'f')
        and (has_any_column_privilege(r.oid, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES')
             or has_table_privilege(r.oid, c.oid, 'DELETE, TRUNCATE, TRIGGER'
                 || case when current_setting('server_version_num')::int >= 170000 then ', MAINTAIN' else '' end)))
  and not exists (
      select 1 from pg_class c where c.relnamespace = n.oid
        and case when c.relkind = 'S'
            then has_sequence_privilege(r.oid, c.oid, 'USAGE, SELECT, UPDATE')
            else false end)
  and not exists (
      select 1 from pg_proc f where f.pronamespace = n.oid and f.prosecdef
        and (f.pronargs <> 0 or f.proname not in ('reporting_reader_tenant', 'reporting_service_login'))
        and has_function_privilege(r.oid, f.oid, 'EXECUTE'))
  and 2 = (
      select count(*) from pg_class c join pg_policy p on p.polrelid=c.oid
      where c.relnamespace=n.oid and c.relname in ('reporting_artifact_packages','reporting_artifact_catalog')
        and c.relrowsecurity and p.polname='reporting_read_boundary' and not p.polpermissive
        and p.polcmd = 'r' and p.polroles = array[0::oid])
\gset

insert into :"schema".reporting_database_principals (login_oid, login_name, access_kind, tenant_id)
values (:reader_oid, :'reader', 'TenantReader', :'tenant');

grant usage on schema :"schema" to :"reader";
grant execute on function :"schema".reporting_reader_tenant(), :"schema".reporting_service_login() to :"reader";
grant select (tenant_id, package_id, artifact_count, stored_at_utc)
    on :"schema".reporting_artifact_packages to :"reader";
grant select (tenant_id, package_id, artifact_id, stored_at_utc)
    on :"schema".reporting_artifact_catalog to :"reader";
commit;
