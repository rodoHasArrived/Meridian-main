-- Optional aggregate inventory for a database owner. No installation, reset or
-- raw prices, identifiers, role names or statement text in the result.
-- psql -X -v database=... -v schema=... -v days=30 -f price_workload_profile.sql
\set ON_ERROR_STOP on
\if :{?days}
\else
    \set days 30
\endif
\if :{?statements}
\else
    \set statements 0
\endif
begin isolation level repeatable read read only;
set local search_path = pg_catalog, pg_temp;
set local timezone = 'UTC';
set local row_security = off;
set local lock_timeout = '2s';
set local statement_timeout = '120s';
set local idle_in_transaction_session_timeout = '30s';

select :'statements' = '1' as include_statements, d.oid as database_oid
from pg_database d cross join pg_namespace n
join pg_class c on c.relnamespace=n.oid
where d.datname=current_database() and d.datname::text=:'database'
  and n.nspname::text=:'schema' and n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
  and c.relname='security_raw_prices' and c.relkind='r' and not c.relispartition
  and :'days'::int between 1 and 366 and :'statements' in ('0','1')
\gset

-- A full scan. Include zero-write days and exclude the current partial UTC day.
with daily as (
    select recorded_at::date as day, count(*) as n
    from :"schema".security_raw_prices
    where recorded_at >= current_date - :'days'::int and recorded_at < current_date
    group by 1
), counts as (
    select coalesce(d.n,0) as n
    from generate_series(1,:'days'::int) i
    left join daily d on d.day = current_date - i
)
select current_date as through_exclusive_utc, :'days'::int as complete_days,
       count(*) as retained_rows, count(distinct security_id) as securities,
       count(distinct (security_id,source_id)) as security_sources,
       max(price_as_of::date)-min(price_as_of::date)+1 as days_of_history,
       count(*) filter (where price_exact is null) as legacy_rows,
       count(*) filter (where recorded_at > price_as_of + interval '24 hours') as recorded_after_one_day,
       (select sum(n) from counts) as new_rows_in_window,
       (select max(n) from counts) as peak_daily_new_rows,
       pg_total_relation_size(format('%I.security_raw_prices',:'schema')::regclass) as total_bytes
from :"schema".security_raw_prices;

\if :include_statements
    -- Requires existing instrumentation and authorized visibility. These are
    -- cumulative, best-effort shape counts, independent of the row window above.
    select n.nspname as extension_schema
    from pg_extension e join pg_namespace n on n.oid=e.extnamespace
    where e.extname='pg_stat_statements' and pg_has_role(current_user,'pg_read_all_stats','USAGE')
    \gset
    with normalized as (
        select calls, regexp_replace(lower(query), '[[:space:]]+', ' ', 'g') as body
        from :"extension_schema".pg_stat_statements
        where dbid=:'database_oid'::oid and toplevel and query is not null
    ), shapes as (
        select calls,
            case when body like 'insert into % as retained %on conflict %' then 'retain'
                 when body like 'select distinct on (source_id) %' then 'latest'
                 when body like 'select security_id, %' and body like '%recorded_at > %union %' then 'late'
                 when body like 'select %' then 'other_select' end as workload
        from normalized
        where strpos(body, ' ' || :'schema' || '.security_raw_prices ') > 0
    )
    select clock_timestamp() as collected_at, stats_reset, dealloc,
           (select sum(calls) from shapes where workload='retain') as retain_calls,
           (select sum(calls) from shapes where workload='latest') as latest_calls,
           (select sum(calls) from shapes where workload='late') as late_check_calls,
           (select sum(calls) from shapes where workload='other_select') as unclassified_select_calls
    from :"extension_schema".pg_stat_statements_info;
\endif
commit;
