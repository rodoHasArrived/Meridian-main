#!/usr/bin/env bash
# Run at the repository root. No production parameters, port bindings or host mounts.
set -euo pipefail
if (( $# > 1 )); then echo 'Specify only the PostgreSQL major version (16 or 17).' >&2; exit 2; fi
case "${1-17}" in
    16) image=postgres:16.14-alpine ;;
    17) image=$(python -c 'from build.python.cli.integration_env import POSTGRES_IMAGE; print(POSTGRES_IMAGE)') ;;
    *) echo 'Use PostgreSQL 16 or 17.' >&2; exit 2 ;;
esac

docker run --rm --init -i --network none --user postgres --entrypoint bash "$image" -s <<'REHEARSAL'
set -euo pipefail
trap 'echo "Physical recovery fixture failed at line $LINENO." >&2' ERR
umask 077
export LC_ALL=C TZ=UTC PGUSER=postgres PGDATABASE=postgres PGCONNECT_TIMEOUT=3
root=$(mktemp -d)
export PGHOST="$root"
mkdir "$root/archive"

sql() { psql -XqwAt -v ON_ERROR_STOP=1 -c "$1"; }
backup() {
    pg_basebackup -D "$1" --checkpoint=fast --wal-method=stream --manifest-checksums=SHA256 --no-password
    pg_verifybackup "$1"
}
stop_and_check() {
    pg_ctl -s -D "$1" -m fast -w -t 60 stop
    pg_checksums --check -D "$1"
}
set_password() {
    local password
    password=$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')
    test "${#password}" = 64
    printf '%s\n%s\n' "$password" "$password" |
        psql -Xqw -v ON_ERROR_STOP=1 -c '\password reader_a'
    printf '127.0.0.1:5432:postgres:reader_a:%s\n' "$password" > "$root/$1"
}
reader() {
    PGPASSFILE="$root/$1" psql -XqwAt -v ON_ERROR_STOP=1 -h 127.0.0.1 -U reader_a \
        -c "SELECT string_agg(id::text, ',' ORDER BY id) FROM observations"
}
refuse_reader() {
    local message
    if message=$(reader "$1" 2>&1) || ! grep -Fq "$2" <<<"$message"; then
        echo "Unexpected authentication result for the $1 credential." >&2
        exit 1
    fi
}

# The socket is only for setup. The synthetic reader must authenticate on loopback.
initdb -D "$root/source" --auth-local=trust --auth-host=scram-sha-256 --data-checksums \
    --wal-segsize=4 --locale=C --encoding=UTF8 > /dev/null
cat >> "$root/source/postgresql.conf" <<CONFIG
listen_addresses = '127.0.0.1'
unix_socket_directories = '$root'
archive_mode = on
archive_command = 'test ! -e $root/archive/%f && cp %p $root/archive/%f'
CONFIG
pg_ctl -s -D "$root/source" -l "$root/source.log" -w -t 60 start
sql 'SHOW server_version'
sql 'CREATE ROLE reader_a LOGIN;
     CREATE TABLE observations (id integer PRIMARY KEY, amount numeric(28,10) NOT NULL);
     GRANT SELECT ON observations TO reader_a;
     INSERT INTO observations VALUES (1, 0.0000000001);'
set_password retired
original_oid=$(sql "SELECT oid FROM pg_roles WHERE rolname = 'reader_a'")
test "$(reader retired)" = 1
backup "$root/first"

# Both commits must be outside the streamed base backup. Choose a UTC minute
# between them on the server clock. The wait is at most one minute.
sql 'SELECT pg_switch_wal()' > /dev/null
sql 'INSERT INTO observations VALUES (2, -42.1234567891)'
before=$(sql 'SELECT pg_current_wal_flush_lsn()')
target=$(sql "SELECT date_trunc('minute', clock_timestamp()) + interval '1 minute'")
echo "Restoring to $target between two base backups."
sql "SELECT pg_sleep_until(timestamptz '$target' + interval '0.1 seconds')" > /dev/null
sql 'INSERT INTO observations VALUES (3, 81.0000000007)'
after=$(sql 'SELECT pg_current_wal_flush_lsn()')
set_password current
test "$(reader current)" = 1,2,3
refuse_reader retired 'password authentication failed'
last=$(sql 'SELECT pg_walfile_name(pg_current_wal_insert_lsn())')
backup "$root/second"
for ((i=0; i<120; i++)); do
    if [[ $(sql "SELECT last_archived_wal >= '$last' AND failed_count = 0 FROM pg_stat_archiver") == t ]]; then break; fi
    sleep 0.5
done
test "$i" -lt 120
test -s "$root/archive/$last"
stop_and_check "$root/source"

restore() {
    local name=$1 command=$2 path="$root/$1" logfile="$root/$1.log" status=0
    cp -a "$root/first" "$path"
    cat >> "$path/postgresql.auto.conf" <<CONFIG
archive_mode = off
hot_standby = off
restore_command = '$command'
recovery_target_time = '$target'
recovery_target_inclusive = on
recovery_target_timeline = '1'
recovery_target_action = 'promote'
CONFIG
    touch "$path/recovery.signal"

    # pg_ctl can report success while the postmaster is still in standby.
    # Wait for the server's final decision, then check the actual recovery state.
    pg_ctl -s -D "$path" -w -t 90 -l "$logfile" start > "$path-start.log" 2>&1 || status=$?
    for ((i=0; i<300; i++)); do
        if grep -Eq 'database system is shut down|database system is ready to accept connections' "$logfile"; then
            break
        fi
        sleep 0.2
    done
    if [[ $name == missing ]]; then
        grep -Fq 'recovery ended before configured recovery target was reached' "$logfile"
        grep -Fq 'database system is shut down' "$logfile"
        if grep -Fq 'ready to accept connections' "$logfile" || pg_isready -q; then
            echo 'The incomplete restore exposed a server.' >&2
            exit 1
        fi
        echo "Missing archive refused by the server (pg_ctl exit $status)."
        return
    fi
    test "$status" = 0
    grep -Fq 'recovery stopping before commit of transaction' "$logfile"
    grep -Fq 'database system is ready to accept connections' "$logfile"
    test "$(sql 'SHOW data_directory')" = "$path"
    test "$(sql "SELECT NOT pg_is_in_recovery()
        AND pg_last_wal_replay_lsn() >= '$before'::pg_lsn
        AND pg_last_wal_replay_lsn() < '$after'::pg_lsn
        AND pg_last_xact_replay_timestamp() <= '$target'::timestamptz")" = t
    sql 'SELECT pg_last_wal_replay_lsn(), pg_last_xact_replay_timestamp()'
}

restore missing false
restore recovered "cp $root/archive/%f %p"
test "$(sql "SELECT array_agg(amount ORDER BY id) = ARRAY[0.0000000001,-42.1234567891]
              FROM observations")" = t

# Physical recovery also rolled back the login, without changing its OID.
test "$(sql "SELECT oid FROM pg_roles WHERE rolname = 'reader_a'")" = "$original_oid"
test "$(reader retired)" = 1,2
refuse_reader current 'password authentication failed'
sql 'ALTER ROLE reader_a NOLOGIN'
refuse_reader retired 'is not permitted to log in'
test "$(sql "SELECT count(*) FROM pg_stat_activity WHERE usename = 'reader_a'")" = 0
stop_and_check "$root/recovered"
pg_verifybackup "$root/first"
echo 'Verified recovery boundary, exact amounts and return of the retired credential. Recovered login disabled.'
REHEARSAL
