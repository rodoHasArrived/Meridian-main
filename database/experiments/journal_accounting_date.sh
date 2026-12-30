#!/usr/bin/env bash
# Run from repository root. Only this disposable, network-isolated server is used.
set -euo pipefail
pg=$(docker run --detach --rm --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -fv "$pg" >/dev/null' EXIT
for attempt in {1..90}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
dir=src/Meridian.Storage/Ledger/Migrations
{
    sed 's/__SCHEMA__/fixture/g' "$dir"/V_ledger_{001,014}__*.sql
    while IFS= read -r line; do
        if [[ $line = '-- Apply the new migration here.' ]]; then
            sed 's/__SCHEMA__/fixture/g' "$dir"/V_ledger_105__journal_accounting_date.sql
        else
            printf '%s\n' "$line"
        fi
    done < "$(dirname "$0")/journal_accounting_date.sql"
} | docker exec -i "$pg" psql -Xq -v ON_ERROR_STOP=1 -U postgres
