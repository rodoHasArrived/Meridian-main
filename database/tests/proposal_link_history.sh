#!/usr/bin/env bash
# Run from the repository root. All connections use this isolated PostgreSQL container.
set -euo pipefail

id=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker stop --time 5 "$id" >/dev/null' EXIT
for attempt in {1..180}; do
    if docker exec "$id" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
docker exec "$id" pg_isready -h 127.0.0.1 -U postgres >/dev/null

psql_fixture() {
    docker exec -i "$id" psql -U postgres -XqAt -v ON_ERROR_STOP=1 -v VERBOSITY=verbose "$@"
}

dir=src/Meridian.Storage/Ledger/Migrations
{
    cat <<'SQL'
begin;
create schema fixture;
create table fixture.ledger_books(ledger_book_id uuid primary key);
create table fixture.journal_entries(journal_entry_id uuid primary key);
SQL
    sed 's/__SCHEMA__/fixture/g' "$dir/V_ledger_062__intercompany_proposals.sql"
    cat <<'SQL'
set local search_path = fixture, pg_catalog;
insert into ledger_books values ('00000000-0000-0000-0000-000000000001');
insert into journal_entries select lpad(to_hex(i),32,'0')::uuid from generate_series(1,10000)i;
insert into intercompany_proposals
    (proposal_id,tenant_id,source_book_id,source_journal_id,source_payload,source_digest)
select journal_entry_id, 'alpha', '00000000-0000-0000-0000-000000000001', journal_entry_id, '{}', 'fixture'
from journal_entries;
insert into intercompany_proposal_links
    (tenant_id,request_id,proposal_id,target_book_id,target_journal_id,actor,reason,recorded_at)
select tenant_id,proposal_id,proposal_id,source_book_id,source_journal_id,'ops','original','2026-02-01'
from intercompany_proposals where proposal_id <> '00000000-0000-0000-0000-000000000002';
insert into intercompany_proposal_links
    (tenant_id,request_id,proposal_id,target_book_id,target_journal_id,actor,reason,recorded_at)
select tenant,lpad(to_hex(i),32,'0')::uuid,proposal_id,source_book_id,source_journal_id,'ops',label,stamp::timestamptz
from intercompany_proposals cross join
    (values (20001,'alpha','tie winner','2026-02-01'),(20002,'alpha','older','2026-01-01'),
            (20003,'beta','other tenant','2026-03-01')) as evidence(i,tenant,label,stamp)
where proposal_id='00000000-0000-0000-0000-000000000001';
create view latest as
select p.proposal_id, (select l.reason from intercompany_proposal_links l
    where l.tenant_id=p.tenant_id and l.proposal_id=p.proposal_id
    order by l.recorded_at desc,l.request_id desc limit 1) as reason
from intercompany_proposals p where p.tenant_id='alpha' and p.proposal_id<='00000000-0000-0000-0000-000000000020';
create table expected as table latest;
create table original as table intercompany_proposal_links;
commit;
SQL
} | psql_fixture

apply_index() {
    {
        echo "begin; set local lock_timeout = '150ms';"
        sed 's/__SCHEMA__/fixture/g' "$dir/V_ledger_107__proposal_link_history.sql"
        cat <<'SQL'
do $$
begin
    if current_setting('lock_timeout') <> '150ms' then
        raise exception 'link migration changed the operator lock timeout';
    end if;
end $$;
commit;
SQL
    } | psql_fixture
}

# Keep a live writer transaction open until a separate connection refuses the lock.
coproc WRITER { psql_fixture; }
writer_pid=$WRITER_PID
WRITER_IN=${WRITER[1]}
WRITER_OUT=${WRITER[0]}
echo "begin; lock table fixture.intercompany_proposal_links in row exclusive mode; select 'ready';" >&"$WRITER_IN"
read -r -t 60 ready <&"$WRITER_OUT"
test "$ready" = ready
if failure=$(apply_index 2>&1); then
    echo "Build unexpectedly acquired SHARE while the writer was active." >&2
    exit 1
fi
[[ "$failure" == *55P03* ]] || { echo "$failure" >&2; exit 1; }
echo 'rollback; \q' >&"$WRITER_IN"
wait "$writer_pid"
test "$(psql_fixture -c "select to_regclass('fixture.ix_intercompany_proposal_links_latest') is null")" = t
apply_index
psql_fixture <<'SQL'
set search_path = fixture, pg_catalog;
analyze intercompany_proposal_links;
do $$
begin
    if not exists (select from pg_index where indexrelid='ix_intercompany_proposal_links_latest'::regclass
                   and indisvalid and indisready and not indisunique
                   and pg_get_indexdef(indexrelid) like
                       '% USING btree (proposal_id, tenant_id, recorded_at DESC, request_id DESC)') then
        raise exception 'index missing or invalid';
    end if;
    if not exists (select from latest where reason='tie winner') or
       not exists (select from latest where reason is null) or
       exists ((table latest except all table expected) union all (table expected except all table latest)) or
       exists ((table intercompany_proposal_links except all table original)
               union all (table original except all table intercompany_proposal_links)) then
        raise exception 'the migration changed the evidence or latest-link selection';
    end if;
end $$;
explain (analyze, buffers, timing off) select * from latest;
SQL
echo 'Proposal link upgrade, writer contention, retry, tenant filtering, ties and missing links passed.'
