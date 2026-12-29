-- The parent keeps its six-place compatibility amounts. This expansion has no
-- table rewrite or scan. The FK takes SHARE ROW EXCLUSIVE on the parent.
set local lock_timeout = '2s';

create table if not exists __SCHEMA__.account_balance_snapshot_amounts (
    snapshot_id uuid primary key references __SCHEMA__.account_balance_snapshot (snapshot_id),
    provenance text not null default 'Observed' check (provenance in ('Legacy6', 'Observed')),
    cash_balance numeric(38,10) not null,
    securities_market_value numeric(38,10),
    accrued_interest numeric(38,10),
    pending_settlement numeric(38,10),
    unrealized_pnl numeric(38,10),
    realized_pnl numeric(38,10),
    -- A dual write must still fit the six-place mirror. This also limits
    -- reads to at most 28 digits, within System.Decimal's exact range.
    constraint balance_amounts_mirror_range check (
        greatest(abs(cash_balance), abs(securities_market_value), abs(accrued_interest),
                 abs(pending_settlement), abs(unrealized_pnl), abs(realized_pnl))
            < 999999999999999999.9999995)
);

comment on table __SCHEMA__.account_balance_snapshot_amounts is
    'Append-only balance observations keyed to an account snapshot. Legacy6 copies only the digits retained before cutover. Observed retains up to ten places from the source.';

-- Keep the entire observation when one field exceeds the money scale. The
-- unconstrained source decimals are evidence for review, never rounded to
-- satisfy the projection and never promoted by the historical backfill.
create table if not exists __SCHEMA__.account_balance_precision_exceptions (
    snapshot_id uuid primary key references __SCHEMA__.account_balance_snapshot (snapshot_id),
    cash_balance numeric not null,
    securities_market_value numeric,
    accrued_interest numeric,
    pending_settlement numeric,
    unrealized_pnl numeric,
    realized_pnl numeric,
    constraint balance_amounts_exceed_scale check (
        (cash_balance, securities_market_value, accrued_interest, pending_settlement,
         unrealized_pnl, realized_pnl) is distinct from
        (round(cash_balance,10), round(securities_market_value,10), round(accrued_interest,10),
         round(pending_settlement,10), round(unrealized_pnl,10), round(realized_pnl,10)))
);

comment on table __SCHEMA__.account_balance_precision_exceptions is
    'Exact source observations that exceed the money scale. Any exception blocks the balance read cutover.';

create or replace function __SCHEMA__.reject_snapshot_amount_mutation()
returns trigger language plpgsql set search_path = pg_catalog, pg_temp as $$
begin
    raise exception 'Retained balance amounts cannot be changed' using errcode = '55000';
end
$$;

create or replace trigger keep_snapshot_amounts
    before update or delete or truncate on __SCHEMA__.account_balance_snapshot_amounts
    for each statement execute function __SCHEMA__.reject_snapshot_amount_mutation();

create or replace trigger keep_snapshot_precision_exceptions
    before update or delete or truncate on __SCHEMA__.account_balance_precision_exceptions
    for each statement execute function __SCHEMA__.reject_snapshot_amount_mutation();

-- Each call is one restartable, bounded transaction. Advance by the last
-- examined UUID, even on conflicts. A new pass catches late legacy commits.
-- Invoker rights only. No search-path dependency or implicit tenant grant.
create or replace function __SCHEMA__.backfill_balance_snapshot_amounts(
    after_id uuid, batch_size integer)
returns table (through_id uuid, examined bigint, copied bigint)
language plpgsql set search_path = pg_catalog, pg_temp as $$
begin
    if batch_size is null or batch_size not between 1 and 5000 then
        raise exception 'Expected a batch of 1 to 5000 snapshots' using errcode = '22023';
    end if;
    return query
    with batch as materialized (
        select snapshot_id, cash_balance, securities_market_value, accrued_interest,
               pending_settlement, unrealized_pnl, realized_pnl
        from __SCHEMA__.account_balance_snapshot
        -- Keep an indexable lower bound even with a generic function plan.
        where snapshot_id >= coalesce(after_id, '00000000-0000-0000-0000-000000000000'::uuid)
          and snapshot_id is distinct from after_id
        order by snapshot_id limit batch_size
    ), added as (
        insert into __SCHEMA__.account_balance_snapshot_amounts
            (snapshot_id, provenance, cash_balance, securities_market_value, accrued_interest,
             pending_settlement, unrealized_pnl, realized_pnl)
        select snapshot_id, 'Legacy6', cash_balance, securities_market_value, accrued_interest,
               pending_settlement, unrealized_pnl, realized_pnl
        from batch
        where not exists (
            select from __SCHEMA__.account_balance_precision_exceptions e
            where e.snapshot_id = batch.snapshot_id)
        order by snapshot_id
        on conflict (snapshot_id) do nothing
        returning snapshot_id
    )
    select (select snapshot_id from batch order by snapshot_id desc limit 1),
           (select count(*) from batch), (select count(*) from added);
end
$$;

revoke execute on function __SCHEMA__.backfill_balance_snapshot_amounts(uuid, integer) from public;
