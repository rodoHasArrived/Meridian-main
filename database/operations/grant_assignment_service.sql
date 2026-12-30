-- Run with psql -X -v schema=... -v service=... as the directory owner.
-- Each mapping authorizes one dedicated global identity service, never a tenant login.
\set ON_ERROR_STOP on
begin;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
-- Require exactly one dedicated login. Refuse elevated or pre-granted accounts.
select r.oid as service_oid
from pg_roles r join pg_namespace n on n.nspname = :'schema'
where r.rolname = :'service' and r.rolcanlogin
  and not (r.rolsuper or r.rolbypassrls or r.rolcreaterole or r.rolcreatedb or r.rolreplication)
  and not exists (select 1 from pg_database where datname = current_database() and datdba = r.oid)
  and not exists (select 1 from pg_auth_members where member = r.oid or roleid = r.oid)
  and not has_schema_privilege(r.oid, n.oid, 'CREATE')
  and not exists (
      select 1 from pg_class c where c.relnamespace = n.oid and c.relkind in ('r','v','p','m','f')
        and (has_any_column_privilege(r.oid, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES')
             or has_table_privilege(r.oid, c.oid, 'DELETE, TRUNCATE, TRIGGER')))
  and not exists (
      select 1 from pg_proc p where p.pronamespace = n.oid and p.prosecdef
        and p.proname <> 'require_assignment_service' and has_function_privilege(r.oid, p.oid, 'EXECUTE'))
\gset

insert into :"schema".assignment_service_logins (login_oid, login_name)
values (:service_oid, :'service');
grant usage on schema :"schema" to :"service";
grant execute on function :"schema".require_assignment_service() to :"service";
-- Only the two fields that the read-only startup inspection compares.
grant select (filename, checksum) on :"schema".identity_access_schema_migrations to :"service";
grant select, insert, update on :"schema".user_access_assignment to :"service";
commit;
