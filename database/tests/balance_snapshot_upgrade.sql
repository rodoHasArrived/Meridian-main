set search_path = fund_accounts, pg_catalog;
set timezone = 'UTC';
insert into account_definition
    (account_id, account_type, account_code, display_name, base_currency, effective_from)
values ('10000000-0000-0000-0000-000000000001', 'Bank', 'A', 'A', 'USD', '2026-01-01Z');
insert into account_balance_snapshot
    (snapshot_id, account_id, as_of_date, currency, cash_balance, securities_market_value,
     accrued_interest, pending_settlement, unrealized_pnl, realized_pnl, source)
select ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid,
       '10000000-0000-0000-0000-000000000001', date '2026-01-01' + n, 'USD',
       999999999999999999.999999, -0.123456, 1.1234567, null, n, -n, 'prior'
from generate_series(0, 4) n;
create temporary table before_upgrade as table account_balance_snapshot;
begin;
-- @expand
commit;

-- Interrupted transaction loses only its own projection work.
begin;
select * from backfill_balance_snapshot_amounts(null, 2);
rollback;
do $$
declare b record;
begin
    if exists (select from account_balance_snapshot_amounts) then raise exception 'partial batch'; end if;
    begin
        perform backfill_balance_snapshot_amounts(null, null);
        raise exception 'unbounded backfill';
    exception when invalid_parameter_value then null;
    end;
    select * into b from backfill_balance_snapshot_amounts(null, 2);
    if b.examined <> 2 or b.copied <> 2 then raise exception 'bad first batch'; end if;
    select * into b from backfill_balance_snapshot_amounts(null, 2);
    if b.through_id <> '00000000-0000-0000-0000-000000000001' or b.copied <> 0
        then raise exception 'bad replay'; end if;
    select * into b from backfill_balance_snapshot_amounts(b.through_id, 5);
    if b.examined <> 3 or b.copied <> 3 then raise exception 'bad resume'; end if;
    select * into b from backfill_balance_snapshot_amounts(b.through_id, 5);
    if b.through_id is not null or b.examined <> 0 or b.copied <> 0 then raise exception 'bad end'; end if;
    if exists (
        select 1 from before_upgrade s full join account_balance_snapshot_amounts a using (snapshot_id)
        where s.snapshot_id is null or a.provenance is distinct from 'Legacy6'
           or (s.cash_balance, s.securities_market_value, s.accrued_interest, s.pending_settlement,
               s.unrealized_pnl, s.realized_pnl) is distinct from
              (a.cash_balance, a.securities_market_value, a.accrued_interest, a.pending_settlement,
               a.unrealized_pnl, a.realized_pnl))
    then raise exception 'lost nullable or rounded historical value'; end if;
    if exists ((table account_balance_snapshot except all table before_upgrade)
               union all (table before_upgrade except all table account_balance_snapshot))
    then raise exception 'rewrote historical evidence'; end if;
end $$;

-- The compatibility columns stay readable. A fresh sweep cannot overwrite observations.
with accepted as (
    insert into account_balance_snapshot
        (snapshot_id, account_id, as_of_date, currency, cash_balance, source)
    values ('20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001',
            date '2026-02-01', 'USD', -0.0000000001, 'current')
    returning snapshot_id
)
insert into account_balance_snapshot_amounts (snapshot_id, provenance, cash_balance)
select snapshot_id, 'Observed', -0.0000000001 from accepted;
do $$
begin
    if (select copied from backfill_balance_snapshot_amounts(null, 100)) <> 0
        or not exists (select from account_balance_snapshot_amounts a
            join account_balance_snapshot s using (snapshot_id)
            where a.provenance = 'Observed' and a.cash_balance = -0.0000000001 and s.cash_balance = 0)
    then raise exception 'exact observation lost'; end if;
    begin
        update account_balance_snapshot_amounts set cash_balance=0;
        raise exception 'mutation allowed';
    exception when object_not_in_prerequisite_state then null;
    end;
    begin
        delete from account_balance_snapshot_amounts;
        raise exception 'deletion allowed';
    exception when object_not_in_prerequisite_state then null;
    end;
    begin
        truncate account_balance_snapshot_amounts;
        raise exception 'truncate allowed';
    exception when object_not_in_prerequisite_state then null;
    end;
end $$;

with accepted as (
    insert into account_balance_snapshot
        (snapshot_id, account_id, as_of_date, currency, cash_balance, source)
    values ('30000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001',
            date '2026-02-02', 'USD', 0.00000000001, 'fine')
    returning snapshot_id
)
insert into account_balance_precision_exceptions(snapshot_id, cash_balance)
select snapshot_id, 0.00000000001 from accepted;
do $$
begin
    if (select copied from backfill_balance_snapshot_amounts(null, 50)) <> 0
       or not exists (select from account_balance_precision_exceptions where cash_balance = 0.00000000001)
    then raise exception 'over-scale evidence was lost or promoted by backfill'; end if;
    begin
        truncate account_balance_precision_exceptions;
        raise exception 'exception truncation allowed';
    exception when object_not_in_prerequisite_state then null;
    end;
end $$;
