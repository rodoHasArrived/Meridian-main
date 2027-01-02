#!/usr/bin/env bash
# From the repository root. No external connection parameters.
set -euo pipefail
export LC_ALL=C
case "${1:-16}" in
    16) image=postgres:16.14-alpine ;;
    17) image=$(python -c 'from build.python.cli.integration_env import POSTGRES_IMAGE; print(POSTGRES_IMAGE)') ;;
    *) echo 'Use PostgreSQL 16 or 17' >&2; exit 1 ;;
esac
pg=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust \
    "$image" -c max_prepared_transactions=10)
trap 'docker rm -fv "$pg" >/dev/null' EXIT
for attempt in {1..150}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
sql() {
    docker exec -i "$pg" psql -XqAt -v ON_ERROR_STOP=1 -U postgres "$@"
}
inventory() {
    local action=$1 schema=fixture
    if [[ $action == reporting-* ]]; then schema=Fixture; fi
    shift
    sql -v database=postgres -v schema="$schema" -v configured_schema=Fixture -v window="$action" "$@" < database/operations/check_data_layer_locks.sql
}
reject() {
    local match=$1 result
    shift
    if result=$(inventory "$@" 2>&1) || ! grep -Fq "$match" <<<"$result"; then
        printf 'Expected refusal %s. Got %s\n' "$match" "$result" >&2
        exit 1
    fi
}
# A prepared transaction exercises holders with no backend PID. These are
# synthetic lock targets, plus the complete Reporting 001–017 definitions.
{
    echo 'create schema fixture; create schema "Fixture"; create table "Fixture".reporting_schema_migrations(id int);'
    for name in ledger_journal_schema_migrations fund_account_schema_migrations schema_migrations \
        ledger_books ledger_book_identity_revisions journal_legs journal_entries \
        fund_profile_tenancy accounting_periods intercompany_proposal_links bond_coupon_recognition \
        bank_statement_line account_balance_snapshot account_definition account_sync_history \
        account_margin_snapshot option_series_projection; do
        printf 'create table fixture.%s(id int);\n' "$name"
    done
    for file in src/Meridian.Storage/Reporting/Migrations/0{0[1-9],1[0-7]}_*.sql; do
        echo 'begin;'
        sed 's/__SCHEMA__/"Fixture"/g' "$file"
        echo
        echo 'commit;'
    done
} | sql
hold() {
    sql -c "begin; set local search_path = fixture,\"Fixture\",pg_catalog; $1; prepare transaction 'held'" >/dev/null
}
release() {
    sql -c "rollback prepared 'held'"
}
for action in ledger-10{3..9} fund-02{2..5} fund-validate fund-contract security-089 reporting-017 reporting-activate; do
    result=$(inventory "$action")
    [[ $result == *'conflicting_held=0  conflicting_queued=0'* ]]
done
reject 'no rows returned' unknown
reject 'no rows returned' ledger-108 -v database=other
reject 'no rows returned' ledger-108 -v schema=Fixture
reject 'no rows returned' ledger-108 -v configured_schema=other
reject 'no rows returned' reporting-017 -v configured_schema=fixture
hold 'lock table ledger_books, journal_entries, bond_coupon_recognition, account_definition in row exclusive mode'
reject 'journal_entries  ShareLock  missing=f  conflicting_held=1' ledger-105
reject 'bond_coupon_recognition  ShareLock  missing=f  conflicting_held=1' ledger-108
reject 'ledger_books  ShareRowExclusiveLock  missing=f  conflicting_held=1' ledger-109
reject 'account_definition  AccessExclusiveLock  missing=f  conflicting_held=1' fund-025
inventory ledger-106 >/dev/null
inventory fund-validate >/dev/null
release
hold 'lock table ledger_books, account_definition, journal_entries in share mode'
reject 'conflicting_held=1' ledger-109
reject 'conflicting_held=1' fund-validate
inventory ledger-104 >/dev/null
release
hold 'lock table reporting_financial_impact_revisions, ledger_journal_schema_migrations in access share mode'
reject 'reporting_financial_impact_revisions  AccessExclusiveLock' reporting-activate
reject 'ledger_journal_schema_migrations  AccessExclusiveLock' ledger-108
inventory reporting-017 >/dev/null
release
hold "select pg_advisory_xact_lock(hashtextextended('meridian.ledger.migrations.Fixture',0))"
reject 'migration advisory lock  ExclusiveLock  missing=f  conflicting_held=1' ledger-107
inventory security-089 >/dev/null
release

# Serializable table predicate locks are not heavyweight blockers. Keep the
# reader open on an unrelated key until the SHARE inventory finishes.
hold 'select pg_advisory_xact_lock(15,27)'
sql -c "set statement_timeout='60s'; begin isolation level serializable;
        select count(*) from fixture.journal_entries; select pg_advisory_xact_lock(15,27); commit" >/dev/null &
serial_reader=$!
for attempt in {1..60}; do
    predicates=$(sql -c "select count(*) from pg_locks where relation='fixture.journal_entries'::regclass and mode='SIReadLock'")
    if [[ $predicates == 1 ]]; then break; fi
    sleep 1
done
[[ $predicates == 1 ]]
inventory ledger-104 >/dev/null
release
wait "$serial_reader"

# A queued exclusive lock conflicts with even a view's read lock. The inventory
# must complete without waiting in that queue or trying to clear the blocker.
hold 'lock table journal_entries in access share mode'
sql -c "set statement_timeout='60s'; begin; lock table fixture.journal_entries in access exclusive mode; rollback" &
waiter=$!
for attempt in {1..60}; do
    if [[ $(sql -c "select count(*) from pg_locks where relation='fixture.journal_entries'::regclass and not granted") == 1 ]]; then
        break
    fi
    sleep 1
done
reject 'journal_entries  AccessShareLock  missing=f  conflicting_held=0  conflicting_queued=1' ledger-106
release
wait "$waiter"
inventory ledger-106 >/dev/null
sql -c 'alter table fixture.bond_coupon_recognition rename to unexpected'
reject 'bond_coupon_recognition  ShareLock  missing=t' ledger-108
echo 'Checked data layer lock windows, prepared holders, advisory conflicts, compatible work, queues and missing targets.'
