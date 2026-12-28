create role db_owner login;
alter database postgres owner to db_owner;
create role operator_job login;
create role reader_a login;
create role reader_b login;
create role reader_unknown login;
set role report_owner;
set search_path = "ReportScope", pg_catalog;
insert into reporting_artifact_packages
    (tenant_id,package_id,package_hash_sha256,package_payload,artifact_count)
select tenant,'package',repeat('0',64),'{}',1 from unnest(array['alpha','beta']) tenant;
insert into reporting_artifact_catalog
    (tenant_id,package_id,artifact_id,artifact_hash_sha256,artifact_payload)
select tenant_id,package_id,'report',repeat('1',64),'{}' from reporting_artifact_packages;
grant usage on schema "ReportScope" to operator_job;
grant execute on function reporting_reader_tenant(), reporting_service_login() to operator_job;
grant select on all tables in schema "ReportScope" to operator_job;
insert into reporting_database_principals (login_oid, login_name, access_kind)
select oid, rolname, 'Service' from pg_roles where rolname = 'operator_job';

-- A policy conflict late in activation must roll back all earlier tables.
create policy unmanaged on reporting_statement_reconciliation_documents for select using (false);
do $$
begin
    begin
        perform activate_reporting_login_isolation();
        raise exception 'conflicting policy was not detected';
    exception when raise_exception then
        if sqlerrm not like 'Reporting isolation already installed%' then raise; end if;
    end;
    if (select relrowsecurity from pg_class where oid = 'reporting_artifact_packages'::regclass)
    then raise exception 'partial cutover'; end if;
end $$;
drop policy unmanaged on reporting_statement_reconciliation_documents;
