#!/usr/bin/env bash
# From the repo root. No external database is accepted.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --rm --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$pg" >/dev/null' EXIT
for attempt in {1..90}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
dir=src/Meridian.Storage/Ledger/Migrations
psql_test() {
    docker exec -i "$pg" psql -XqAt -U postgres -v ON_ERROR_STOP=1 -v VERBOSITY=verbose "$@"
}
migrate() {
    { echo 'begin;'; cat "$dir"/V_ledger_*__normalized_posting_identity.sql; echo 'commit;'; } |
        sed "s/__SCHEMA__/$1/g" | psql_test
}
for schema in dirty clean; do
    cat "$dir"/V_ledger_{001,005,013}__*.sql | sed "s/__SCHEMA__/$schema/g" | psql_test
done
psql_test <<'SQL'
insert into dirty.journal_entries(journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata)
select gen_random_uuid(), '10000000-0000-0000-0000-000000000001', gen_random_uuid(),
       '2026-01-01Z', 'fixture', jsonb_build_object('idempotencyKey',k)
from unnest(array['Repeated',' REPEATED  ']) k;
insert into clean.journal_entries(journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata)
select gen_random_uuid(), '10000000-0000-0000-0000-000000000001', gen_random_uuid(),
       '2026-01-01Z', 'fixture', jsonb_build_object('idempotencyKey','key-'||n)
from generate_series(1,20000) n;
create table clean.before_upgrade as table clean.journal_entries;
analyze clean.journal_entries;
SQL
[[ $(psql_test -v schema=dirty <database/operations/posting_identity_preflight.sql) == '1|2' ]]
[[ $(psql_test -v schema=clean <database/operations/posting_identity_preflight.sql) == '0|0' ]]
if result=$(migrate dirty 2>&1); then echo 'accepted legacy collisions' >&2; exit 1; fi
[[ $result == *23505* && $result != *REPEATED* && $result != *Repeated* ]]
[[ $(psql_test -c 'select count(*) from dirty.journal_entries') == 2 ]]
[[ $(psql_test -c "select to_regclass('dirty.ux_journal_entries_normalized_identity') is null") == t ]]
probe() {
    psql_test <<'SQL'
explain (analyze, buffers, timing off)
select journal_entry_id from clean.journal_entries
where aggregate_id = '10000000-0000-0000-0000-000000000001'
  and nullif(btrim(metadata ->> 'idempotencyKey'), '') is not null
  and lower(btrim(metadata ->> 'idempotencyKey')) = lower('KEY-42');
SQL
}
echo 'Before'
probe
migrate clean
echo 'After'
probe
psql_test <<'SQL'
set search_path = clean, pg_catalog;
do $$
declare
    scope uuid := '10000000-0000-0000-0000-000000000001';
    rejected_by text;
begin
    if exists ((table before_upgrade except all table journal_entries)
               union all (table journal_entries except all table before_upgrade))
    then raise exception 'journal changed'; end if;
    begin
        insert into journal_entries(journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata)
        values (gen_random_uuid(), scope, gen_random_uuid(), now(), 'retry', '{"idempotencyKey":" key-42 "}');
        raise exception 'duplicate accepted';
    exception when unique_violation then
        get stacked diagnostics rejected_by = constraint_name;
        if rejected_by <> 'ux_journal_entries_normalized_identity' then raise; end if;
    end;
    insert into journal_entries(journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata)
    select gen_random_uuid(), scope, gen_random_uuid(), now(), 'blank', jsonb_build_object('idempotencyKey',k)
    from unnest(array['', ' ', ' ', null, null]) k;
    insert into journal_entries(journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata)
    values (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), now(), 'other', '{"idempotencyKey":" KEY-42 "}');
end $$;
SQL
