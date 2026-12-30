-- Installing this migration creates no logins and grants no access. The owner
-- activates row security in a separate, explicit cutover after inventorying
-- service logins. The existing forced financial policies stay in effect.
create table __SCHEMA__.reporting_database_principals (
    login_oid oid primary key,
    login_name name not null unique,
    access_kind text not null check (access_kind in ('TenantReader', 'Service')),
    tenant_id text,
    constraint reporting_principal_scope check (
        (access_kind = 'Service' and tenant_id is null) or
        (access_kind = 'TenantReader' and tenant_id is not null
         and length(tenant_id) between 1 and 256 and tenant_id = btrim(tenant_id)
         and lower(tenant_id) <> 'all'))
);

comment on table __SCHEMA__.reporting_database_principals is
    'Owner-managed login bindings for the opt-in reporting database boundary. The role name and OID must both match the authenticated PostgreSQL session.';

alter table __SCHEMA__.reporting_database_principals enable row level security;
revoke all on __SCHEMA__.reporting_database_principals from public;

-- The table owner resolves only the login that authenticated this connection.
-- SET ROLE, a caller-controlled GUC, a renamed login or a new login with a
-- recycled name cannot select another binding. No dynamic SQL runs as owner.
create function __SCHEMA__.reporting_reader_tenant() returns text
language sql stable security definer set search_path = pg_catalog, pg_temp
as $$
    select p.tenant_id
    from __SCHEMA__.reporting_database_principals p
    join pg_catalog.pg_roles r on (r.oid, r.rolname) = (p.login_oid, p.login_name)
    where r.rolname = session_user and p.access_kind = 'TenantReader'
$$;

create function __SCHEMA__.reporting_service_login() returns boolean
language sql stable security definer set search_path = pg_catalog, pg_temp
as $$
    select session_user = current_user or exists (
        select 1 from __SCHEMA__.reporting_database_principals p
        join pg_catalog.pg_roles r on (r.oid, r.rolname) = (p.login_oid, p.login_name)
        where r.rolname = session_user and p.access_kind = 'Service')
$$;

-- SECURITY INVOKER, callable only by an owner. Acquiring every required
-- lock and installing all policies is one transaction. A conflict or a
-- pre-existing policy aborts the whole cutover. No table data is rewritten.
create function __SCHEMA__.activate_reporting_login_isolation() returns void
language plpgsql security invoker set search_path = pg_catalog, pg_temp
set lock_timeout = '2s'
as $$
declare
    relation_name text;
    service_only constant text := '(select __SCHEMA__.reporting_service_login())';
    visible text;
begin
    foreach relation_name in array array[
        'reporting_access_grants', 'reporting_artifact_audit', 'reporting_artifact_audit_chain_head',
        'reporting_artifact_blobs', 'reporting_artifact_catalog', 'reporting_artifact_packages',
        'reporting_delivery_jobs', 'reporting_delivery_receipts', 'reporting_governance_audit',
        'reporting_governed_runs', 'reporting_reconciliation_evidence', 'reporting_reconciliation_evidence_v2',
        'reporting_restatement_requests', 'reporting_run_create_claims', 'reporting_run_snapshots',
        'reporting_schedule_snapshots', 'reporting_statement_reconciliation_document_revisions',
        'reporting_statement_reconciliation_documents'
    ] loop
        execute format('lock table __SCHEMA__.%I in access exclusive mode', relation_name);
        if exists (select 1 from pg_catalog.pg_policy
                   where polrelid = format('__SCHEMA__.%I', relation_name)::regclass) then
            raise exception 'Reporting isolation already installed or unmanaged policy on %', relation_name;
        end if;

        visible := service_only;
        if relation_name in ('reporting_artifact_catalog', 'reporting_artifact_packages') then
            visible := visible || ' or tenant_id = (select __SCHEMA__.reporting_reader_tenant())';
            execute format('create policy reporting_metadata_read on __SCHEMA__.%I for select
                using (tenant_id = (select __SCHEMA__.reporting_reader_tenant()))', relation_name);
        end if;

        -- A SELECT policy alone is insufficient. Keep UPDATE/DELETE invisible
        -- and prevent a future permissive policy from widening the boundary.
        execute format('create policy reporting_service on __SCHEMA__.%I for all
            using (%s) with check (%s)', relation_name, service_only, service_only);
        execute format('create policy reporting_read_boundary on __SCHEMA__.%I as restrictive
            for select using (%s)', relation_name, visible);
        execute format('create policy reporting_insert_boundary on __SCHEMA__.%I as restrictive
            for insert with check (%s)', relation_name, service_only);
        execute format('create policy reporting_update_boundary on __SCHEMA__.%I as restrictive
            for update using (%s) with check (%s)', relation_name, service_only, service_only);
        execute format('create policy reporting_delete_boundary on __SCHEMA__.%I as restrictive
            for delete using (%s)', relation_name, service_only);
        execute format('alter table __SCHEMA__.%I enable row level security', relation_name);
    end loop;

    -- Keep both original transaction-local scope checks. Tenant readers must
    -- never be able to impersonate a service by setting those variables.
    foreach relation_name in array array[
        'reporting_financial_dependencies', 'reporting_financial_impact_revisions'
    ] loop
        execute format('create policy reporting_financial_service on __SCHEMA__.%I
            as restrictive for all using (%s) with check (%s)', relation_name, service_only, service_only);
    end loop;
end
$$;

revoke execute on function __SCHEMA__.activate_reporting_login_isolation() from public;
