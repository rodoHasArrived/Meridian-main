#!/usr/bin/env bash
# Execute from the repository root. The fixture never uses a host database.
set -euo pipefail

id=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker stop --time 5 "$id" >/dev/null' EXIT
for attempt in {1..180}; do
    if docker exec "$id" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
docker exec "$id" pg_isready -h 127.0.0.1 -U postgres >/dev/null

dir=src/Meridian.Storage/Ledger/Migrations
{
    cat <<'SQL'
begin;
create schema fixture;
set search_path = fixture, pg_catalog;
create table ledger_books(ledger_book_id uuid primary key);
create table tax_lots(tax_lot_record_id uuid primary key);
create table journal_entries(journal_entry_id uuid primary key);
SQL
    cat "$dir/V_ledger_055__bond_coupon_recognition.sql"
    cat <<'SQL'
insert into ledger_books values ('00000000-0000-0000-0000-000000000001');
insert into tax_lots select lpad(to_hex(i),32,'0')::uuid from generate_series(1,5000)i;
insert into journal_entries select lpad(to_hex(i),32,'0')::uuid from generate_series(1,15002)i;
insert into bond_coupon_recognition(receipt_id, ledger_book_id, account_id, tax_lot_record_id,
    run_id, previous_receipt_id, journal_entry_id, posted_at, payload)
select 'r-'||i, '00000000-0000-0000-0000-000000000001', '00000000-0000-0000-0000-000000000002',
    lpad(to_hex((i+2)/3),32,'0')::uuid, 'run-'||i,
    case when i%3<>1 then 'r-'||(i-1) end, lpad(to_hex(i),32,'0')::uuid,
    '2026-01-01'::timestamptz + i * interval '1 second', 'exact-'||i
from generate_series(1,15000)i;
create table original as table bond_coupon_recognition;
create view latest as
select r.receipt_id,r.payload from bond_coupon_recognition r
where r.ledger_book_id='00000000-0000-0000-0000-000000000001'
  and r.account_id='00000000-0000-0000-0000-000000000002'
  and r.tax_lot_record_id=lpad(to_hex(5000),32,'0')::uuid
  and not exists (select 1 from bond_coupon_recognition child where child.previous_receipt_id=r.receipt_id)
order by r.posted_at desc,r.receipt_id desc limit 1;
create table prior as table latest;
commit;
begin;
SQL
    cat "$dir/V_ledger_108__coupon_receipt_lookups.sql"
    cat <<'SQL'
rollback;
do $$
begin
    if to_regclass('ix_bond_coupon_recognition_previous_receipt') is not null then
        raise exception 'the aborted build left an index behind';
    end if;
end $$;
begin;
set local lock_timeout = '150ms';
SQL
    cat "$dir/V_ledger_108__coupon_receipt_lookups.sql"
    cat <<'SQL'
do $$
begin
    if current_setting('lock_timeout') <> '150ms' then
        raise exception 'coupon migration changed the operator lock timeout';
    end if;
end $$;
commit;
analyze bond_coupon_recognition;
do $$
begin
    if not exists (select from pg_index where indexrelid='ix_bond_coupon_recognition_previous_receipt'::regclass
                   and indisvalid and indisready and indpred is not null and not indisunique
                   and pg_get_indexdef(indexrelid) like
                       '% USING btree (previous_receipt_id) WHERE (previous_receipt_id IS NOT NULL)') then
        raise exception 'missing partial index';
    end if;
    if not exists (select from latest where receipt_id='r-15000' and payload='exact-15000') or
       exists ((table latest except all table prior) union all (table prior except all table latest)) or
       exists ((table original except all table bond_coupon_recognition)
               union all (table bond_coupon_recognition except all table original)) then
        raise exception 'upgrade changed receipt evidence or chain head';
    end if;
    begin
        update bond_coupon_recognition set payload='edited' where receipt_id='r-15000';
        raise exception 'receipt rewrite unexpectedly succeeded';
    exception when sqlstate '55000' then null;
    end;
end $$;
explain (analyze, buffers, timing off) select * from latest;
insert into bond_coupon_recognition(receipt_id, ledger_book_id, account_id, tax_lot_record_id,
    run_id, previous_receipt_id, journal_entry_id, posted_at, payload)
select 'new-head', ledger_book_id, account_id, tax_lot_record_id, 'next-run', receipt_id,
       lpad(to_hex(15001),32,'0')::uuid, '2026-01-02', 'next' from original where receipt_id='r-15000';
do $$
begin
    if not exists (select from latest where receipt_id='new-head') then
        raise exception 'successor did not replace the prior chain head';
    end if;
    begin
        insert into bond_coupon_recognition(receipt_id, ledger_book_id, account_id, tax_lot_record_id,
            run_id, previous_receipt_id, journal_entry_id, posted_at, payload)
        select 'fork', ledger_book_id, account_id, tax_lot_record_id, 'fork-run', receipt_id,
               lpad(to_hex(15002),32,'0')::uuid, '2026-01-03', 'fork' from original where receipt_id='r-15000';
        raise exception 'receipt fork unexpectedly succeeded';
    exception when unique_violation then null;
    end;
end $$;
SQL
} | sed 's/__SCHEMA__/fixture/g' | docker exec -i "$id" psql -U postgres -XqAt -v ON_ERROR_STOP=1
echo 'Coupon index rollback, populated upgrade, receipt equality, chain advance, fork and rewrite refusal passed.'
