-- Migration: ledger / ledger_book_identity_revisions
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
--
-- Retains every revision of a ledger book's accounting identity (basis, functional currency,
-- reporting scope and current accounting policy). ledger_books keeps only the latest row, so a
-- policy revision previously overwrote the book's prior policy with no record. Each journal keeps
-- its own basis and policy stamp; this table records what the book itself declared and when.
-- Rows are never updated or deleted.
create table if not exists __SCHEMA__.ledger_book_identity_revisions (
    ledger_book_id uuid not null references __SCHEMA__.ledger_books(ledger_book_id),
    revision_no integer not null,
    change_kind text not null,
    fund_profile_id text not null,
    fund_structure_node_id uuid not null,
    fund_structure_node_kind text not null,
    base_currency text not null,
    accounting_basis text not null,
    accounting_policy_id text not null,
    accounting_policy_version text not null,
    prior_accounting_policy_id text null,
    prior_accounting_policy_version text null,
    retained_journal_count bigint not null,
    recorded_at_utc timestamptz not null,
    tenant_id text null,
    primary key (ledger_book_id, revision_no),
    constraint ck_ledger_book_identity_revisions_revision_no check (revision_no > 0),
    constraint ck_ledger_book_identity_revisions_journal_count check (retained_journal_count >= 0),
    constraint ck_ledger_book_identity_revisions_change_kind
        check (change_kind in ('Created', 'LegacyBaseline', 'PolicyRevised', 'IdentityRevised'))
);

create or replace function __SCHEMA__.protect_ledger_book_identity_revisions()
returns trigger language plpgsql as $function$
begin
    raise exception 'Ledger book identity revisions are immutable; save the book to append a new revision instead';
end
$function$;

create or replace trigger ledger_book_identity_revisions_immutable
    before update or delete on __SCHEMA__.ledger_book_identity_revisions
    for each row execute function __SCHEMA__.protect_ledger_book_identity_revisions();

create or replace trigger ledger_book_identity_revisions_no_truncate
    before truncate on __SCHEMA__.ledger_book_identity_revisions
    for each statement execute function __SCHEMA__.protect_ledger_book_identity_revisions();

-- Existing books start their history at a LegacyBaseline revision: the identity observed now.
-- Earlier changes were never retained and are not reconstructed or inferred.
insert into __SCHEMA__.ledger_book_identity_revisions (
    ledger_book_id,
    revision_no,
    change_kind,
    fund_profile_id,
    fund_structure_node_id,
    fund_structure_node_kind,
    base_currency,
    accounting_basis,
    accounting_policy_id,
    accounting_policy_version,
    prior_accounting_policy_id,
    prior_accounting_policy_version,
    retained_journal_count,
    recorded_at_utc,
    tenant_id)
select b.ledger_book_id,
       1,
       'LegacyBaseline',
       b.fund_profile_id,
       b.fund_structure_node_id,
       b.fund_structure_node_kind,
       b.base_currency,
       b.accounting_basis,
       b.accounting_policy_id,
       b.accounting_policy_version,
       null,
       null,
       (select count(*)
        from __SCHEMA__.journal_entries je
        join __SCHEMA__.accounting_periods p on p.period_id = je.period_id
        where p.ledger_book_id = b.ledger_book_id),
       now(),
       b.tenant_id
from __SCHEMA__.ledger_books b
where not exists (
    select 1
    from __SCHEMA__.ledger_book_identity_revisions r
    where r.ledger_book_id = b.ledger_book_id);

create index if not exists ix_ledger_book_identity_revisions_tenant
    on __SCHEMA__.ledger_book_identity_revisions (lower(tenant_id), ledger_book_id);
