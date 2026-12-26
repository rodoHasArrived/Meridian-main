-- Append-only rule changes, source adjudications and workbench reservations.
-- Account versions are contiguous per subject. A declaration and its receipt are
-- different source events; a provider correction retains the same economic id.
create table if not exists __SCHEMA__.statement_accounting_decisions (
    tenant_id text not null,
    company_id text not null,
    fund_profile_id text not null,
    ledger_book_id uuid not null,
    entity_id uuid not null,
    fund_account_id uuid not null,
    revision integer not null check (revision > 0),
    command_id uuid not null,
    claimed_economic_id text,
    journal_entry_id uuid,
    payload text not null,
    payload_digest text not null,
    recorded_at_utc timestamptz not null default clock_timestamp(),
    primary key (tenant_id, company_id, fund_profile_id, ledger_book_id, entity_id, fund_account_id, revision),
    unique (tenant_id, company_id, fund_profile_id, ledger_book_id, entity_id, fund_account_id, command_id),
    check ((claimed_economic_id is null) = (journal_entry_id is null))
);

comment on table __SCHEMA__.statement_accounting_decisions is
    'Append-only rule changes, source reviews and journal reservations in accounting subject revision order.';

-- A changed revision or account reorganization cannot create a second economic effect.
create unique index if not exists statement_accounting_event_claim
    on __SCHEMA__.statement_accounting_decisions
    (tenant_id, company_id, fund_profile_id, ledger_book_id, fund_account_id, claimed_economic_id)
    where claimed_economic_id is not null;

create or replace function __SCHEMA__.protect_statement_accounting_decisions()
returns trigger language plpgsql as $body$
begin
    raise exception 'Statement accounting history is immutable. Append a new decision or use a governed correction.';
end
$body$;

create or replace trigger statement_accounting_decisions_immutable
    before update or delete or truncate on __SCHEMA__.statement_accounting_decisions
    for each statement execute function __SCHEMA__.protect_statement_accounting_decisions();
