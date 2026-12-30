set search_path = "ReportScope", pg_catalog;
do $$
begin
    if (select count(*) from pg_class where relnamespace = '"ReportScope"'::regnamespace
        and relkind='r' and relrowsecurity) <> 21 then raise exception 'unprotected table'; end if;
end $$;
insert into reporting_financial_dependencies values ('beta','company',repeat('a',64),'x',repeat('b',64),1);

-- Simulate an accidental broad grant, even to a login without a binding.
grant usage on schema "ReportScope" to reader_unknown;
grant execute on function reporting_reader_tenant(), reporting_service_login() to reader_unknown;
grant select (tenant_id) on reporting_artifact_packages to reader_unknown;
grant select on reporting_financial_dependencies, reporting_artifact_audit_chain_head to reader_a;
grant update (artifact_count), delete, insert on reporting_artifact_packages to reader_a;

set session authorization reader_a;
set meridian.reporting_tenant_id = 'beta';
set meridian.reporting_company_id = 'company';
do $$
begin
    if session_user <> 'reader_a' or current_user <> 'reader_a' then raise exception 'test login'; end if;
    if (select array_agg(tenant_id) from reporting_artifact_packages) is distinct from array['alpha']
       or (select array_agg(tenant_id) from reporting_artifact_catalog) is distinct from array['alpha']
       or exists (select from reporting_artifact_audit_chain_head)
       or exists (select from reporting_financial_dependencies)
    then raise exception 'spoofed tenant or service access'; end if;
    begin
        perform package_payload from reporting_artifact_packages;
        raise exception 'raw content visible';
    exception when insufficient_privilege then null;
    end;
    begin
        perform reporting_reader_tenant() from reporting_database_principals;
        raise exception 'principals disclosed';
    exception when insufficient_privilege then null;
    end;
    begin
        perform activate_reporting_login_isolation();
        raise exception 'tenant invoked owner operation';
    exception when insufficient_privilege then null;
    end;
    begin
        insert into reporting_artifact_packages values ('alpha','forged',repeat('f',64),'{}',1,now());
        raise exception 'tenant wrote a package';
    exception when insufficient_privilege then null;
    end;
    update reporting_artifact_packages set artifact_count=2;
    if found then raise exception 'update bypass'; end if;
    delete from reporting_artifact_packages;
    if found then raise exception 'delete bypass'; end if;
end $$;
reset session authorization;
set session authorization reader_b;
do $$
begin
    if (select array_agg(tenant_id) from reporting_artifact_catalog) is distinct from array['beta']
    then raise exception 'second login'; end if;
end $$;
reset session authorization;
set session authorization reader_unknown;
do $$
begin
    if exists (select tenant_id from reporting_artifact_packages) then raise exception 'unbound access'; end if;
end $$;
reset session authorization;
set session authorization operator_job;
do $$
begin
    if (select count(*) from reporting_artifact_packages) <> 2 then raise exception 'lost global job'; end if;
    if (select count(*) from reporting_financial_dependencies) <> 1 then raise exception 'lost scoped financial row'; end if;
    perform set_config('meridian.reporting_tenant_id', 'alpha', true);
    if exists (select from reporting_financial_dependencies) then raise exception 'forced scope weakened'; end if;
end $$;
reset session authorization;

-- A new login with a recycled name has a different OID.
alter role reader_b rename to prior_reader;
create role reader_b login;
grant usage on schema "ReportScope" to reader_b;
grant execute on function reporting_reader_tenant(), reporting_service_login() to reader_b;
grant select (tenant_id) on reporting_artifact_packages to reader_b;
set session authorization reader_b;
do $$
begin
    if exists (select tenant_id from reporting_artifact_packages) then raise exception 'recycled login'; end if;
end $$;
reset session authorization;
-- Even an accidentally inherited metadata grant cannot switch the tenant.
grant prior_reader to reader_a;
set session authorization reader_a;
set role prior_reader;
do $$
begin
    if current_user <> 'prior_reader' or session_user <> 'reader_a'
       or (select array_agg(tenant_id) from reporting_artifact_catalog) is distinct from array['alpha']
    then raise exception 'SET ROLE changed authenticated principal'; end if;
end $$;
reset role;
reset session authorization;
revoke prior_reader from reader_a;

-- Reusing an authenticated connection cannot cache an old grant across statements.
prepare check_catalog as select tenant_id from reporting_artifact_catalog;
set session authorization reader_a;
execute check_catalog;
reset session authorization;
delete from reporting_database_principals where login_name='reader_a';
set session authorization reader_a;
do $$
declare result text;
begin
    execute 'execute check_catalog' into result;
    if result is not null then raise exception 'cached tenant grant after revocation'; end if;
end $$;
reset session authorization;
insert into reporting_database_principals (login_oid, login_name, access_kind, tenant_id)
select oid, rolname,'TenantReader','alpha' from pg_roles where rolname='reader_a';
