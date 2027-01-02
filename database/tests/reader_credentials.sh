#!/usr/bin/env bash
# Sourced by the two reader rehearsals. Only the short-lived container holds the
# synthetic secrets. Its Unix socket is for setup, TCP requires SCRAM on loopback.
start_reader_test() {
    local image
    case "$1" in
        16) image=postgres:16.14-alpine ;;
        17) image=$(python -c 'from build.python.cli.integration_env import POSTGRES_IMAGE; print(POSTGRES_IMAGE)') ;;
        *) echo 'Use PostgreSQL 16 or 17' >&2; return 1 ;;
    esac
    docker run -d --rm --network none --env POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256 \
        "$image" sh -ec '
            export POSTGRES_PASSWORD="$(od -An -N32 -tx1 /dev/urandom | tr -d " \n")"
            exec docker-entrypoint.sh postgres
        '
}

rotate_test_credential() {
    docker exec -u postgres "$pg" sh -ec '
        umask 077
        secret=$(od -An -N32 -tx1 /dev/urandom | tr -d " \n")
        test "${#secret}" = 64
        printf "%s\n%s\n" "$secret" "$secret" | psql -Xqw -v ON_ERROR_STOP=1 -d postgres -c "\password reader_a"
        if test -f /tmp/active; then mv /tmp/active /tmp/retired; fi
        printf "127.0.0.1:5432:postgres:reader_a:%s\n" "$secret" > /tmp/active
        secret=$(od -An -N32 -tx1 /dev/urandom | tr -d " \n")
        printf "%s\n%s\n" "$secret" "$secret" | psql -Xqw -v ON_ERROR_STOP=1 -d postgres -c "\password postgres"
        printf "127.0.0.1:5432:postgres:postgres:%s\n" "$secret" >> /tmp/active
    '
}

reader_probe() {
    local oid
    oid=$(docker exec "$pg" psql -XqAt -U postgres -c "select oid from pg_roles where rolname='reader_a'")
    docker exec -i -u postgres -e PGPASSFILE=/tmp/active "$pg" \
        psql -Xqw -h 127.0.0.1 -U reader_a -d postgres -v ON_ERROR_STOP=1 \
        -v database=postgres -v reader=reader_a -v reader_oid="$oid" \
        -v surface="$surface" -v schema="$schema" -v expected="$allowed" -v excluded="$denied" "$@" \
        -f - <database/operations/check_tenant_reader.sql
}

reject_reader_probe() {
    local message=$1 result
    shift
    if result=$(reader_probe "$@" 2>&1) || ! grep -Fq "$message" <<<"$result"; then
        printf 'Expected reader check to reject with %s. Got %s\n' "$message" "$result" >&2
        exit 1
    fi
}

check_reader_credentials() {
    local surface=$1 schema=$2 allowed=$3 denied=$4 result
    rotate_test_credential
    reader_probe
    reject_reader_probe 'Unexpected reader identity' -v reader=reader_b
    reject_reader_probe 'Unexpected reader identity' -v reader_oid=0
    reject_reader_probe 'Unexpected reader identity' -v database=wrong_database
    reject_reader_probe 'Unexpected reader identity' -U postgres -c 'set session authorization reader_a'
    reject_reader_probe 'two distinct fixtures' -v excluded="$allowed"
    reject_reader_probe 'reader isolation failure' -v expected="$denied" -v excluded="$allowed"
    rotate_test_credential
    if result=$(docker exec -u postgres -e PGPASSFILE=/tmp/retired "$pg" \
        psql -Xqw -h 127.0.0.1 -U reader_a -d postgres -c 'select 1' 2>&1) \
        || ! grep -Fq 'password authentication failed' <<<"$result"; then
        echo 'Did not reject the retired password' >&2
        exit 1
    fi
    reader_probe
    docker exec "$pg" psql -Xq -U postgres -c "grant create on database postgres to reader_a"
    reject_reader_probe 'Unexpected reader identity'
    docker exec "$pg" psql -Xq -U postgres -c "revoke create on database postgres from reader_a"
    reader_probe
}
