-- Compare only candidate selection and ordered hydration. No accounting
-- service, network transfer or client materialization is timed here.
begin;
set local search_path = fixture, pg_catalog;
set local timezone = 'UTC';
create table accounting_periods(period_id uuid primary key, ledger_book_id uuid, tenant_id text);
insert into accounting_periods
select md5('period-' || n)::uuid, md5('book-' || (n % 4))::uuid,
       case when n % 4 < 2 then 'one' else 'two' end
from generate_series(0,23) n;

insert into journal_entries(journal_entry_id, aggregate_id, period_id, occurred_at, description, metadata)
select md5('j-' || n)::uuid, md5('book-' || (n % 4))::uuid, md5('period-' || (n % 24))::uuid,
       '2026-05-01Z'::timestamptz + (n % 30) * interval '1 day', 'fixture', '{}'::jsonb
from generate_series(1,24000) n;

insert into journal_legs(entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at,
                         account_name, account_type, financial_account_id, debit, credit, description, dimensions)
select md5('leg-'||j.global_sequence||'-'||k)::uuid, j.journal_entry_id, k, j.aggregate_id, j.period_id, j.occurred_at,
       case when k in (1,3) then 'Cash' else 'Clearing' end, 'Asset',
       'account-' || ((j.global_sequence + k) % 7),
       case when k in (1,3) then 1.0000000001 else 0 end,
       case when k in (2,4) then 1.0000000001 else 0 end, 'fixture',
       jsonb_build_object('desk', case when k < 3 then 'A' else 'B' end)
from journal_entries j cross join generate_series(1,4) k;
analyze accounting_periods;
analyze journal_entries;
analyze journal_legs;
create temp table timings(scenario text, variant text, journals bigint, ms numeric, hits bigint, reads bigint, spills bigint);

do $$
declare
    ordered constant text := $q$
        select je.global_sequence, je.journal_entry_id, je.metadata, jl.line_no, jl.entry_id,
               jl.financial_account_id, jl.debit, jl.credit, jl.dimensions
        from journal_entries je join journal_legs jl on jl.journal_entry_id=je.journal_entry_id
        where je.journal_entry_id in (%s)
        order by je.occurred_at, je.global_sequence, jl.line_no$q$;
    derived constant text := $q$
        select je.global_sequence, je.journal_entry_id, je.metadata, jl.line_no, jl.entry_id,
               jl.financial_account_id, jl.debit, jl.credit, jl.dimensions
        from (%s) je join journal_legs jl on jl.journal_entry_id=je.journal_entry_id
        order by je.occurred_at, je.global_sequence, jl.line_no$q$;
    scope constant text := $q$ join accounting_periods p_filter on p_filter.period_id=je_filter.period_id
        where p_filter.ledger_book_id=md5('book-1')::uuid and lower(trim(p_filter.tenant_id))='one'$q$;
    old_query text;
    new_query text;
    header text;
    leg text;
    scenario record;
    shape text;
    result jsonb;
    expected jsonb;
    actual jsonb;
    probe text;
begin
    for scenario in select * from (values
        ('book', '', ''),
        ('period', $q$ and je_filter.period_id=md5('period-1')::uuid$q$, ''),
        ('exact', $q$ and je_filter.journal_entry_id=md5('j-1')::uuid$q$, ''),
        ('repeated account', '', $q$ and jl_filter.account_name='Cash'$q$),
        ('same line', '', $q$ and jl_filter.account_name='Cash'
            and jl_filter.financial_account_id=any(array['account-2'])
            and jl_filter.dimensions @> '{"desk":"A"}'::jsonb$q$)
    ) fixtures(name, header_clause, leg_clause) loop
        header := scope || scenario.header_clause;
        leg := scenario.leg_clause;
        old_query := format(ordered,'select distinct je_filter.journal_entry_id from journal_entries je_filter
            join journal_legs jl_filter on jl_filter.journal_entry_id=je_filter.journal_entry_id' || header || leg);
        new_query := format(derived,'select je_filter.* from journal_entries je_filter' || header ||
            case when leg='' then '' else ' and exists (select 1 from journal_legs jl_filter
                where jl_filter.journal_entry_id=je_filter.journal_entry_id' || leg || ')' end);

        -- Compare the full ordered tuples, not just sums. Also check four
        -- hydrated lines per header and a zero debit-credit residual.
        probe := 'select jsonb_build_array(jsonb_agg(to_jsonb(rows)), count(distinct journal_entry_id),
                 count(*), sum(debit-credit)) from (%s) rows';
        execute format(probe, old_query) into expected;
        execute format(probe, new_query) into actual;
        if expected is distinct from actual or (actual->>1)::int=0 or
           (actual->>2)::bigint <> (actual->>1)::bigint*4 or (actual->>3)::numeric<>0 then
            raise exception 'journal parity failure in %', scenario.name;
        end if;

        -- A warm-up per variant, then ten paired runs with alternating order.
        for trial in 0..10 loop
            foreach shape in array case when trial%2=0 then array['before','after'] else array['after','before'] end loop
                execute 'explain (analyze, buffers, timing off, format json) ' ||
                    case when shape='before' then old_query else new_query end into result;
                if trial>0 then
                    insert into timings values(scenario.name, shape, (actual->>1)::bigint,
                        (result->0->>'Execution Time')::numeric,
                        (result->0->'Plan'->>'Shared Hit Blocks')::bigint,
                        (result->0->'Plan'->>'Shared Read Blocks')::bigint,
                        (result->0->'Plan'->>'Temp Written Blocks')::bigint);
                end if;
            end loop;
        end loop;
    end loop;
end $$;

select scenario, variant, journals, round(percentile_cont(0.5) within group(order by ms)::numeric,3) as median_ms,
       min(hits+reads) as min_shared_blocks, max(spills) as max_temp_blocks_written
from timings group by scenario,variant,journals order by scenario,variant desc;
rollback;
