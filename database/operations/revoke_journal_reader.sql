-- Run as the ledger owner using psql -X -v schema=... -v reader=...
\set ON_ERROR_STOP on
begin;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
-- Abort if an OID or login name changed since the grant.
delete from :"schema".journal_reader_logins m using pg_roles r
where (m.login_oid,m.login_name)=(r.oid,r.rolname) and r.rolname=:'reader'
returning m.login_oid
\gset
revoke select (ledger_book_id, period_id, journal_entry_id, occurred_at)
    on :"schema".tenant_journal_headers from :"reader";
revoke usage on schema :"schema" from :"reader";
commit;
