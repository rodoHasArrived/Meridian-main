#!/usr/bin/env bash
# Disposable container only. No host ports or external database parameters.
set -euo pipefail
export LC_ALL=C
pg=$(docker run -d --network none -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
log=$(mktemp)
trap 'docker rm -fv "$pg" >/dev/null; rm -f "$log"' EXIT
for attempt in {1..180}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null

db=postgres
sql() {
    docker exec -i "$pg" psql -XqAt -U postgres -d "$db" -v ON_ERROR_STOP=1 -v schema=accounts "$@"
}
migrate() {
    { echo 'begin;'; sed 's/__SCHEMA__/accounts/g' "$1"; echo; echo 'commit;'; } | sql
}
dir=src/Meridian.Storage/FundAccounts/Migrations
migration=$dir/025_account_state_codes.sql
for file in "$dir"/0*.sql; do
    [[ $file < $migration ]] || break
    migrate "$file"
done
sql <<'SQL'
set search_path = accounts, pg_catalog;
insert into account_definition
    (account_id, account_type, account_code, display_name, base_currency, effective_from)
values ('10000000-0000-0000-0000-000000000001', 'Bank', 'A', 'Original', 'USD', now());
insert into account_sync_history
    (sync_history_id, account_id, capability, status, provider_link_status, attempted_at, failure_kind)
select gen_random_uuid(), account_id, 'Balances', 'Succeeded', 'Linked', now(), 'None' from account_definition;
insert into account_margin_snapshot
    (margin_snapshot_id, account_id, effective_at, recorded_at, currency, margin_type, margin_call_status)
select gen_random_uuid(), account_id, now(), now(), 'USD', 'RegT', 'None' from account_definition;
SQL
docker exec "$pg" createdb -U postgres -T postgres clean_codes
sql -c "update accounts.account_definition set operational_status = 'active';"

preflight() {
    sql <database/operations/check_account_state_codes.sql | grep -v '|0$' || [[ $? == 1 ]]
}
[[ $(preflight) == 'account_definition|operational_status|1' ]]
migrate "$migration"
migrate "$migration"
[[ $(sql -c "select operational_status from accounts.account_definition") == active ]]
if sql <database/operations/validate_account_state_codes.sql >"$log" 2>&1; then
    echo 'Legacy invalid row incorrectly validated' >&2
    exit 1
fi
grep -q 'ck_account_definition_operational_status_code.*violated' "$log"
docker exec "$pg" createdb -U postgres restored_codes
docker exec "$pg" pg_dump -U postgres -Fc postgres | docker exec -i "$pg" pg_restore -U postgres -e -d restored_codes
db=restored_codes
[[ $(preflight) == 'account_definition|operational_status|1' ]]
[[ $(sql -c "select operational_status from accounts.account_definition") == active ]]

db=clean_codes
[[ $(sql <database/operations/check_account_state_codes.sql | grep -c '|0$') == 7 ]]
# A wrong, same-named constraint cannot turn reapplication into a silent success.
if { echo 'begin; alter table accounts.account_sync_history add constraint ck_account_sync_history_status_code check (true);'
     sed 's/__SCHEMA__/accounts/g' "$migration"; echo 'rollback;'; } | sql >"$log" 2>&1; then
    echo 'Unexpected constraint definition was accepted' >&2
    exit 1
fi
grep -q 'Unexpected definition' "$log"
migrate "$migration"
reject() {
    local table=$1 column=$2 invalid=$3
    if sql -c "update accounts.$table set $column = '$invalid'" >"$log" 2>&1; then
        echo "Unexpected value accepted for $table.$column" >&2
        exit 1
    fi
    grep -q "ck_${table}_${column}_code" "$log"
}
reject account_definition account_type '0'
reject account_definition operational_status 'active'
reject account_sync_history status 'Succeeded '
reject account_sync_history provider_link_status 'Disabled'
reject account_sync_history failure_kind 'unknown'
reject account_margin_snapshot margin_type 'Reg T'
reject account_margin_snapshot margin_call_status ''
sql <database/operations/validate_account_state_codes.sql
migrate "$migration"
[[ $(sql -c "select count(*) from pg_constraint where connamespace='accounts'::regnamespace
             and conname like 'ck_account%_code' and convalidated") == 7 ]]
echo 'PASS populated upgrade, preserved legacy evidence, rejected writes, validation, reapply and restore'
