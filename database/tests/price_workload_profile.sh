#!/usr/bin/env bash
# Only the network-isolated disposable container gets pg_stat_statements.
set -euo pipefail
export LC_ALL=C
case "${1:-16}" in
    16) image=postgres:16.14-alpine ;;
    17) image=$(python -c 'from build.python.cli.integration_env import POSTGRES_IMAGE; print(POSTGRES_IMAGE)') ;;
    *) echo 'Use PostgreSQL 16 or 17' >&2; exit 1 ;;
esac
pg=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust \
    "$image" -c shared_preload_libraries=pg_stat_statements)
trap 'docker rm -fv "$pg" >/dev/null' EXIT
for attempt in {1..150}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
sql() {
    docker exec -i "$pg" psql -XqAt -v ON_ERROR_STOP=1 -U postgres "$@"
}
profile() {
    sql -v database=postgres -v schema=prices -v days=3 "$@" <database/experiments/price_workload_profile.sql
}
reject() {
    local message
    if message=$(profile "$@" 2>&1) || ! grep -Fq 'no rows returned' <<<"$message"; then
        echo 'Expected profile to stop on an invalid target, parameter or unavailable extension' >&2
        exit 1
    fi
}
{
    echo 'create schema prices; create table prices.securities(security_id uuid primary key);'
    for file in src/Meridian.Storage/SecurityMaster/Migrations/0{22,34,65,84}_*.sql; do
        sed 's/__SCHEMA__/prices/g' "$file"
        echo
    done
    cat <<'SQL'
set timezone='UTC';
insert into prices.securities values (md5('synthetic')::uuid);
insert into prices.security_raw_prices(security_id,source_id,price,price_as_of,recorded_by,recorded_at)
select security_id, 'fixture', 1.1111, current_date - i, 'test', current_date - i + interval '1 hour'
from prices.securities cross join generate_series(0,3) i;
SQL
} | sql
first=$(profile)
[[ $first == *'|3|4|1|1|4|4|0|3|1|'* && $first != *$'\n'* ]]
reject -v database=other
reject -v schema=Prices
reject -v days=0
reject -v statements=1
sql <<'SQL' >/dev/null
create schema instrumentation;
create extension pg_stat_statements schema instrumentation;
insert into prices.security_raw_prices as retained (security_id,source_id,price,price_as_of,recorded_by)
values (md5('synthetic')::uuid,'private_source',123.12345,now(),'test')
on conflict (security_id,source_id,price_as_of) do nothing;
select distinct on (source_id) source_id,coalesce(price_exact,price) from prices.security_raw_prices
where price_as_of <= now() order by source_id,price_as_of desc;
select security_id, 'price from ' || source_id from prices.security_raw_prices
where recorded_at > now() union select security_id,'other' from prices.securities;
select count(*) from prices.security_raw_prices where recorded_at <= now();
SQL
result=$(profile -v statements=1)
[[ $(wc -l <<<"$result") == 2 && $result == *'|1|1|1|1' ]] || { echo "$result" >&2; exit 1; }
[[ $result != *private_source* && $result != *123.12345* && $result != *select* ]]
echo 'Price profile target checks, complete days, private aggregates and optional statement counts passed.'
