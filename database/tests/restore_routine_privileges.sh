#!/usr/bin/env bash
# Run from the repository root. All roles, data and archives stay in this disposable server.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --rm --network none --tmpfs /var/lib/postgresql/data --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$pg" >/dev/null' EXIT
for attempt in {1..120}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done

sql() {
    local db=$1 login=$2
    shift 2
    docker exec -i "$pg" psql -XqAt -v ON_ERROR_STOP=1 -U "$login" -d "$db" "$@"
}
operation() {
    local db=$1 login=$2 module=$3 schema=$4
    shift 4
    sql "$db" "$login" -v module="$module" -v schema="$schema" "$@" <database/operations/restore_routine_privileges.sql
}
refuse() {
    local expected=$1 result
    shift
    if result=$(operation "$@" 2>&1) || ! grep -Fq "$expected" <<<"$result"; then
        echo "Expected a refusal containing $expected. Received $result" >&2
        exit 1
    fi
}

sql postgres postgres <<'SQL'
create role restore_owner login;
create role observer login;
create database original owner restore_owner;
create database restored owner restore_owner;
SQL

migrations() {
    local schema=$1
    shift
    for file in "$@"; do
        echo 'begin;'
        sed "s/__SCHEMA__/$schema/g" "$file"
        echo
        echo 'commit;'
    done
}
{
    echo 'set client_min_messages = warning;'
    echo 'create schema "Directory"; create schema "ReportScope";'
    migrations '"Directory"' src/Meridian.Identity/Migrations/00[12]_*.sql
    migrations '"ReportScope"' src/Meridian.Storage/Reporting/Migrations/0{0[1-9],1[0-7]}_*.sql
    migrations balances_023 src/Meridian.Storage/FundAccounts/Migrations/0{0[1-9],1[0-9],2[0-3]}_*.sql
    migrations fund_accounts src/Meridian.Storage/FundAccounts/Migrations/0{0[1-9],1[0-9],2[0-5]}_*.sql
    echo "insert into fund_accounts.account_definition
        (account_id, account_type, account_code, display_name, base_currency, effective_from)
        values ('10000000-0000-0000-0000-000000000001', 'Bank', 'A', 'A', 'USD', '2026-01-01Z');"
} | sql original restore_owner

modules=(identity-access reporting fund-accounts fund-accounts-023)
schemas=(Directory ReportScope fund_accounts balances_023)
for i in "${!modules[@]}"; do
    operation original restore_owner "${modules[i]}" "${schemas[i]}"
done

# Use the same ACL and ownership omissions as the recovery command.
# The reporting tables force RLS. Use the disposable backup administrator only for the dump.
docker exec "$pg" pg_dump -U postgres -Fc --no-privileges --no-owner -f /tmp/fixture.dump original
docker exec "$pg" pg_restore -U restore_owner -d restored --clean --if-exists --no-owner --no-privileges /tmp/fixture.dump
for i in "${!modules[@]}"; do
    refuse 'unexpected PUBLIC EXECUTE' restored restore_owner "${modules[i]}" "${schemas[i]}"
done
refuse 'requires the function owner' restored observer identity-access Directory -v repair=1
refuse 'Expected module=' restored restore_owner identity-access Directory -v repair=2
refuse 'Missing or overloaded' restored restore_owner identity-access ReportScope -v repair=1
refuse 'Missing or overloaded' restored restore_owner fund-accounts balances_023 -v repair=1
refuse 'Found Fund Accounts 024 objects' restored restore_owner fund-accounts-023 fund_accounts -v repair=1
# A damaged switch must still be recognized by its parent column.
sql restored restore_owner -c 'alter function fund_accounts.activate_exact_balance_writes() rename to held_activation'
refuse 'Found Fund Accounts 024 objects' restored restore_owner fund-accounts-023 fund_accounts -v repair=1
refuse 'Missing or overloaded' restored restore_owner fund-accounts fund_accounts -v repair=1
sql restored restore_owner -c 'alter function fund_accounts.held_activation() rename to activate_exact_balance_writes'
refuse 'existing application schema' restored restore_owner reporting 'ReportScope"' -v repair=1

# A second, ambiguous target must roll back revocation on the first.
sql restored restore_owner <<'SQL'
create function "Directory".require_assignment_service(integer) returns boolean language sql as 'select false';
grant execute on function "Directory".require_assignment_service() to observer;
SQL
refuse 'Missing or overloaded' restored restore_owner identity-access Directory -v repair=1
sql restored restore_owner <<'SQL'
do $$
begin
    if not has_function_privilege('observer', '"Directory".activate_assignment_service_isolation()', 'EXECUTE') then
        raise exception 'Partial repair survived a rollback';
    end if;
end
$$;
drop function "Directory".require_assignment_service(integer);
SQL

for i in "${!modules[@]}"; do
    operation restored restore_owner "${modules[i]}" "${schemas[i]}" -v repair=1
    operation restored restore_owner "${modules[i]}" "${schemas[i]}"
    operation restored restore_owner "${modules[i]}" "${schemas[i]}" -v repair=1
done

sql restored restore_owner <<'SQL'
do $$
begin
    if not has_function_privilege('observer','"Directory".require_assignment_service()','EXECUTE')
       or not has_function_privilege('observer','"ReportScope".reporting_reader_tenant()','EXECUTE')
       or has_function_privilege('observer','"Directory".activate_assignment_service_isolation()','EXECUTE')
       or has_function_privilege('observer','"ReportScope".activate_reporting_login_isolation()','EXECUTE')
       or has_function_privilege('observer','fund_accounts.activate_exact_balance_writes()','EXECUTE')
       or has_function_privilege('observer','fund_accounts.backfill_balance_snapshot_amounts(uuid,integer)','EXECUTE')
       or has_function_privilege('observer','balances_023.backfill_balance_snapshot_amounts(uuid,integer)','EXECUTE')
       or has_schema_privilege('observer','Directory','USAGE')
       or has_table_privilege('observer','"Directory".user_access_assignment','SELECT')
       or (select count(*) from fund_accounts.account_definition where account_code='A') <> 1 then
        raise exception 'The repair changed a grant outside its scope or left public access';
    end if;
end
$$;
SQL
echo 'Restore audit, refusal, rollback, scoped revocation and repeat checks passed.'
