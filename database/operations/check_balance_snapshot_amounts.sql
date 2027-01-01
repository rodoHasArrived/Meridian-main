-- Read-only parity gate. Run with psql -X -v schema=fund_accounts.
-- A missing, incompatible or altered observation blocks a switch. Never
-- infer a lost digit from the compatibility amounts.
\set ON_ERROR_STOP on
\if :{?require_ready}
\else
    \set require_ready 0
\endif
begin isolation level repeatable read read only;
set local search_path = pg_catalog, pg_temp;
set local row_security = off;
set local idle_in_transaction_session_timeout = '30s';
set local lock_timeout = '2s';
select :'require_ready' = '1' as strict_check where :'require_ready' in ('0','1')
\gset
\if :strict_check
    \ir verify_balance_snapshot_stage.sql
    select exists (
        select from :"schema".account_balance_snapshot_amounts a
        where a.provenance is null or a.provenance not in ('Legacy6','Observed')
           or not exists (select from :"schema".account_balance_snapshot s where s.snapshot_id = a.snapshot_id)
    ) or exists (
        select from :"schema".account_balance_precision_exceptions e
        where not exists (select from :"schema".account_balance_snapshot s where s.snapshot_id = e.snapshot_id)
    ) as invalid_evidence
    \gset
    \if :invalid_evidence
        do $$ begin raise exception 'Orphaned balance evidence or invalid provenance. Review the restore.'; end $$;
    \endif
\else
    \set uses_exact 'false'
\endif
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
           a.unrealized_pnl, a.realized_pnl)) as mismatched_backfill,
       count(*) filter (where :uses_exact and a.provenance is distinct from 'Observed') as invalid_exact
from :"schema".account_balance_snapshot s
left join :"schema".account_balance_snapshot_amounts a using (snapshot_id)
left join :"schema".account_balance_precision_exceptions e using (snapshot_id)
\gset counts_
-- Preserve the seven-column inventory consumed by older operator scripts.
select :'counts_snapshots'::bigint as snapshots, :'counts_missing'::bigint as missing,
       :'counts_precision_exceptions'::bigint as precision_exceptions,
       :'counts_retained_six_place'::bigint as retained_six_place,
       :'counts_source_observations'::bigint as source_observations,
       :'counts_mismatched_mirrors'::bigint as mismatched_mirrors,
       :'counts_mismatched_backfill'::bigint as mismatched_backfill;
\if :strict_check
    select :'counts_invalid_exact'::bigint as invalid_exact,
           greatest(:'counts_missing'::bigint, :'counts_precision_exceptions'::bigint,
                    :'counts_mismatched_mirrors'::bigint, :'counts_mismatched_backfill'::bigint,
                    :'counts_invalid_exact'::bigint) = 0 as ready
    \gset
    \echo Missing or misclassified exact observations = :invalid_exact
    \if :ready
    \else
        do $$ begin raise exception 'Balance cutover blocked. Review missing, exceptional or incompatible observations.'; end $$;
    \endif
\endif
commit;
