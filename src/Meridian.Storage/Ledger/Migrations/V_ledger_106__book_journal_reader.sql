-- Migration: ledger / book_journal_reader
-- Append-only: never rename or renumber applied migrations.
-- Authorize dedicated logins at the metadata boundary only. Replay,
-- collision checks and posting continue to use the base tables unchanged.
set local lock_timeout = '2s';
create table __SCHEMA__.journal_reader_logins (
    login_oid oid primary key,
    login_name name not null unique,
    tenant_id text not null check (
        length(tenant_id) between 1 and 256 and tenant_id = lower(btrim(tenant_id))
        and tenant_id !~ '[[:cntrl:]]' and tenant_id <> 'all')
);
comment on table __SCHEMA__.journal_reader_logins is
    'Owner-managed binding from authenticated PostgreSQL name and OID to a single tenant. No rights to journal tables are granted.';

alter table __SCHEMA__.journal_reader_logins enable row level security;
revoke all on __SCHEMA__.journal_reader_logins from public;

-- The non-updatable view runs with the owning role's table privileges.
-- The caller cannot choose the authenticated session_user with SET ROLE
-- or a configuration variable. No content, amounts or global sequence.
create view __SCHEMA__.tenant_journal_headers with (security_barrier = true) as
    select b.ledger_book_id, p.period_id, j.journal_entry_id, j.occurred_at
    from __SCHEMA__.journal_reader_logins m
    join pg_catalog.pg_roles u on (u.oid, u.rolname) = (m.login_oid, m.login_name)
    join __SCHEMA__.ledger_books b on lower(btrim(b.tenant_id)) = m.tenant_id
    join __SCHEMA__.fund_profile_tenancy f on f.fund_profile_id = lower(btrim(b.fund_profile_id))
        and lower(btrim(f.tenant_id)) = m.tenant_id
    join __SCHEMA__.accounting_periods p on p.ledger_book_id = b.ledger_book_id
        and lower(btrim(p.tenant_id)) = m.tenant_id
    join __SCHEMA__.journal_entries j on j.period_id = p.period_id
    where u.rolname = session_user and u.rolcanlogin
      and not (u.rolsuper or u.rolbypassrls or u.rolcreaterole or u.rolcreatedb or u.rolreplication);

comment on view __SCHEMA__.tenant_journal_headers is
    'Tenant-wide journal header references only. Requires agreement across period, book and current fund registry. Never use for reconciliation, replay or proof of nonexistence.';
revoke all on __SCHEMA__.tenant_journal_headers from public;
