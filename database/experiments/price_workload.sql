-- Rendered only by price_workload.py inside its disposable PostgreSQL instance.
begin;
set local timezone = 'UTC';
set local statement_timeout = '30min';
set local search_path = prices, pg_catalog;
create schema prices;
create table securities (security_id uuid primary key);
-- @migrations

create temp table settings as
select :'securities'::int as securities, :'basket'::int as basket, :'sources'::int as sources,
       :'samples'::int as samples, :'rows'::int as expected, :'annual_first'::boolean as annual_first,
       make_timestamptz(2026 - :'years'::int,1,1,0,0,0,'UTC') as oldest, 24 / :'hours'::int as per_day;
insert into securities select md5(i::text)::uuid from generate_series(1, :'securities'::int) i;
create table annual (like security_raw_prices including all) partition by range (price_as_of);
alter table annual add foreign key (security_id) references securities;
do $$
begin
    for y in (select extract(year from oldest)::int from settings)..2025 loop
        execute format('create table annual_%s partition of annual for values from (%L) to (%L)',
                       y, make_date(y,1,1), make_date(y+1,1,1));
    end loop;
end $$;
create table annual_other partition of annual default;

-- The first year has legacy mirrors only. Different recording delays make
-- knowledge-time filters observable. Supply both other arms of the OTC UNION.
create temp table tape as
select security_id, 'source-' || s as source_id, 123.12345678901234::numeric + s as value, d as observed,
       d + case when s%2=0 then interval '25 hours' else interval '1 hour' end as received,
       d >= cfg.oldest + interval '1 year' as exact
from settings cfg cross join securities cross join generate_series(1,cfg.sources) s
cross join generate_series(cfg.oldest,'2025-12-31 23:00Z',make_interval(hours => :'hours'::int)) d;
insert into security_pricing_hierarchy(security_id,as_of,updated_by,recorded_at)
select security_id, '2025-10-01', 'fixture', '2025-12-31 15:00Z' from securities;
insert into security_pricing_hierarchy_history(security_id,account_id,entries,as_of,updated_by,recorded_at)
select security_id, 'portfolio', '[]', '2025-09-01', 'fixture', '2025-12-31 12:00Z' from securities;

-- @statements
create temp table costs(layout text, mode text, workload text, sample int, run_order int, rows_returned int,
                       planning_ms numeric, execution_ms numeric, blocks bigint, wal_bytes bigint);
create function pg_temp.measure(layout text, mode text, workload text, sample int, run_order int, q text)
returns void language plpgsql as $$
declare
    plan jsonb;
    root jsonb;
    n int;
begin
    execute 'explain (analyze, buffers, wal, format json, timing off) ' || q into plan;
    root := plan->0->'Plan';
    n := (root->>'Actual Rows')::int;
    if (workload in ('append','retry','month') and n <> 1)
        or (workload = 'conflict' and n <> 0)
        or (workload in ('latest','historical') and n <> (select sources from settings))
        or (workload = 'late' and n < 2 * (select basket from settings)) then
        raise exception 'Unexpected row count % for %.%', n, layout, workload;
    end if;
    if layout = 'annual' and workload = 'month' and (
        plan::text not like '%annual_2025%' or exists (
            select from jsonb_path_query(plan, 'strict $.** ? (exists(@."Relation Name"))') node
            where node->>'Relation Name' <> 'annual_2025' and (node->>'Actual Loops')::int > 0
        )
    ) then raise exception 'Expected only 2025 for the date slice'; end if;
    if sample > 0 then
        insert into costs values (layout,mode,workload,sample,run_order,n,
            (plan->0->>'Planning Time')::numeric,(plan->0->>'Execution Time')::numeric,
            (root->>'Shared Hit Blocks')::bigint + (root->>'Shared Read Blocks')::bigint,
            (root->>'WAL Bytes')::bigint);
    end if;
end $$;

do $$
declare
    cfg settings%rowtype;
    t text;
    mode text;
    order_no int;
    sid uuid;
    ids uuid[];
    at_time timestamptz;
    v numeric;
    q text;
begin
    select * into strict cfg from settings;
    for pos in 0..1 loop
        t := case when (pos = 0) = cfg.annual_first then 'annual' else 'security_raw_prices' end;
        perform pg_temp.measure(t,'load','seed',1,pos+1,format($seed$
            insert into %I(security_id,source_id,price,price_exact,price_as_of,price_unit,
                           recorded_by,recorded_at,quotation_evidence,quote_currency)
            select security_id,source_id,value,case when exact then value end,observed,'CurrencyPerUnit',
                   'fixture',received,case when exact then '{"status":"firm"}'::jsonb end,
                   case when exact then 'USD' end
            from tape order by observed,security_id,source_id
        $seed$,t));
        execute format('analyze %I', t);
    end loop;
    analyze security_pricing_hierarchy;
    analyze security_pricing_hierarchy_history;
    foreach mode in array array['force_custom_plan','force_generic_plan'] loop
        perform set_config('plan_cache_mode',mode,true);
        -- Warm up both layouts, then alternate first position on each pair.
        for i in 0..cfg.samples loop
            sid := md5((case when i%3=0 then 1 else (i*cfg.securities/(cfg.samples+1))+1 end)::text)::uuid;
            select array_agg(md5((1+(i+j)%cfg.securities)::text)::uuid order by j)
            into ids from generate_series(0,cfg.basket-1) j;
            at_time := '2025-12-31 23:15Z'::timestamptz + make_interval(secs => i)
                       + case when mode = 'force_custom_plan' then interval '0' else interval '10 min' end;
            for pos in 0..1 loop
                t := case when ((i+pos)%2 = 0) = cfg.annual_first then 'annual' else 'security_raw_prices' end;
                order_no := pos + 1;
                perform pg_temp.measure(t,mode,'latest',i,order_no,format('execute %I(%L,%L,%L)',
                    t||'_latest',sid,'2025-12-31 22:00Z','2026-01-01 00:00Z'));
                perform pg_temp.measure(t,mode,'historical',i,order_no,format('execute %I(%L,%L,%L)',
                    t||'_latest',sid,cfg.oldest+interval '7 months',cfg.oldest+interval '6 months'));
                perform pg_temp.measure(t,mode,'late',i,order_no,format('execute %I(%L,%L,%L)',
                    t||'_late',ids,'2025-12-31','2025-12-29'));
                perform pg_temp.measure(t,mode,'month',i,order_no,format('execute %I(%L,%L)',
                    t||'_month','2025-05-01','2025-06-01'));
                -- A retry must succeed. A different exact price with the same
                -- ten-place compatibility mirror must be rejected.
                foreach q in array array['append','retry','conflict'] loop
                    v := case when q = 'conflict' then 12.12345678901235 else 12.12345678901234 end;
                    perform pg_temp.measure(t,mode,q,i,order_no,format('execute %I(%L,%L,%L,%L,%L,%L,%L,%L)',
                        t||'_retain',sid,'source-1',v,at_time,'CurrencyPerUnit','fixture','{"status":"firm"}','USD'));
                end loop;
            end loop;
        end loop;
    end loop;
    if (select count(*) from annual) <> cfg.expected + 2*(cfg.samples+1)
       or exists (select from annual_other)
       or exists (select from annual where price_exact = 12.12345678901235)
       or (select count(*) from annual where price_exact = 12.12345678901234) <> 2*(cfg.samples+1)
       or exists (select from security_raw_prices a full join annual b using (security_id,source_id,price_as_of)
                  where row(a.*) is distinct from row(b.*))
    then raise exception 'Price, evidence, key or routing mismatch'; end if;
    if exists (select from costs where workload <> 'seed'
               group by costs.mode,workload,sample having count(*) <> 2 or min(rows_returned) <> max(rows_returned))
    then raise exception 'Query cardinality mismatch'; end if;
end $$;
-- Compare actual query results with an independent calculation from the input
-- tape. Do this after measuring so the extra scans cannot warm one layout first.
do $$
declare
    cfg settings%rowtype;
    sid uuid := md5('1')::uuid;
    ids uuid[];
    t text;
    bound timestamptz;
    known timestamptz;
    may bigint;
begin
    select * into strict cfg from settings;
    select array_agg(md5(i::text)::uuid order by i) into ids from generate_series(1,cfg.basket) i;
    foreach t in array array['security_raw_prices','annual'] loop
        execute format('execute %I(%L,%L)',t||'_month','2025-05-01','2025-06-01') into strict may;
        if may <> 31 * cfg.per_day * cfg.securities * cfg.sources then
            raise exception 'Unexpected May count for %', t;
        end if;
        for bound,known in values
            ('2025-12-31 22:00Z'::timestamptz,'2026-01-01'::timestamptz),
            (cfg.oldest+interval '7 months',cfg.oldest+interval '6 months')
        loop
            execute format('create temp table selected_price(src,v,at_time,unit,evidence,currency)
                            on commit drop as execute %I(%L,%L,%L)',t||'_latest',sid,bound,known);
            if exists (
                with winners as (
                    select source_id,max(observed) as observed from tape
                    where security_id=sid and observed <= bound and received <= known group by source_id
                ), expected as (
                    select source_id,case when exact then value else value::numeric(28,10) end,
                           observed,'CurrencyPerUnit'::text,case when exact then '{"status":"firm"}'::jsonb end,
                           case when exact then 'USD' end
                    from tape join winners using (source_id,observed) where security_id=sid
                )
                (table expected except all table selected_price)
                union all (table selected_price except all table expected)
            ) then raise exception 'Returned prices or knowledge timestamps differ for %', t; end if;
            drop table selected_price;
        end loop;
        execute format('create temp table changes(id,reason,effective,recorded) on commit drop
                        as execute %I(%L,%L,%L)',t||'_late',ids,'2025-12-31','2025-12-29');
        if not exists (select from changes where reason like 'price from %') or exists (
            with expected as (
                select security_id,'price from '||source_id,observed,received from tape
                where security_id=any(ids) and observed < '2025-12-31' and received > '2025-12-29'
                union all
                select id,'pricing hierarchy','2025-10-01'::timestamptz,'2025-12-31 15:00Z'::timestamptz from unnest(ids) id
                union all
                select id,'pricing hierarchy for account portfolio','2025-09-01','2025-12-31 12:00Z' from unnest(ids) id
            )
            (table expected except all table changes)
            union all (table changes except all table expected)
        ) then raise exception 'Unexpected late observations or hierarchy changes for %', t; end if;
        drop table changes;
    end loop;
end $$;
select json_build_object(
    'server',current_setting('server_version'),
    'heap_bytes',pg_total_relation_size('security_raw_prices'),
    'annual_bytes',(select sum(pg_total_relation_size(relid)) from pg_partition_tree('annual') where isleaf),
    'rows_after_writes',(select count(*) from annual),
    'measurements',(select json_agg(c order by mode,workload,sample,run_order) from costs c));
rollback;
