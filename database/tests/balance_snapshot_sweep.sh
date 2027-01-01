#!/usr/bin/env bash
# Populated rehearsal only. Accept a PostgreSQL version, never a database URL.
set -euo pipefail
export LC_ALL=C
case "${1:-16}" in
    16) image=postgres:16.14-alpine ;;
    17) image=$(python -c 'from build.python.cli.integration_env import POSTGRES_IMAGE; print(POSTGRES_IMAGE)') ;;
    *) echo 'Use PostgreSQL 16 or 17' >&2; exit 1 ;;
esac
pg=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust "$image")
trap 'docker rm -fv "$pg" >/dev/null' EXIT
for attempt in {1..150}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
docker cp database/operations "$pg:/tmp/operations"
db=postgres
stage=023
run_sql() {
    docker exec -i "$pg" psql -XqAt -v ON_ERROR_STOP=1 -U postgres -d "$db" \
        -v database="$db" -v operator=postgres -v schema=fund_accounts -v stage="$stage" "$@"
}
batch() {
    run_sql -v batch_size=2 "$@" -f /tmp/operations/advance_balance_snapshot_backfill.sql
}
gate() {
    run_sql -v require_ready=1 "$@" -f /tmp/operations/check_balance_snapshot_amounts.sql
}
expect() {
    local wanted=$1 received
    shift
    received=$("$@")
    if [[ "$received" != "$wanted" ]]; then
        printf 'Expected %s. Got %s\n' "$wanted" "$received" >&2
        exit 1
    fi
}
reject() {
    local reason=$1 result
    shift
    if result=$("$@" 2>&1) || ! grep -Fq "$reason" <<<"$result"; then
        printf 'Expected rejection %s. Got %s\n' "$reason" "$result" >&2
        exit 1
    fi
}
dir=src/Meridian.Storage/FundAccounts/Migrations
apply_sql() {
    for file in "$@"; do
        echo 'begin;'
        sed 's/__SCHEMA__/fund_accounts/g' "$file"
        echo
        echo 'commit;'
    done | run_sql
}
apply_sql "$dir"/0{0[1-9],1[0-9],2[0-2]}_*.sql
run_sql <<'SQL'
set search_path = fund_accounts, pg_catalog;
insert into account_definition (account_id, account_type, account_code, display_name, base_currency, effective_from)
values ('10000000-0000-0000-0000-000000000001', 'Bank', 'A', 'A', 'USD', '2026-01-01Z');
insert into account_balance_snapshot
    (snapshot_id, account_id, as_of_date, currency, cash_balance, unrealized_pnl, source)
select ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid,
       '10000000-0000-0000-0000-000000000001', date '2026-01-01' + n, 'USD',
       -0.123456, n, 'prior'
from generate_series(0, 8, 2) n;
SQL
apply_sql "$dir"/023_*.sql
# The production runner records the applied filename in the migration transaction.
run_sql <<'SQL'
create table fund_accounts.fund_account_schema_migrations(filename text primary key);
insert into fund_accounts.fund_account_schema_migrations values ('023_balance_snapshot_amounts.sql');
SQL
switch_stage() {
    apply_sql "$dir"/024_*.sql
    run_sql -c "insert into fund_accounts.fund_account_schema_migrations values ('024_exact_balance_reads.sql')"
    stage=024
}
# Independent partial restores and a capture with finer source digits.
run_sql -c 'create database partial_restore template postgres'
run_sql -c 'create database capture template postgres'
run_sql -c 'create database bad_evidence template postgres'
prefix=00000000-0000-0000-0000-00000000000
reject 'Unexpected balance migration stage' batch -v apply=1 -v stage=024
reject 'Unexpected balance migration stage' gate -v stage=024
expect "f|2|2|0|0|${prefix}2" batch
for setting in database=other operator=other schema=other batch_size=0 batch_size=5001 apply=yes; do
    reject 'no rows returned' batch -v apply=1 -v "$setting"
done
reject 'invalid input syntax' batch -v apply=1 -v after_id=invalid
reject 'Balance cutover blocked' gate
expect 0 run_sql -c 'select count(*) from fund_accounts.account_balance_snapshot_amounts'

# Reuse the last acknowledged cursor after losing a response. A lower UUID
# that commits behind the cursor is found only on the final sweep from zero.
expect "t|2|2|2|0|${prefix}2" batch -v apply=1
expect "t|2|0|0|0|${prefix}2" batch -v apply=1
run_sql <<'SQL'
insert into fund_accounts.account_balance_snapshot
    (snapshot_id, account_id, as_of_date, currency, cash_balance, source)
values ('00000000-0000-0000-0000-000000000001','10000000-0000-0000-0000-000000000001',
        date '2026-02-01','USD',-42.123456,'late');
SQL
expect "t|2|2|2|0|${prefix}6" batch -v apply=1 -v after_id="${prefix}2"
expect "t|1|1|1|0|${prefix}8" batch -v apply=1 -v after_id="${prefix}6"
expect 't|0|0|0|0|' batch -v apply=1 -v after_id="${prefix}8"
reject 'Balance cutover blocked' gate
expect "t|6|1|1|0|${prefix}8" batch -v apply=1 -v batch_size=5000
expect $'6|0|0|6|0|0|0\nMissing or misclassified exact observations = 0' gate
reject 'no rows returned' gate -v database=other
reject 'no rows returned' gate -v operator=other
switch_stage
reject 'Unexpected balance migration stage' batch -v apply=1 -v stage=023
reject 'Unexpected balance migration stage' gate -v stage=023
run_sql <<'SQL'
set search_path = fund_accounts, pg_catalog;
with added as (
    insert into account_balance_snapshot
        (snapshot_id, account_id, as_of_date, currency, cash_balance, source, use_exact_amounts)
    values ('00000000-0000-0000-0000-000000000009','10000000-0000-0000-0000-000000000001',
            date '2026-02-02','USD',-42.1234567891,'exact',true)
    returning snapshot_id
)
insert into account_balance_snapshot_amounts (snapshot_id,cash_balance)
select snapshot_id,-42.1234567891 from added;
SQL
expect "t|7|0|0|0|${prefix}9" batch -v apply=1 -v batch_size=5000
expect $'7|0|0|6|1|0|0\nMissing or misclassified exact observations = 0' gate
expect -42.1234567891 run_sql -c "select cash_balance from fund_accounts.account_balance_snapshot_amounts where provenance='Observed'"

db=bad_evidence
stage=023
# Model dropped CHECK and FK constraints on a damaged logical restore.
run_sql <<'SQL'
set search_path = fund_accounts, pg_catalog;
alter table account_balance_snapshot_amounts drop constraint account_balance_snapshot_amounts_provenance_check;
insert into account_balance_snapshot_amounts(snapshot_id,cash_balance,unrealized_pnl,provenance)
select snapshot_id,cash_balance,unrealized_pnl,'Unknown' from account_balance_snapshot;
SQL
reject 'invalid provenance' gate

db=capture
run_sql <<'SQL'
set search_path = fund_accounts, pg_catalog;
insert into account_balance_precision_exceptions(snapshot_id,cash_balance,unrealized_pnl)
values ('00000000-0000-0000-0000-000000000000',-0.12345600001,0);
SQL
expect "t|5|4|4|1|${prefix}8" batch -v apply=1 -v batch_size=5
reject 'Balance cutover blocked' gate

run_sql <<'SQL'
set search_path = fund_accounts, pg_catalog;
alter table account_balance_precision_exceptions drop constraint account_balance_precision_exceptions_snapshot_id_fkey;
delete from account_balance_snapshot where snapshot_id = '00000000-0000-0000-0000-000000000000';
SQL
reject 'Orphaned balance evidence' gate

db=partial_restore
# Model a missing sidecar before restoring any deferred constraints.
run_sql <<'SQL'
set search_path = fund_accounts, pg_catalog;
alter table account_balance_snapshot add column use_exact_amounts boolean not null default false;
update account_balance_snapshot set use_exact_amounts = true
where snapshot_id = '00000000-0000-0000-0000-000000000002';
SQL
reject 'Unexpected balance migration stage' batch -v apply=1
switch_stage
run_sql -c 'alter table fund_accounts.account_balance_snapshot alter column use_exact_amounts drop not null'
reject 'Unexpected balance migration stage' batch -v apply=1
reject 'Unexpected balance migration stage' gate
run_sql -c 'alter table fund_accounts.account_balance_snapshot alter column use_exact_amounts set not null'
reject 'required exact observation is absent' batch -v apply=1
expect 0 run_sql -c 'select count(*) from fund_accounts.account_balance_snapshot_amounts'
# Even a numerically identical Legacy6 projection cannot satisfy the gate.
run_sql -c 'select * from fund_accounts.backfill_balance_snapshot_amounts(null,5)' >/dev/null
reject 'required exact observation is absent' batch
reject 'Balance cutover blocked' gate
run_sql -c 'alter table fund_accounts.account_balance_snapshot drop column use_exact_amounts cascade'
reject 'Unexpected balance migration stage' batch -v apply=1
reject 'Unexpected balance migration stage' gate
reject 'Unexpected balance migration stage' gate -v stage=023
echo 'Backfill preview, cursor recovery, late commits, strict parity and damaged restore passed.'
