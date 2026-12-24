-- Migration 080: link each OTC master agreement's counterparty to the entity master (ADR-033).
--
-- The counterparty name and LEI stay as display and evidence fields. counterparty_entity_id is the
-- entity-master identity found or registered from the LEI on create or amend; it is never inferred from
-- the name, and an agreement without an LEI carries none. Existing rows stay unlinked until their next
-- write (lazy backfill, no bulk migration). The entity master lives in its own schema, so there is no
-- foreign key across contexts.

alter table __SCHEMA__.otc_master_agreements
    add column if not exists counterparty_entity_id uuid;

do $$
begin
    if not exists (
        select 1 from pg_constraint
        where conname = 'ck_otc_master_agreements_entity_link_requires_lei'
          and conrelid = '__SCHEMA__.otc_master_agreements'::regclass) then
        alter table __SCHEMA__.otc_master_agreements
            add constraint ck_otc_master_agreements_entity_link_requires_lei
            check (counterparty_entity_id is null or counterparty_lei is not null);
    end if;
end;
$$;

create index if not exists ix_otc_master_agreements_counterparty_entity
    on __SCHEMA__.otc_master_agreements (counterparty_entity_id)
    where counterparty_entity_id is not null;
