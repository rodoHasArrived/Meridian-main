-- Migration: fund-accounts / exact_balance_reads
-- Append-only: never rename or renumber applied migrations.
-- A capture-only observation is historical evidence. Select exact amounts
-- only for parents accepted by the new writer. This constant default
-- needs a brief ACCESS EXCLUSIVE lock and no rewrite on supported versions.
set local lock_timeout = '2s';

alter table __SCHEMA__.account_balance_snapshot
    add column if not exists use_exact_amounts boolean not null default false;

comment on column __SCHEMA__.account_balance_snapshot.use_exact_amounts is
    'Set only by the exact writer at insertion. An earlier snapshot always retains its six-place result.';

create or replace function __SCHEMA__.check_exact_snapshot_amounts() returns trigger
language plpgsql set search_path = pg_catalog, pg_temp as $$
begin
    if not exists (
        select 1 from __SCHEMA__.account_balance_snapshot_amounts a
        where a.snapshot_id = new.snapshot_id and a.provenance = 'Observed'
          and (new.cash_balance, new.securities_market_value, new.accrued_interest,
               new.pending_settlement, new.unrealized_pnl, new.realized_pnl)
              is not distinct from
              (round(a.cash_balance, 6), round(a.securities_market_value, 6),
               round(a.accrued_interest, 6), round(a.pending_settlement, 6),
               round(a.unrealized_pnl, 6), round(a.realized_pnl, 6))
    ) then
        raise exception 'Missing or incompatible exact snapshot amounts' using errcode = '23514';
    end if;
    return null;
end
$$;

-- The writer inserts both rows with one data-modifying CTE. Check the
-- committed representation at the transaction boundary, including nulls.
-- Fund accounts can reapply a script. PostgreSQL does not support
-- replacing a constraint trigger. Keep the installed trigger and fail
-- closed on an unexpected binding instead of removing a live guard.
do $$
declare
    installed pg_catalog.pg_trigger%rowtype;
begin
    select * into installed from pg_catalog.pg_trigger
    where tgrelid = '__SCHEMA__.account_balance_snapshot'::regclass
      and tgname = 'check_exact_snapshot_amounts';
    if not found then
        create constraint trigger check_exact_snapshot_amounts
            after insert on __SCHEMA__.account_balance_snapshot
            deferrable initially deferred for each row when (new.use_exact_amounts)
            execute function __SCHEMA__.check_exact_snapshot_amounts();
    elsif installed.tgfoid <> '__SCHEMA__.check_exact_snapshot_amounts()'::regprocedure
          or not installed.tgdeferrable or not installed.tginitdeferred
          or installed.tgtype <> 5 or installed.tgenabled not in ('O','A') then
        raise exception 'Unexpected exact balance guard. Review before continuing';
    end if;
end
$$;

-- No subsequent writer can reinterpret a historical balance or change
-- the compatibility mirror after the deferred check.
create or replace trigger retain_exact_snapshot_amounts
    before update on __SCHEMA__.account_balance_snapshot
    for each row when (old.use_exact_amounts or old.use_exact_amounts is distinct from new.use_exact_amounts)
    execute function __SCHEMA__.reject_snapshot_amount_mutation();

-- Owner-only contract step. Install only after draining and retiring legacy
-- writers. Keep historical six-place data readable without revalidating it.
create or replace function __SCHEMA__.activate_exact_balance_writes() returns void
language plpgsql security invoker set search_path = pg_catalog, pg_temp set lock_timeout = '2s'
as $$
begin
    alter table __SCHEMA__.account_balance_snapshot
        add constraint new_snapshots_require_exact_amounts check (use_exact_amounts) not valid;
end
$$;

revoke execute on function __SCHEMA__.activate_exact_balance_writes() from public;
