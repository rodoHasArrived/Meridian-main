-- Versioned derived memberships for verified reporting populations. The original snapshot,
-- including its access policy, and the release receipt remain authoritative. A cache miss
-- is rebuilt on an authorized read. No existing snapshots or historical releases are changed.
-- Lock impact: creates a new table only. Recovery: rebuild lazily from retained runs.
create table if not exists __SCHEMA__.reporting_financial_dependencies
(
    tenant_id text not null,
    company_id text not null,
    membership_key text not null check (membership_key ~ '^[0-9a-f]{64}$'),
    membership_payload bytea not null,
    membership_hash text not null check (membership_hash ~ '^[0-9a-f]{64}$'),
    link_count integer not null check (link_count >= 0),
    primary key (tenant_id, company_id, membership_key)
);

comment on table __SCHEMA__.reporting_financial_dependencies is
    'Rebuildable, scoped membership index for retained financial report dependencies.';

-- The repository binds the authenticated scope for this transaction only.
-- Missing or reset settings expose no rows, including on a pooled connection.
alter table __SCHEMA__.reporting_financial_dependencies enable row level security;
alter table __SCHEMA__.reporting_financial_dependencies force row level security;
create policy reporting_financial_dependencies_scope on __SCHEMA__.reporting_financial_dependencies
    for all using (
        tenant_id = nullif(current_setting('meridian.reporting_tenant_id', true), '')
        and company_id = nullif(current_setting('meridian.reporting_company_id', true), '')
    );
