-- Append-only correction reviews. All historical runs and release receipts remain untouched.
-- The composite predecessor FK prevents a detached or cross-tenant register entry.
-- Recovery: restore the entire event table with governance and artifact snapshots. Never clear
-- outstanding reviews to unblock a release. Migration creates new objects without rewriting history.
create table if not exists __SCHEMA__.reporting_financial_impact_revisions
(
    tenant_id text not null,
    series_id text not null,
    run_id text not null,
    impact_id text not null check (impact_id ~ '^[0-9a-f]{64}$'),
    version bigint not null check (version > 0),
    previous_hash text,
    revision_hash text not null check (revision_hash ~ '^[0-9a-f]{64}$'),
    payload bytea not null,
    primary key (tenant_id, impact_id, version),
    unique (tenant_id, impact_id, revision_hash),
    foreign key (tenant_id, run_id) references __SCHEMA__.reporting_governed_runs (tenant_id, run_id),
    foreign key (tenant_id, impact_id, previous_hash)
        references __SCHEMA__.reporting_financial_impact_revisions (tenant_id, impact_id, revision_hash),
    check ((version = 1) = (previous_hash is null))
);

create index if not exists ix_reporting_financial_impact_series
    on __SCHEMA__.reporting_financial_impact_revisions (tenant_id, series_id, impact_id, version);

create or replace function __SCHEMA__.guard_reporting_financial_impact()
returns trigger language plpgsql as $$
begin
    raise exception 'financial impact revisions are append-only' using errcode = '55000';
end;
$$;

create trigger trg_reporting_financial_impact_guard
    before update or delete or truncate on __SCHEMA__.reporting_financial_impact_revisions
    for each statement execute function __SCHEMA__.guard_reporting_financial_impact();

comment on table __SCHEMA__.reporting_financial_impact_revisions is
    'Append-only correction reviews and release decisions linked to governed report runs.';
