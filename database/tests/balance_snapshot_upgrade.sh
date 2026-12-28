#!/usr/bin/env bash
# From the repo root. No external connection parameters are accepted.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --rm --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$pg" >/dev/null' EXIT
for attempt in {1..60}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
dir=src/Meridian.Storage/FundAccounts/Migrations
apply_sql() {
    sed 's/__SCHEMA__/fund_accounts/g' | docker exec -i "$pg" psql -Xq -U postgres -v ON_ERROR_STOP=1
}
# Exercise the exact shipped chain up to the preceding migration.
for file in "$dir"/0{0[1-9],1[0-9],2[0-2]}_*.sql; do
    { echo begin\;; cat "$file"; echo; echo commit\;; } | apply_sql
done
sed "/^-- @expand/r $dir/023_balance_snapshot_amounts.sql" database/tests/balance_snapshot_upgrade.sql | apply_sql
result=$(docker exec -i "$pg" psql -XqAt -U postgres -v schema=fund_accounts <database/operations/check_balance_snapshot_amounts.sql)
[[ $result == '7|0|1|5|1|0|0' ]] || { echo "Unexpected projection parity $result" >&2; exit 1; }
