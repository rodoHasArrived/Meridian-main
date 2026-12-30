set search_path = fixture, pg_catalog;
set timezone = 'Pacific/Honolulu';
set datestyle = 'ISO, DMY';
create temporary table sample as
select md5('j-' || n)::uuid as journal_entry_id, md5('b-' || n % 4)::uuid as aggregate_id,
       md5('p-' || n % 31)::uuid as period_id,
       '2024-01-01 00:20:00Z'::timestamptz + ((n % 900) * interval '1 day') as occurred_at,
       'fixture'::text as description,
       case when n % 1031 = 0 then '{"effectiveDate":"2026-02-29"}'::jsonb
            when n % 2017 = 0 then '{"effectiveDate":"n/a"}'::jsonb
            when n % 3 = 0 then jsonb_build_object('effectiveDate',to_char(date '2024-01-01' + (n % 900) - 20, 'YYYY-MM-DD'))
            else '{}'::jsonb end as metadata
from generate_series(1,50000) n;
create temporary table costs(scenario text, mode text, iteration int, ms float8, touched int, writes int);
create table writes_before (like journal_entries including all);
create function pg_temp.measure(variant text, workload text, statement text)
returns void language plpgsql as $$
declare
    detail json;
    i int;
begin
    for i in 1..5 loop
        execute 'explain (analyze, timing false, buffers, wal, format json) ' || statement into detail;
        if i > 1 then
            insert into costs values(workload,variant,i,(detail->0->>'Execution Time')::float8,
                (detail->0->'Plan'->>'Shared Hit Blocks')::int + (detail->0->'Plan'->>'Shared Read Blocks')::int,
                (detail->0->'Plan'->>'WAL Bytes')::int);
        end if;
    end loop;
end
$$;
insert into journal_entries (journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata) select * from sample;
analyze journal_entries;
create function pg_temp.compare(variant text)
returns void language plpgsql as $$
declare
    base text := $q$coalesce(nullif(btrim(metadata ->> 'effectiveDate'),''),to_char(occurred_at at time zone 'UTC','YYYY-MM-DD'))$q$;
    projected text := 'fixture.journal_accounting_date(metadata,occurred_at)';
    condition text;
    old text;
    candidate text;
    mismatch bool;
    t record;
begin
    for t in select * from (values
        ('day','2024-02-29','2024-02-29'),
        ('month','2025-02-01','2025-02-28'),
        ('wide','2023-12-01','2026-03-31')) as bounds(scenario,lo,hi)
    loop
        old := format('%s between %L and %L',base,t.lo,t.hi);
        condition := old;
        if variant='after' then
            condition := format('(%s and (%s between %L::date and %L::date or %s is null))',
                old,projected,t.lo,t.hi,projected);
            execute format('select exists(select 1 from journal_entries where (%s) is distinct from (%s))',old,condition) into mismatch;
            if mismatch then raise exception 'Population changed for %',t.scenario;end if;
        end if;
        candidate := 'select journal_entry_id,occurred_at from journal_entries where '||condition||
            ' order by occurred_at,global_sequence';
        perform pg_temp.measure(variant, t.scenario, candidate);
    end loop;

end
$$;
begin;
select pg_temp.compare('before');
create temporary table prior as
    select journal_entry_id, to_jsonb(j) as retained from journal_entries j;

-- Apply the new migration here.

do $$
declare
    value text;
begin
    if exists (
        select 1 from prior full join journal_entries j using (journal_entry_id)
        where prior.retained is distinct from to_jsonb(j)
    ) then
        raise exception 'Retained journal rows changed during the upgrade';
    end if;
    -- This date crosses midnight in the test session. The UTC day must win.
    foreach value in array array[null, '', '   '] loop
        if fixture.journal_accounting_date(jsonb_build_object('effectiveDate',value),
                '2024-03-01 00:20:00Z') is distinct from date '2024-03-01' then
            raise exception 'UTC fallback changed';
        end if;
    end loop;
    foreach value in array array['0001-01-01','2024-02-29','2000-02-29','9999-12-31'] loop
        if fixture.journal_accounting_date(jsonb_build_object('effectiveDate',' '||value||' '),
                '2024-03-01 00:20:00Z') is distinct from value::date then
            raise exception 'Canonical date changed';
        end if;
    end loop;
    foreach value in array array['0000-01-01','2024-00-01','2024-01-00','2024-11-31',
          '1900-02-29','2024-02-30','2024-1-1','2024-13-01','yesterday','broken','2024-01-01Z'] loop
        if fixture.journal_accounting_date(jsonb_build_object('effectiveDate',value),
                '2024-03-01 00:20:00Z') is not null then
            raise exception 'Noncanonical input must use the compatibility comparison';
        end if;
    end loop;
end
$$;
-- Same statement snapshot and same set of headers for the candidate.
analyze journal_entries;
select pg_temp.compare('after');
create table writes_after (like journal_entries including all);
select pg_temp.measure(variant,'append 1000',
    format('insert into %I (journal_entry_id,aggregate_id,period_id,occurred_at,description,metadata) '
            'select gen_random_uuid(),aggregate_id,period_id,occurred_at,description,metadata from sample limit 1000',
            'writes_'||variant))
from (values ('before'), ('after')) v(variant);
select scenario,mode,round(percentile_cont(0.5) within group(order by ms)::numeric,3) as median_ms,
       min(touched) as min_blocks, min(writes) as min_wal_bytes
from costs group by 1,2 order by 1,2 desc;
rollback;
do $$
begin
    if to_regclass('fixture.ix_journal_accounting_date') is not null
       or to_regprocedure('fixture.journal_accounting_date(jsonb,timestamptz)') is not null
       or (select count(*) from journal_entries) <> 50000 then
        raise exception 'Rollback left a partial upgrade or changed the population';
    end if;
end
$$;
