-- Migration: fund-structure / entity_master_links
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- ADR-033 stage 2: a fund-structure legal entity's link to the entity master (its MasterEntityId) and
-- proposals for entity-master changes derived from fund-structure evidence. The latest link version is the
-- entity's current MasterEntityId; every version is an audited operator action. Nothing is rewritten. The
-- entity master lives in another schema, so master entity ids carry no foreign key across contexts.
create table if not exists __SCHEMA__.legal_entity_master_link (
    tenant_id text not null check (tenant_id = lower(trim(tenant_id)) and tenant_id <> '' and tenant_id <> 'all'),
    entity_id uuid not null references __SCHEMA__.legal_entity(entity_id),
    version bigint not null check (version > 0),
    master_entity_id uuid,
    payload jsonb not null,
    recorded_at timestamptz not null default now(),
    primary key (tenant_id, entity_id, version)
);

create index if not exists legal_entity_master_link_by_master
    on __SCHEMA__.legal_entity_master_link (tenant_id, master_entity_id) where master_entity_id is not null;

create table if not exists __SCHEMA__.entity_master_link_proposal (
    tenant_id text not null check (tenant_id = lower(trim(tenant_id)) and tenant_id <> '' and tenant_id <> 'all'),
    proposal_id uuid not null,
    version bigint not null check (version > 0),
    entity_id uuid not null references __SCHEMA__.legal_entity(entity_id),
    status text not null check (status in ('Proposed', 'Confirmed', 'Rejected')),
    payload jsonb not null,
    recorded_at timestamptz not null default now(),
    primary key (tenant_id, proposal_id, version)
);

create index if not exists entity_master_link_proposal_by_entity
    on __SCHEMA__.entity_master_link_proposal (tenant_id, entity_id, version);

create or replace function __SCHEMA__.refuse_entity_master_link_rewrite() returns trigger language plpgsql as $$
begin
    raise exception 'Retained entity-master links and proposals are immutable';
end;
$$;

drop trigger if exists legal_entity_master_link_immutable on __SCHEMA__.legal_entity_master_link;
create trigger legal_entity_master_link_immutable before update or delete
on __SCHEMA__.legal_entity_master_link for each row
execute function __SCHEMA__.refuse_entity_master_link_rewrite();
drop trigger if exists legal_entity_master_link_no_truncate on __SCHEMA__.legal_entity_master_link;
create trigger legal_entity_master_link_no_truncate before truncate
on __SCHEMA__.legal_entity_master_link for each statement
execute function __SCHEMA__.refuse_entity_master_link_rewrite();

drop trigger if exists entity_master_link_proposal_immutable on __SCHEMA__.entity_master_link_proposal;
create trigger entity_master_link_proposal_immutable before update or delete
on __SCHEMA__.entity_master_link_proposal for each row
execute function __SCHEMA__.refuse_entity_master_link_rewrite();
drop trigger if exists entity_master_link_proposal_no_truncate on __SCHEMA__.entity_master_link_proposal;
create trigger entity_master_link_proposal_no_truncate before truncate
on __SCHEMA__.entity_master_link_proposal for each statement
execute function __SCHEMA__.refuse_entity_master_link_rewrite();
