-- Migration: ledger / intercompany_obligation_horizon_settings
-- Append-only: never rename or renumber applied migrations.
-- Reviewed per-tenant default for the intercompany obligation monitor's agreement expiry horizon (ADR-036), retained as
-- append-only versions. Without an active setting the monitor keeps its 30-day default; a request naming a horizon wins.
create table if not exists __SCHEMA__.intercompany_obligation_horizon_settings (
    setting_id uuid not null,
    version bigint not null check(version > 0),
    tenant_id text not null check(length(btrim(tenant_id))>0 and lower(btrim(tenant_id))<>'all'),
    company_id text null,
    expiry_horizon_days integer not null check(expiry_horizon_days between 0 and 3660),
    status text not null,
    payload jsonb not null,
    recorded_at timestamptz not null default now(),
    primary key(setting_id, version)
);
create unique index if not exists ux_intercompany_obligation_horizon_identity
    on __SCHEMA__.intercompany_obligation_horizon_settings(setting_id) where version = 1;
create index if not exists ix_intercompany_obligation_horizon_tenant
    on __SCHEMA__.intercompany_obligation_horizon_settings(tenant_id, setting_id, version);
create or replace function __SCHEMA__.refuse_intercompany_obligation_horizon_rewrite()
returns trigger language plpgsql as $$
begin raise exception 'Intercompany obligation horizon settings are append-only; retain the next version'; end;
$$;
drop trigger if exists tr_intercompany_obligation_horizon_immutable on __SCHEMA__.intercompany_obligation_horizon_settings;
create trigger tr_intercompany_obligation_horizon_immutable
before update or delete on __SCHEMA__.intercompany_obligation_horizon_settings
for each row execute function __SCHEMA__.refuse_intercompany_obligation_horizon_rewrite();
drop trigger if exists tr_intercompany_obligation_horizon_no_truncate on __SCHEMA__.intercompany_obligation_horizon_settings;
create trigger tr_intercompany_obligation_horizon_no_truncate
before truncate on __SCHEMA__.intercompany_obligation_horizon_settings
for each statement execute function __SCHEMA__.refuse_intercompany_obligation_horizon_rewrite();
