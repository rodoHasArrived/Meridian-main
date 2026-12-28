#!/usr/bin/env bash
set -euo pipefail
id=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$id" >/dev/null' EXIT
for attempt in {1..60}; do
    if docker exec "$id" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
dir=src/Meridian.Storage/Ledger/Migrations
sed -e "/^-- @currency-detail/r $dir/V_ledger_026__journal_leg_currency.sql" \
    -e "/^-- @currency-integrity/r $dir/V_ledger_103__book_currency_integrity.sql" \
    database/tests/book_currency_integrity.sql |
    sed 's/__SCHEMA__/currency_test/g' | docker exec -i "$id" psql -X -U postgres
