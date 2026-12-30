#!/usr/bin/env bash
# Run from the repository root. Only the temporary, network-disabled server is used.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --rm --network none --tmpfs /var/lib/postgresql/data \
    --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$pg" >/dev/null' EXIT
for attempt in {1..90}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done

query() {
    docker exec -i "$pg" psql -XqAt -v ON_ERROR_STOP=1 -d postgres -U postgres "$@"
}

check_metadata() {
    docker exec -i "$pg" psql -XqAt -v schema="$1" -d postgres -U reviewer \
        < database/operations/check_journal_line_metadata.sql
}

refuse() {
    local result
    if result=$(check_metadata "$1" 2>&1) || ! grep -Fq "$2" <<<"$result"; then
        echo "Expected refusal for schema $1" >&2
        exit 1
    fi
    if grep -Fqi confidential <<<"$result"; then
        echo 'The preflight emitted a journal description.' >&2
        exit 1
    fi
    echo "$result"
}

evidence() {
    query <<'SQL' | sha256sum
select to_jsonb(j) from retained.journal_entries j order by journal_entry_id;
select to_jsonb(l) from retained.journal_legs l order by entry_id;
select to_jsonb(s) from retained.journal_entry_integrity_seals s order by journal_entry_id;
select to_jsonb(g) from retained.ledger_event_audit_genesis g order by subject_kind,subject_id;
SQL
}

dir=src/Meridian.Storage/Ledger/Migrations
{
    echo 'set client_min_messages = warning;'
    for file in "$dir"/V_ledger_0{0[1-9],1[0-9],2[0-9],3[0-5]}__*.sql; do
        echo 'begin;'
        sed 's/__SCHEMA__/retained/g' "$file"
        echo
        echo 'commit;'
    done
} | query

query <<'SQL'
create role reviewer login;
alter role reviewer set default_transaction_read_only = on;
grant usage on schema retained to reviewer;
grant select on retained.journal_entries, retained.journal_legs to reviewer;

-- The two time zones name the same instant.
begin;
insert into retained.journal_entries(journal_entry_id, aggregate_id, period_id, occurred_at, description)
values (md5('ok')::uuid, gen_random_uuid(), gen_random_uuid(), '2025-01-02 01:00+00', 'Confidential');
insert into retained.journal_legs(entry_id, journal_entry_id, line_no, aggregate_id, period_id,
                                 occurred_at, account_name, account_type, debit, credit, description)
select gen_random_uuid(), journal_entry_id, n, aggregate_id, period_id, '2025-01-01 20:00-05',
       'Cash', 'Asset', 2-n, n-1, description
from retained.journal_entries cross join generate_series(1,2)n;
commit;
SQL
result=$(check_metadata retained)
grep -Fq 'headers 1 legs 2 blank_descriptions 0' <<<"$result"
grep -Fq 'different_instants 0 different_descriptions 0' <<<"$result"

# Sealing checks balance and records the leg count. It accepts differing metadata.
query <<'SQL'
begin;
insert into retained.journal_entries(journal_entry_id,aggregate_id,period_id,occurred_at,description)
select md5(label)::uuid,gen_random_uuid(),gen_random_uuid(),'2025-01-02Z',
       case when label = 'blank' then U&'\00A0\2028\3000' else 'Confidential' end
from (values ('blank'), ('case'), ('time')) cases(label);
insert into retained.journal_legs(entry_id, journal_entry_id, line_no, aggregate_id, period_id,
                                  occurred_at, account_name, account_type, debit, credit, description)
select gen_random_uuid(), journal_entry_id, n, aggregate_id, period_id,
       case when journal_entry_id=md5('time')::uuid and n=1 then occurred_at + interval '1 microsecond' else occurred_at end,
       'Cash', 'Asset', 2-n, n-1,
       case when journal_entry_id=md5('case')::uuid and n=2 then 'confidential' else description end
from retained.journal_entries cross join generate_series(1,2)n where journal_entry_id<>md5('ok')::uuid;
commit;
SQL
{
    echo 'begin;'
    sed 's/__SCHEMA__/retained/g' "$dir"/V_ledger_036__ledger_event_audit_chain.sql
    echo
    echo 'commit;'
} | query
[[ $(query -c 'select count(*) from retained.journal_entry_integrity_seals') == 4 ]]
[[ $(query -c "select count(*) from retained.ledger_event_audit_genesis where subject_kind='journal'") == 4 ]]
before=$(evidence)
result=$(refuse retained 'Journal metadata check failed')
grep -Fq 'headers 4 legs 8 blank_descriptions 1 empty_headers 0 orphan_legs 0' <<<"$result"
grep -Fq 'different_instants 1 different_descriptions 1' <<<"$result"
[[ $before == "$(evidence)" ]]

# Check each failure independently on copies of the retained tables. No source row is edited.
copy_pair() {
    query -v copy="$1" -v header="$2" -v legs="$3" <<'SQL'
create schema :"copy";
create table :"copy".journal_entries as select * from retained.journal_entries where journal_entry_id=md5(:'header')::uuid;
create table :"copy".journal_legs as select * from retained.journal_legs where journal_entry_id=md5(:'legs')::uuid;
grant usage on schema :"copy" to reviewer;
grant select on all tables in schema :"copy" to reviewer;
SQL
}

single_failure() {
    local result
    copy_pair "$1" "$2" "$3"
    result=$(refuse "$1" 'Journal metadata check failed')
    grep -Fq "$4" <<<"$result"
    grep -Fq "$5" <<<"$result"
}

complete='headers 1 legs 2 blank_descriptions 0 empty_headers 0 orphan_legs 0'
matching='different_instants 0 different_descriptions 0'
single_failure CaseOnly case case "$complete" 'different_instants 0 different_descriptions 1'
single_failure TimeOnly time time "$complete" 'different_instants 1 different_descriptions 0'
single_failure BlankOnly blank blank 'headers 1 legs 2 blank_descriptions 1 empty_headers 0 orphan_legs 0' "$matching"
single_failure NoLegs ok absent 'headers 1 legs 0 blank_descriptions 0 empty_headers 1 orphan_legs 0' "$matching"
single_failure NoHeader absent ok 'headers 0 legs 2 blank_descriptions 0 empty_headers 0 orphan_legs 2' "$matching"

copy_pair Restricted ok ok
query -c 'alter table "Restricted".journal_legs enable row level security'
refuse Restricted 'row-level security policy' >/dev/null
refuse 'Restricted"' 'Expected journal tables' >/dev/null
echo 'Journal metadata, pre-chain upgrade, read-only evidence, incomplete copy and RLS refusals passed.'
