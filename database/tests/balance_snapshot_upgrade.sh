#!/usr/bin/env bash
# From the repo root. No external connection parameters are accepted.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
client_log=$(mktemp)
trap 'docker rm -fv "$pg" >/dev/null; rm -f "$client_log"' EXIT
ready() {
    for attempt in {1..180}; do
        if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then return; fi
        sleep 1
    done
    echo 'PostgreSQL failed to become ready' >&2
    return 1
}
ready
dir=src/Meridian.Storage/FundAccounts/Migrations
apply_sql() {
    sed 's/__SCHEMA__/fund_accounts/g' | docker exec -i "$pg" psql -Xq -U postgres -v ON_ERROR_STOP=1
}
# Exercise the exact shipped chain up to the preceding migration.
for file in "$dir"/0{0[1-9],1[0-9],2[0-2]}_*.sql; do
    { echo begin\;; cat "$file"; echo; echo commit\;; } | apply_sql
done
sed -e "/^-- @expand/r $dir/023_balance_snapshot_amounts.sql" \
    -e "/^-- @switch/r $dir/024_exact_balance_reads.sql" database/tests/balance_snapshot_upgrade.sql | apply_sql
result=$(docker exec -i "$pg" psql -XqAt -U postgres -v schema=fund_accounts <database/operations/check_balance_snapshot_amounts.sql)
[[ $result == '7|0|1|5|1|0|0' ]] || { echo "Unexpected projection parity $result" >&2; exit 1; }

# Crash only the new container above. Checkpoint before the committed pair
# so recovery must consider WAL. The second pair is never committed.
psql_in_container() {
    docker exec -i "$pg" psql -XqAt -U postgres -v ON_ERROR_STOP=1 "$@"
}
[[ $(psql_in_container -c "select current_setting('fsync'),current_setting('synchronous_commit')") == 'on|on' ]]
psql_in_container <<'SQL'
set search_path = fund_accounts, pg_catalog;
select activate_exact_balance_writes();
checkpoint;
with accepted as (
    insert into account_balance_snapshot (snapshot_id,account_id,as_of_date,currency,cash_balance,source,use_exact_amounts)
    values ('50000000-0000-0000-0000-000000000001','10000000-0000-0000-0000-000000000001',
            date '2026-02-04','USD',42.1234567891,'committed',true)
    returning snapshot_id
)
insert into account_balance_snapshot_amounts (snapshot_id,cash_balance)
    select snapshot_id,42.1234567891 from accepted;
SQL
psql_in_container >"$client_log" 2>&1 <<'SQL' &
set application_name = 'balance_crash_fixture';
set search_path = fund_accounts, pg_catalog;
begin;
with accepted as (
    insert into account_balance_snapshot (snapshot_id,account_id,as_of_date,currency,cash_balance,source,use_exact_amounts)
    values ('50000000-0000-0000-0000-000000000002','10000000-0000-0000-0000-000000000001',
            date '2026-02-05','USD',-1.0000000001,'uncommitted',true)
    returning snapshot_id
)
insert into account_balance_snapshot_amounts (snapshot_id,cash_balance)
    select snapshot_id,-1.0000000001 from accepted;
set constraints all immediate;
select pg_sleep(300);
rollback;
SQL
client=$!
for attempt in {1..100}; do
    parked=$(psql_in_container -c "select count(*) from pg_stat_activity where application_name='balance_crash_fixture' and wait_event='PgSleep'")
    if [[ $parked == 1 ]]; then break; fi
    if ! kill -0 "$client" 2>/dev/null; then cat "$client_log" >&2; exit 1; fi
    sleep 1
done
[[ $parked == 1 ]] || { echo 'Incomplete write did not reach the crash point' >&2; exit 1; }
docker kill --signal KILL "$pg" >/dev/null
if wait "$client"; then echo 'Expected interruption of the uncommitted write' >&2; exit 1; fi
docker start "$pg" >/dev/null
ready

verify_recovery() {
    psql_in_container -d "$1" <<'SQL'
set search_path = fund_accounts, pg_catalog;
do $$
begin
    if (select count(*) from account_balance_snapshot) <> 8
       or (select count(*) from account_balance_snapshot_amounts) <> 7
       or (select count(*) from account_balance_precision_exceptions) <> 1
       or not exists (
           select 1 from account_balance_snapshot s join account_balance_snapshot_amounts a using (snapshot_id)
           where s.source='committed' and s.use_exact_amounts and s.cash_balance=42.123457
             and a.cash_balance=42.1234567891 and a.provenance='Observed')
       or exists (select from account_balance_snapshot where source='uncommitted')
       or not exists (
           select from pg_constraint where conrelid='account_balance_snapshot'::regclass
           and conname='new_snapshots_require_exact_amounts' and not convalidated)
    then raise exception 'Invalid snapshot recovery'; end if;
end
$$;
SQL
}
verify_recovery postgres
docker exec "$pg" createdb -U postgres snapshot_restore
docker exec "$pg" pg_dump -U postgres -Fc postgres |
    docker exec -i "$pg" pg_restore -U postgres --exit-on-error -d snapshot_restore
verify_recovery snapshot_restore
echo 'Populated upgrade, reapplication, resumption, write contract, crash recovery and logical restore passed.'
