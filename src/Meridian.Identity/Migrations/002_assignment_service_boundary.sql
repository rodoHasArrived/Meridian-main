-- Migration: identity-access / assignment_service_boundary
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.

-- Assignment scope can name a company, fund or another governed resource.
-- There is no tenant column. Only explicitly trusted identity services may
-- enumerate the directory. Activation is a separate owner operation.
create table if not exists __SCHEMA__.assignment_service_logins (
    login_oid oid primary key,
    login_name name not null unique
);
comment on table __SCHEMA__.assignment_service_logins is
    'Owner-managed authenticated PostgreSQL service logins allowed to use the cross-scope identity directory after cutover.';
alter table __SCHEMA__.assignment_service_logins enable row level security;
revoke all on __SCHEMA__.assignment_service_logins from public;

-- Return no directory data. A missing mapping must not be interpreted as
-- proof that a user has no governed assignments. SET ROLE and session
-- variables do not change the authenticated session user.
create or replace function __SCHEMA__.require_assignment_service() returns boolean
language plpgsql stable security definer set search_path = pg_catalog, pg_temp
as $$
begin
    if session_user = current_user or exists (
        select 1 from __SCHEMA__.assignment_service_logins s
        join pg_catalog.pg_roles r on (r.oid, r.rolname) = (s.login_oid, s.login_name)
        where r.rolname = session_user
    ) then
        return true;
    end if;
    raise exception 'This login is not an identity directory service.' using errcode = '42501';
end
$$;

-- Invoked by the table owner after all service identities have been
-- inventoried and provisioned. No privileges are granted by this call.
create or replace function __SCHEMA__.activate_assignment_service_isolation() returns void
language plpgsql security invoker set search_path = pg_catalog, pg_temp set lock_timeout = '2s'
as $$
begin
    lock table __SCHEMA__.user_access_assignment in access exclusive mode;
    lock table __SCHEMA__.assignment_service_logins in share mode;
    if exists (
        select 1 from pg_catalog.pg_policy
        where polrelid = '__SCHEMA__.user_access_assignment'::regclass
    ) then
        raise exception 'Existing identity directory policies require owner review';
    end if;
    if not exists (select 1 from __SCHEMA__.assignment_service_logins) then
        raise exception 'No identity service login is provisioned';
    end if;
    if exists (
        select 1 from __SCHEMA__.assignment_service_logins s
        left join pg_catalog.pg_roles r on (r.oid, r.rolname) = (s.login_oid, s.login_name)
        where r.oid is null or not r.rolcanlogin or r.rolsuper or r.rolbypassrls
           or r.rolcreaterole or r.rolcreatedb or r.rolreplication
           or exists (select 1 from pg_catalog.pg_database where datname = current_database() and datdba = r.oid)
           or exists (select 1 from pg_catalog.pg_auth_members where member = r.oid or roleid = r.oid)
           or exists (select 1 from pg_catalog.pg_class c
                      where c.oid = '__SCHEMA__.user_access_assignment'::regclass
                        and (not has_schema_privilege(r.oid, c.relnamespace, 'USAGE')
                             or has_schema_privilege(r.oid, c.relnamespace, 'CREATE')
                             or c.relowner = r.oid
                             -- Refuse delegation, PUBLIC rights and any extra
                             -- privilege, including future PostgreSQL additions.
                             or exists (
                                 select 1 from pg_catalog.aclexplode(c.relacl) a
                                 where a.grantee = 0
                                    or (a.grantee = r.oid and (a.is_grantable or a.privilege_type
                                        not in ('SELECT', 'INSERT', 'UPDATE'))))))
           or not has_function_privilege(r.oid, '__SCHEMA__.require_assignment_service()', 'EXECUTE')
           or not has_table_privilege(r.oid, '__SCHEMA__.user_access_assignment', 'SELECT')
           or not has_table_privilege(r.oid, '__SCHEMA__.user_access_assignment', 'INSERT')
           or not has_table_privilege(r.oid, '__SCHEMA__.user_access_assignment', 'UPDATE')
           or not has_column_privilege(r.oid, '__SCHEMA__.identity_access_schema_migrations', 'filename', 'SELECT')
           or not has_column_privilege(r.oid, '__SCHEMA__.identity_access_schema_migrations', 'checksum', 'SELECT')
    ) then
        raise exception 'Stale, privileged or unprovisioned identity directory login';
    end if;

    create policy assignment_directory_service on __SCHEMA__.user_access_assignment for all
        using ((select __SCHEMA__.require_assignment_service()))
        with check ((select __SCHEMA__.require_assignment_service()));
    create policy assignment_directory_boundary on __SCHEMA__.user_access_assignment as restrictive for all
        using ((select __SCHEMA__.require_assignment_service()))
        with check ((select __SCHEMA__.require_assignment_service()));
    alter table __SCHEMA__.user_access_assignment enable row level security;
end
$$;

revoke execute on function __SCHEMA__.require_assignment_service() from public;
revoke execute on function __SCHEMA__.activate_assignment_service_isolation() from public;
