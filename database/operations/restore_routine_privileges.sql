-- Run in a new psql -X session, before admitting traffic to a restored database.
-- Supply module and schema. The default is a read-only check. Only repair=1
-- removes PUBLIC execution rights that the migration explicitly revoked.
\set ON_ERROR_STOP on
\if :{?repair}
\else
    \set repair 0
\endif
\if :repair
    begin;
\else
    begin read only;
\endif
set local search_path = pg_catalog, pg_temp;

-- Quote psql inputs as values. Keep them transaction-local across the DO block.
select set_config('meridian.restore_module', :'module', true) as checked_module,
       set_config('meridian.restore_schema', :'schema', true) as checked_schema,
       set_config('meridian.restore_repair', :'repair', true) as checked_repair
\gset

do $restore$
declare
    requested text := current_setting('meridian.restore_module');
    target text := current_setting('meridian.restore_schema');
    repair text := current_setting('meridian.restore_repair');
    namespace_id oid;
    expected record;
    routine pg_proc%rowtype;
    signature text;
    expanded_only boolean := requested = 'fund-accounts-023';
    violations integer := 0;
begin
    if repair not in ('0','1') or requested not in ('fund-accounts','fund-accounts-023','identity-access','reporting') then
        raise exception 'Expected module=fund-accounts, fund-accounts-023, identity-access or reporting and repair=0 or 1';
    end if;
    select oid into namespace_id from pg_namespace where nspname::text = target;
    if namespace_id is null or target ~ '^pg_' or target = 'information_schema' then
        raise exception 'Expected an existing application schema';
    end if;

    -- A recovery can land between the balance expansion and the reader switch.
    -- Never silently treat a missing or damaged 024 function as a 023 deployment.
    if expanded_only then
        if exists (select from pg_proc where pronamespace = namespace_id and proname = 'activate_exact_balance_writes')
           or exists (
               select from pg_class c join pg_attribute a on a.attrelid = c.oid
               where c.relnamespace = namespace_id and c.relname = 'account_balance_snapshot'
                 and a.attname = 'use_exact_amounts' and not a.attisdropped
           ) then
            raise exception 'Found Fund Accounts 024 objects. Use module=fund-accounts';
        end if;
        requested := 'fund-accounts';
    end if;

    if (select setting::bigint from pg_settings where name = 'lock_timeout') not between 1 and 2000 then
        perform set_config('lock_timeout', '2s', true);
    end if;

    -- Check the deployed signatures, including SECURITY DEFINER and SETOF.
    -- These are the functions whose migrations explicitly revoke PUBLIC.
    for expected in
        select * from (values
            ('fund-accounts', 'activate_exact_balance_writes', '', 'void'::regtype, false, false),
            ('fund-accounts', 'backfill_balance_snapshot_amounts', 'uuid, integer', 'record'::regtype, true, false),
            ('identity-access', 'activate_assignment_service_isolation', '', 'void'::regtype, false, false),
            ('identity-access', 'require_assignment_service', '', 'boolean'::regtype, false, true),
            ('reporting', 'activate_reporting_login_isolation', '', 'void'::regtype, false, false)
        ) as targets(module, name, arguments, result_type, many, definer)
        where module = requested and (not expanded_only or name = 'backfill_balance_snapshot_amounts')
        order by name
    loop
        signature := format('%I.%I(%s)', target, expected.name, expected.arguments);
        begin
            select * into strict routine from pg_proc
            where pronamespace = namespace_id and proname::text = expected.name;
        exception when no_data_found or too_many_rows then
            raise exception 'Missing or overloaded function %. Review this deployment before proceeding.', signature;
        end;
        if routine.prokind <> 'f' or oidvectortypes(routine.proargtypes) <> expected.arguments
           or routine.prorettype <> expected.result_type or routine.proretset <> expected.many
           or routine.prosecdef <> expected.definer then
            raise exception 'Unexpected function definition for %', signature;
        end if;
        if repair = '1' and pg_get_userbyid(routine.proowner) <> current_user then
            raise exception 'Repair requires the function owner for %', signature;
        end if;

        -- A null ACL uses PostgreSQL defaults, including PUBLIC EXECUTE.
        if exists (select from aclexplode(coalesce(routine.proacl, acldefault('f',routine.proowner)))
                   where grantee = 0 and privilege_type = 'EXECUTE') then
            if repair = '0' then
                raise notice 'PUBLIC EXECUTE present on %', signature;
                violations := violations + 1;
            else
                execute format('revoke execute on function %s from public restrict', signature);
                if routine.oid is distinct from to_regprocedure(signature)::oid or exists (
                    select from pg_proc p, aclexplode(coalesce(p.proacl, acldefault('f',p.proowner))) a
                    where p.oid = routine.oid and a.grantee = 0 and a.privilege_type = 'EXECUTE'
                ) then
                    raise exception 'Could not verify the revocation on %', signature;
                end if;
                raise notice 'Revoked PUBLIC EXECUTE on %', signature;
            end if;
        end if;
    end loop;
    if violations > 0 then
        raise exception 'Found % unexpected PUBLIC EXECUTE privileges. Keep access closed.', violations;
    end if;
end
$restore$;
commit;
