begin;
set local timezone = 'UTC';
create schema prices;
set local search_path = prices, pg_catalog;
create table securities (security_id uuid primary key);
-- @migrations

insert into securities select md5(i::text)::uuid from generate_series(1,40) i;
-- A fixed four-year tape with repeatable nullable legacy observations and exact prices.
create temp table tape as
select security_id, s::text source_id, d price_as_of, 123.12345678901234::numeric v
from securities cross join generate_series(1,3) s
cross join generate_series('2022-01-01'::timestamptz,'2025-12-31','1 day') d;

create table ranged (like security_raw_prices including all) partition by range (price_as_of);
alter table ranged add foreign key (security_id) references securities;
do $$
begin
    for y in 2022..2025 loop
        execute format('create table ranged_%s partition of ranged for values from (%L) to (%L)',
                       y, make_date(y,1,1), make_date(y+1,1,1));
    end loop;
end $$;
create table ranged_other partition of ranged default;
create table indexed (like security_raw_prices including all);
alter table indexed add foreign key (security_id) references securities;
create index price_by_source on indexed(security_id,source_id,price_as_of desc);

create temp table timings(layout text, workload text, sample int, ms float, plan jsonb);
do $$
declare
    t text;
    q text;
    p jsonb;
    workload text;
begin
    foreach t in array array['security_raw_prices','indexed','ranged'] loop
        execute format($insert$
            explain (analyze, buffers, format json, timing off)
            insert into %I(security_id,source_id,price,price_as_of,recorded_by,recorded_at,price_exact,price_unit)
            select security_id,source_id,v,price_as_of,'fixture',price_as_of + interval '1 hour',
                   case when price_as_of >= '2024-01-01' then v end, 'CurrencyPerUnit'
            from tape order by price_as_of,security_id,source_id
        $insert$,t) into p;
        insert into timings values(t,'load',1,(p->0->>'Execution Time')::float,p);
        execute format('analyze %I',t);
    end loop;
    for i in 0..10 loop
        foreach t in array array['security_raw_prices','indexed','ranged'] loop
            foreach workload in array array['latest','month'] loop
                q := case when workload = 'latest' then $q$
                    select distinct on (source_id) source_id,coalesce(price_exact,price),price_as_of,
                           price_unit,quotation_evidence,quote_currency
                    from %I where security_id=md5('1')::uuid and price_as_of <= '2025-12-31'
                    and recorded_at <= '2026-01-01' order by source_id, price_as_of desc
                $q$ else $q$
                    select count(*) from %I where price_as_of >= '2024-05-01' and price_as_of < '2024-06-01'
                $q$ end;
                execute 'explain (analyze,buffers,format json,timing off) ' || format(q,t) into p;
                if i > 0 then
                    insert into timings values(t,workload,i,(p->0->>'Execution Time')::float,p);
                end if;
            end loop;
        end loop;
    end loop;
    if exists ((table security_raw_prices except all table ranged)
               union all (table ranged except all table security_raw_prices)) then
        raise exception 'partitioned tape differs';
    end if;
    if exists ((table security_raw_prices except all table indexed)
               union all (table indexed except all table security_raw_prices)) then
        raise exception 'indexed tape differs';
    end if;
    if (select count(*) from ranged_other) <> 0 or (select count(*) from ranged) <> 175320 then
        raise exception 'unexpected partition routing';
    end if;
    if exists (select 1 from timings where layout='ranged' and timings.workload='month'
               and (plan::text not like '%ranged_2024%' or plan::text ~ 'ranged_(2022|2023|2025|other)')) then
        raise exception 'date pruning failed';
    end if;
    -- Check UTC boundary routing, evidence outside the staged years and
    -- the same conflict key as PostgresSecurityMasterPricingStore.
    if (select count(*) from ranged_2024 where price_as_of = '2024-01-01') <> 120 then
        raise exception 'wrong year at UTC boundary';
    end if;
    insert into ranged(security_id,source_id,price,price_as_of,recorded_by)
        values(md5('1')::uuid,'1',2,'2026-01-01','late');
    insert into ranged(security_id,source_id,price,price_as_of,recorded_by)
        values(md5('1')::uuid,'1',3,'2026-01-01','duplicate')
        on conflict(security_id,source_id,price_as_of) do nothing;
    if (select count(*) from ranged_other) <> 1 or (select price from ranged_other) <> 2 then
        raise exception 'default partition or duplicate guard failed';
    end if;
end $$;
select layout,workload,percentile_cont(.5) within group (order by ms) as median_ms,
       min(plan->0->'Plan'->>'Node Type') root, min((plan->0->'Plan'->>'Shared Hit Blocks')::int) min_hits
from timings group by layout, workload order by workload,layout;
select layout, plan->0->'Plan'->'Plans'->0->>'Node Type' child,
       plan->0->'Plan'->'Plans'->0->>'Index Name' index_used
from timings where workload='latest' and sample=1;
rollback;
