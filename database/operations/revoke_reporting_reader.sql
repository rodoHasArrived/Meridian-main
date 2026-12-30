-- Run as the schema owner with psql -X -v schema=... -v reader=...
-- Refuse to revoke a different role if a name has been reused.
\set ON_ERROR_STOP on
begin;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
delete from :"schema".reporting_database_principals p using pg_roles r
where r.rolname = :'reader' and (p.login_oid,p.login_name) = (r.oid,r.rolname)
  and p.access_kind = 'TenantReader'
returning p.login_oid as removed_oid
\gset
revoke select (tenant_id, package_id, artifact_count, stored_at_utc)
    on :"schema".reporting_artifact_packages from :"reader";
revoke select (tenant_id, package_id, artifact_id, stored_at_utc)
    on :"schema".reporting_artifact_catalog from :"reader";
revoke execute on function :"schema".reporting_reader_tenant(), :"schema".reporting_service_login() from :"reader";
revoke usage on schema :"schema" from :"reader";
commit;
