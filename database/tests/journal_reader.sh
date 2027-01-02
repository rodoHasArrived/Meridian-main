#!/usr/bin/env bash
# Run from the repository root. Only this network-isolated disposable server is used.
set -euo pipefail
export LC_ALL=C
source database/tests/reader_credentials.sh
version=${1:-16}
pg=$(start_reader_test "$version")
trap 'docker rm -fv "$pg" >/dev/null' EXIT
for attempt in {1..150}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
run_sql() {
    local login=$1
    shift
    docker exec -i "$pg" psql -XqAt -v ON_ERROR_STOP=1 -v VERBOSITY=verbose -U "$login" -d postgres "$@"
}
reject() {
    local message=$1 result
    shift
    if result=$("$@" 2>&1) || ! grep -Fq "$message" <<<"$result"; then
        printf 'Expected rejection %s. Got %s\n' "$message" "$result" >&2
        exit 1
    fi
}
provision() {
    run_sql book_owner -v schema=books -v reader="$1" -v tenant="$2" <database/operations/grant_journal_reader.sql
}
revoke_reader() {
    run_sql book_owner -v schema=books -v reader="$1" <database/operations/revoke_journal_reader.sql
}
run_sql postgres <<'SQL'
create role book_owner login;
grant create on database postgres to book_owner;
create role reader_a login;
create role reader_b login;
create role other_role login;
create role replay_service login;
create role privileged login bypassrls;
create schema books authorization book_owner;
SQL
dir=src/Meridian.Storage/Ledger/Migrations
apply() {
    { echo 'begin;'; sed 's/__SCHEMA__/books/g' "$1"; echo; echo 'commit;'; }
}
{
    echo 'set search_path = books, pg_catalog;'
    for file in "$dir"/V_ledger_00{1,2,3}__*.sql; do apply "$file"; done
    cat <<'SQL'
insert into ledger_books (ledger_book_id, fund_profile_id, fund_structure_node_id, fund_structure_node_kind,
                          display_name, base_currency, created_at, updated_at)
select md5('book-'||i)::uuid, 'Fund-'||i,gen_random_uuid(),'Fund','Fixture','USD',now(),now()
from generate_series(1,4) i;
insert into accounting_periods (period_id,ledger_book_id,fiscal_year,period_no,label,start_date,end_date,status,opened_at)
select md5('period-'||i)::uuid,md5('book-'||i)::uuid,2025,i,'p'||i,'2025-01-01','2025-01-31','Open',now()
from generate_series(1,4) i;
insert into journal_entries (journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata)
select md5('entry-'||i)::uuid,gen_random_uuid(),md5('period-'||i)::uuid,'2025-01-01','private','{"hidden":true}'
from generate_series(1,5) i;
SQL
    for file in "$dir"/V_ledger_0{0[4-9],1[0-9],20}__*.sql; do apply "$file"; done
    cat <<'SQL'
insert into fund_profile_tenancy (fund_profile_id,tenant_id)
values ('fund-1',' A '),('fund-2','b'),('fund-3','a');
update ledger_books set tenant_id = case when fund_profile_id='Fund-2' then 'b' else 'a' end;
update accounting_periods set tenant_id = case when period_no=1 then ' a ' when period_no=4 then 'a' else 'b' end;
grant usage on schema books to replay_service;
grant select on journal_entries to replay_service;
SQL
    apply "$dir/V_ledger_106__book_journal_reader.sql"
} | run_sql book_owner
read_headers='select journal_entry_id from books.tenant_journal_headers'
reject 42501 run_sql reader_a -c "$read_headers"
reject 'no rows returned' provision replay_service a
reject 'no rows returned' provision privileged a
run_sql postgres -c 'grant create on database postgres to reader_a'
reject 'no rows returned' provision reader_a a
run_sql postgres -c 'revoke create on database postgres from reader_a'
reject 'no rows returned' provision reader_a unknown
reject 'no rows returned' provision reader_a all
if [[ $version == 17 ]]; then
    run_sql book_owner -c 'grant maintain on books.ledger_books to reader_a'
    reject 'no rows returned' provision reader_a a
    run_sql book_owner -c 'revoke maintain on books.ledger_books from reader_a'
fi
run_sql postgres -c 'grant reader_a to other_role'
reject 'no rows returned' provision reader_a a
run_sql postgres -c 'revoke reader_a from other_role'
run_sql book_owner -c 'grant usage on sequence books.journal_entries_global_sequence_seq to reader_a'
reject 'no rows returned' provision reader_a a
run_sql book_owner -c 'revoke usage on sequence books.journal_entries_global_sequence_seq from reader_a'
run_sql book_owner -c 'grant select on sequence books.journal_entries_global_sequence_seq to public'
reject 'no rows returned' provision reader_a a
run_sql book_owner -c 'revoke select on sequence books.journal_entries_global_sequence_seq from public'
provision reader_a a
provision reader_b b
expected=$(run_sql book_owner -c "select md5('entry-1')::uuid")
other=$(run_sql book_owner -c "select md5('entry-2')::uuid")
check_reader_credentials journal books "$expected" "$other"
run_sql book_owner -c 'alter view books.tenant_journal_headers set (security_barrier=false)'
surface=journal schema=books allowed=$expected denied=$other reject_reader_probe 'Missing journal security barrier'
run_sql book_owner -c 'alter view books.tenant_journal_headers set (security_barrier=true)'
run_sql book_owner -c 'grant select on books.journal_entries to reader_a'
surface=journal schema=books allowed=$expected denied=$other reject_reader_probe 'Unexpected reader privileges'
run_sql book_owner -c 'revoke select on books.journal_entries from reader_a'
[[ $(run_sql reader_a -c "$read_headers") == "$expected" ]]
[[ $(run_sql reader_b -c "$read_headers") == "$other" ]]
[[ $(run_sql replay_service -c 'select count(*) from books.journal_entries') == 5 ]]
[[ $(run_sql reader_a -c "set app.tenant_id='b'; $read_headers") == "$expected" ]]
reject 42501 run_sql reader_a -c 'select * from books.journal_entries'
reject 42501 run_sql reader_a -c 'select * from books.journal_reader_logins'
reject 42501 run_sql reader_a -c 'select * from books.fund_profile_tenancy'
reject 42501 run_sql reader_a -c 'delete from books.journal_entries'
reject 42501 run_sql reader_a -c "select nextval('books.journal_entries_global_sequence_seq')"
reject 42501 run_sql reader_a -c 'select last_value from books.journal_entries_global_sequence_seq'
reject 42703 run_sql reader_a -c 'select metadata from books.tenant_journal_headers'
# A role granted accidentally after provisioning cannot impersonate the mapped login.
run_sql postgres -c 'grant reader_a to other_role'
[[ -z $(run_sql other_role -c "set role reader_a; $read_headers") ]]
run_sql postgres -c 'revoke reader_a from other_role'
run_sql book_owner -c "update books.fund_profile_tenancy set tenant_id='b' where fund_profile_id='fund-1'"
[[ -z $(run_sql reader_a -c "$read_headers") ]]
[[ $(run_sql reader_b -c "select count(journal_entry_id) from books.tenant_journal_headers") == 1 ]]
run_sql postgres -c 'alter role reader_b rename to previous_reader'
[[ -z $(run_sql previous_reader -c "$read_headers") ]]
run_sql postgres -c 'create role reader_b login'
run_sql book_owner -c 'grant usage on schema books to reader_b; grant select on books.tenant_journal_headers to reader_b'
[[ -z $(run_sql reader_b -c "$read_headers") ]]
reject 'no rows returned' revoke_reader reader_b
revoke_reader reader_a
reject 42501 run_sql reader_a -c "$read_headers"
[[ $(run_sql replay_service -c 'select count(*) from books.journal_entries') == 5 ]]
echo 'Tenant journal visibility, privilege, stale ownership, revocation and global replay checks passed.'
