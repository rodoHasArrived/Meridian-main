-- Migration: ledger / intercompany_settlement_instructions
-- Append-only: never rename or renumber applied migrations.
-- Intercompany settlement instructions, netting permissions and netting runs (ADR-039, W12-ICSETTLE-001). Each record
-- is retained as an append-only sequence of versions; a netting run is written once. An instruction pins the exact
-- confirmed balance it settles; approval prepares draft journals in ordinary review and nothing here posts.
create table if not exists __SCHEMA__.intercompany_settlement_records (
    record_kind text not null check(record_kind in ('instruction','netting-permission','netting-run')),
    record_id uuid not null,
    version bigint not null check(version > 0),
    tenant_id text not null check(length(btrim(tenant_id))>0 and lower(btrim(tenant_id))<>'all'),
    company_id text null,
    party_one_company_id text null,
    party_two_company_id text null,
    accounting_arrangement_id uuid null,
    confirmation_id uuid null,
    payload jsonb not null,
    recorded_at timestamptz not null default now(),
    primary key(record_kind, record_id, version),
    check(record_kind <> 'instruction' or (accounting_arrangement_id is not null and confirmation_id is not null)),
    check(record_kind <> 'netting-permission' or accounting_arrangement_id is not null),
    check(record_kind <> 'netting-run' or version = 1)
);
create index if not exists ix_intercompany_settlement_records_profile
    on __SCHEMA__.intercompany_settlement_records(tenant_id, record_kind, accounting_arrangement_id);
create index if not exists ix_intercompany_settlement_records_confirmation
    on __SCHEMA__.intercompany_settlement_records(tenant_id, confirmation_id)
    where record_kind = 'instruction';
create or replace function __SCHEMA__.refuse_intercompany_settlement_record_rewrite()
returns trigger language plpgsql as $$
begin raise exception 'Intercompany settlement records are append-only; retain the next version'; end;
$$;
drop trigger if exists tr_intercompany_settlement_record_immutable on __SCHEMA__.intercompany_settlement_records;
create trigger tr_intercompany_settlement_record_immutable
before update or delete on __SCHEMA__.intercompany_settlement_records
for each row execute function __SCHEMA__.refuse_intercompany_settlement_record_rewrite();
drop trigger if exists tr_intercompany_settlement_record_no_truncate on __SCHEMA__.intercompany_settlement_records;
create trigger tr_intercompany_settlement_record_no_truncate
before truncate on __SCHEMA__.intercompany_settlement_records
for each statement execute function __SCHEMA__.refuse_intercompany_settlement_record_rewrite();
