-- Migration: ledger / accounting_configuration_revisions
-- Append-only: never rename or renumber applied migrations.
-- Retains an immutable copy of every activated accounting configuration (chart, templates, posting
-- rules and rule test cases) keyed by its configuration version. The workspace tables keep only the
-- latest editable workspace; without this table, editing a rule after activation replaced the
-- definition that earlier journals were generated under. Rows are never updated or deleted.
create table if not exists __SCHEMA__.accounting_configuration_revisions (
    tenant_id text not null,
    company_id text not null,
    fund_profile_id text not null,
    configuration_scope_id text not null,
    configuration_version text not null,
    content_digest text not null,
    activated_at_utc timestamptz not null,
    retained_at_utc timestamptz not null,
    revision_payload jsonb not null,
    primary key (tenant_id, company_id, fund_profile_id, configuration_scope_id, configuration_version)
);

create or replace function __SCHEMA__.protect_accounting_configuration_revisions()
returns trigger language plpgsql as $function$
begin
    raise exception 'Accounting configuration revisions are immutable; activate a new configuration version instead';
end
$function$;

create or replace trigger accounting_configuration_revisions_immutable
    before update or delete on __SCHEMA__.accounting_configuration_revisions
    for each row execute function __SCHEMA__.protect_accounting_configuration_revisions();
