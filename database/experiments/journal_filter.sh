#!/usr/bin/env bash
# Execute from the repository root. All input and database state are disposable.
set -euo pipefail
pg=$(docker run --detach --rm --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$pg" >/dev/null' EXIT
for attempt in {1..90}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
{
    dir=src/Meridian.Storage/Ledger/Migrations
    cat "$dir"/V_ledger_{001,014}__*.sql | sed 's/__SCHEMA__/fixture/g'
    cat "$(dirname "$0")"/journal_filter.sql
} | docker exec -i "$pg" psql -Xq -v ON_ERROR_STOP=1 -U postgres
