#!/usr/bin/env bash
# Run from the repository root. All logins and grants exist only in this container.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --rm --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$pg" >/dev/null' EXIT
for attempt in {1..90}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
psql_in_container() {
    docker exec -i "$pg" psql -Xq -U postgres --set ON_ERROR_STOP=on "$@"
}
# Use the reporting runner's quoted schema substitution and a non-superuser owner.
{
    echo 'create role report_owner login; create schema "ReportScope" authorization report_owner;'
    echo 'set role report_owner;'
    echo 'alter default privileges revoke execute on functions from public;'
    for file in src/Meridian.Storage/Reporting/Migrations/0{0[1-9],1[0-7]}_*.sql; do
        echo 'begin;'
        sed 's/__SCHEMA__/"ReportScope"/g' "$file"
        echo
        echo 'commit;'
    done
} | psql_in_container
provision() {
    { echo 'set role report_owner;'; cat database/operations/grant_reporting_reader.sql; } |
        psql_in_container -v schema=ReportScope -v reader="$1" -v tenant="$2"
}
psql_in_container <database/tests/reporting_reader_setup.sql
if provision reader_a alpha >/dev/null 2>&1; then echo 'Granted access before cutover' >&2; exit 1; fi
echo 'set role report_owner; select "ReportScope".activate_reporting_login_isolation();' | psql_in_container
if provision db_owner alpha >/dev/null 2>&1; then echo 'Accepted database owner' >&2; exit 1; fi
if provision operator_job alpha >/dev/null 2>&1; then echo 'Accepted privileged reader' >&2; exit 1; fi
if provision reader_a all >/dev/null 2>&1; then echo 'Accepted wildcard tenant' >&2; exit 1; fi
provision reader_a alpha
provision reader_b beta
psql_in_container <database/tests/reporting_reader_isolation.sql
deprovision() {
    { echo 'set role report_owner;'; cat database/operations/revoke_reporting_reader.sql; } |
        psql_in_container -v schema=ReportScope -v reader="$1"
}
if deprovision reader_b >/dev/null 2>&1; then echo 'Revoked recycled name' >&2; exit 1; fi
deprovision reader_a
if echo 'set session authorization reader_a; select tenant_id from "ReportScope".reporting_artifact_catalog;' |
    psql_in_container >/dev/null 2>&1; then echo 'Column grant remained' >&2; exit 1; fi
