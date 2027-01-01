-- PostgreSQL 16+. Run with psql -X through a fresh authenticated reader connection.
-- See docs/operators/tenant-reader-cutover.md for the owner checks and input meanings.
-- An error or timeout is a failed check. Do not print the login, tenant or fixture IDs.
\set ON_ERROR_STOP on
begin isolation level repeatable read read only;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
set local statement_timeout = '30s';
select set_config('meridian.check_database', :'database', true) as db,
       set_config('meridian.check_schema', :'schema', true) as ns,
       set_config('meridian.check_surface', :'surface', true) as surface_name,
       set_config('meridian.check_login', :'reader', true) as login_name,
       set_config('meridian.check_oid', :'reader_oid', true) as role_oid,
       set_config('meridian.check_expected', :'expected', true) as expected_fixture,
       set_config('meridian.check_excluded', :'excluded', true) as excluded_fixture
\gset

do $check$
declare
    target text := current_setting('meridian.check_schema');
    surface text := current_setting('meridian.check_surface');
    allowed text := current_setting('meridian.check_expected');
    denied text := current_setting('meridian.check_excluded');
    namespace_id oid;
    permitted text[];
    actual text[];
    isolated boolean;
begin
    -- Verify the live pool identity against an independently reviewed owner inventory.
    -- system_user is null under trust. The backend login also has to match,
    -- even after a privileged client sets session authorization.
    if system_user is null or session_user <> current_user
        or session_user::text <> current_setting('meridian.check_login')
        or current_database()::text <> current_setting('meridian.check_database')
        or not exists (
            select from pg_roles r
            where r.rolname = session_user and r.oid::text = current_setting('meridian.check_oid')
              and exists (select from pg_stat_activity a where a.pid = pg_backend_pid() and a.usesysid = r.oid)
              and r.rolcanlogin and not (r.rolsuper or r.rolbypassrls or r.rolreplication or r.rolcreaterole or r.rolcreatedb)
              and not exists (select from pg_auth_members where member = r.oid or roleid = r.oid)
              and not exists (select from pg_database where datname = current_database() and datdba = r.oid)
        ) or has_database_privilege(current_database(), 'CREATE')
    then
        raise exception 'Unexpected reader identity, database, authentication or role privileges';
    end if;

    select n.oid into namespace_id from pg_namespace n where n.nspname::text = target;
    if namespace_id is null or target ~ '^pg_' or target = 'information_schema'
       or not has_schema_privilege(namespace_id, 'USAGE')
       or btrim(allowed) = '' or btrim(denied) = '' or allowed = denied then
        raise exception 'Expected an accessible application schema and two distinct fixtures';
    end if;

    if surface = 'journal' then
        if not exists (
            select from pg_class c where c.relnamespace = namespace_id
              and c.relname = 'tenant_journal_headers' and c.relkind = 'v'
              and 'security_barrier=true' = any(c.reloptions)
        ) then
            raise exception 'Missing journal security barrier';
        end if;
        permitted := array['tenant_journal_headers.journal_entry_id', 'tenant_journal_headers.ledger_book_id',
                           'tenant_journal_headers.occurred_at', 'tenant_journal_headers.period_id'];
    elsif surface = 'reporting' then
        if 2 <> (
            select count(*) from pg_class c join pg_policy p on p.polrelid = c.oid
            where c.relnamespace = namespace_id and c.relkind = 'r'
              and c.relname in ('reporting_artifact_catalog', 'reporting_artifact_packages')
              and row_security_active(c.oid)
              and p.polname = 'reporting_read_boundary' and not p.polpermissive
              and p.polcmd = 'r' and p.polroles = array[0::oid]
        ) then
            raise exception 'Missing active reporting read boundary';
        end if;
        permitted := array['reporting_artifact_packages.tenant_id', 'reporting_artifact_packages.package_id',
                           'reporting_artifact_packages.artifact_count', 'reporting_artifact_packages.stored_at_utc',
                           'reporting_artifact_catalog.tenant_id', 'reporting_artifact_catalog.package_id',
                           'reporting_artifact_catalog.artifact_id', 'reporting_artifact_catalog.stored_at_utc'];
    else
        raise exception 'Expected surface=journal or surface=reporting';
    end if;

    -- A dedicated reader must not gain access to other application schemas through
    -- another grant, PUBLIC, a new view or a future column on the same table.
    if exists (
        select from pg_namespace n
        where n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
          and has_schema_privilege(n.oid, 'CREATE')
    ) or exists (
        select from pg_class c join pg_namespace n on n.oid = c.relnamespace
        where n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
          and case
              when c.relkind = 'S' then has_sequence_privilege(c.oid, 'USAGE, SELECT, UPDATE')
              when c.relkind in ('r','v','p','m','f') then
                  has_table_privilege(c.oid, 'SELECT, INSERT, UPDATE, DELETE, REFERENCES, TRUNCATE, TRIGGER'
                      || case when current_setting('server_version_num')::int >= 170000 then ', MAINTAIN' else '' end)
                  or has_any_column_privilege(c.oid, 'INSERT, UPDATE, REFERENCES, SELECT WITH GRANT OPTION')
                  or (c.relnamespace <> namespace_id and has_any_column_privilege(c.oid, 'SELECT'))
              else false end
    ) or exists (
        select from pg_proc p join pg_namespace n on n.oid = p.pronamespace
        where n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
          and p.prosecdef and has_schema_privilege(n.oid, 'USAGE')
          and has_function_privilege(p.oid, 'EXECUTE')
          and not (surface = 'reporting' and p.pronamespace = namespace_id and p.pronargs = 0
                   and p.proname in ('reporting_reader_tenant','reporting_service_login'))
    ) then
        raise exception 'Unexpected reader privileges outside the approved column grants';
    end if;

    select array_agg(format('%I.%I', c.relname, a.attname)) into actual
    from pg_class c join pg_attribute a on a.attrelid = c.oid
    where c.relnamespace = namespace_id and c.relkind in ('r','v','p','m','f')
      and a.attnum > 0 and not a.attisdropped and has_column_privilege(c.oid, a.attnum, 'SELECT');
    if actual is null or not (actual <@ permitted and permitted <@ actual) then
        raise exception 'Missing or excessive reader column grants';
    end if;

    if surface = 'journal' then
        execute format(
            'select exists (select from %1$I.tenant_journal_headers where journal_entry_id = $1)
                and not exists (select from %1$I.tenant_journal_headers where journal_entry_id = $2)',
            target) into isolated using allowed::uuid, denied::uuid;
    else
        -- A hostile tenant session setting must not override the login binding.
        perform set_config('meridian.reporting_tenant_id', denied, true);
        execute format(
            'select %1$I.reporting_reader_tenant() = $1 and not %1$I.reporting_service_login()
                and exists (select from %1$I.reporting_artifact_packages where tenant_id = $1)
                and exists (select from %1$I.reporting_artifact_catalog where tenant_id = $1)
                and not exists (select from %1$I.reporting_artifact_packages where tenant_id is distinct from $1)
                and not exists (select from %1$I.reporting_artifact_catalog where tenant_id is distinct from $1)',
            target) into isolated using allowed;
    end if;
    if isolated is distinct from true then
        raise exception 'Missing positive fixture or reader isolation failure';
    end if;
end
$check$;
commit;
\echo Tenant reader identity, grants and visibility verified.
