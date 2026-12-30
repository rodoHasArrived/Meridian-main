-- Run with psql -X -v schema=... -v service=... as the directory owner.
\set ON_ERROR_STOP on
begin;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
-- A stale OID or a recycled name requires owner review.
delete from :"schema".assignment_service_logins s using pg_roles r
where (s.login_oid, s.login_name) = (r.oid, r.rolname) and r.rolname = :'service'
returning s.login_oid
\gset
revoke select (filename, checksum) on :"schema".identity_access_schema_migrations from :"service";
revoke select, insert, update on :"schema".user_access_assignment from :"service";
revoke execute on function :"schema".require_assignment_service() from :"service";
revoke usage on schema :"schema" from :"service";
commit;
