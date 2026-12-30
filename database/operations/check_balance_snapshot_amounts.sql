-- Read-only parity gate. Run with psql -X -v schema=fund_accounts.
-- A missing, incompatible or altered observation blocks a switch. Never
-- infer a lost digit from the compatibility amounts.
\set ON_ERROR_STOP on
begin read only;
select count(*) as snapshots,
       count(*) filter (where a.snapshot_id is null and e.snapshot_id is null) as missing,
       count(*) filter (where e.snapshot_id is not null) as precision_exceptions,
       count(*) filter (where a.provenance='Legacy6') as retained_six_place,
       count(*) filter (where a.provenance='Observed') as source_observations,
       count(*) filter (where a.snapshot_id is not null and
          (s.cash_balance, s.securities_market_value, s.accrued_interest, s.pending_settlement,
           s.unrealized_pnl, s.realized_pnl) is distinct from
          (round(a.cash_balance,6), round(a.securities_market_value,6), round(a.accrued_interest,6),
           round(a.pending_settlement,6), round(a.unrealized_pnl,6), round(a.realized_pnl,6))) as mismatched_mirrors,
       count(*) filter (where a.provenance='Legacy6' and
          (s.cash_balance, s.securities_market_value, s.accrued_interest, s.pending_settlement,
           s.unrealized_pnl, s.realized_pnl) is distinct from
          (a.cash_balance, a.securities_market_value, a.accrued_interest, a.pending_settlement,
           a.unrealized_pnl, a.realized_pnl)) as mismatched_backfill
from :"schema".account_balance_snapshot s
left join :"schema".account_balance_snapshot_amounts a using (snapshot_id)
left join :"schema".account_balance_precision_exceptions e using (snapshot_id);
commit;
