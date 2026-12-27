create table if not exists __SCHEMA__.position_projection_lineages (
    projection_run_id uuid primary key,
    position_id uuid not null references __SCHEMA__.book_position_projections (position_id),
    projection_as_of_date date not null,
    payload jsonb not null
);

do $$
declare conflicting_run_id uuid;
begin
    if exists (
        select 1
        from (
            select projection_run_id, payload from __SCHEMA__.book_position_projections
            union all
            select projection_run_id, payload from __SCHEMA__.position_economic_state_projections
            union all
            select projection_run_id, jsonb_build_object('projectionLineage', payload)
            from __SCHEMA__.position_projection_lineages
        ) rows
        where jsonb_typeof(payload -> 'projectionLineage') = 'object'
          and (projection_run_id is null or
               projection_run_id::text is distinct from payload #>> '{projectionLineage,projectionRunId}')
    ) then
        raise exception 'Migration 007 cannot continue: retained projection lineage has inconsistent run identity.'
            using errcode = '23514';
    end if;

    select projection_run_id into conflicting_run_id
    from (
        select position_id, projection_run_id, payload -> 'projectionLineage' as lineage
        from __SCHEMA__.book_position_projections
        where projection_run_id is not null and jsonb_typeof(payload -> 'projectionLineage') = 'object'
        union all
        select position_id, projection_run_id, payload -> 'projectionLineage' as lineage
        from __SCHEMA__.position_economic_state_projections
        where projection_run_id is not null and jsonb_typeof(payload -> 'projectionLineage') = 'object'
        union all
        select position_id, projection_run_id, payload as lineage
        from __SCHEMA__.position_projection_lineages
    ) retained
    group by projection_run_id
    having count(distinct lineage) > 1 or count(distinct position_id) > 1
    limit 1;
    if conflicting_run_id is not null then
        raise exception 'Migration 007 cannot continue: projection run % has conflicting retained lineage.', conflicting_run_id
            using errcode = '23514';
    end if;
end $$;

insert into __SCHEMA__.position_projection_lineages (projection_run_id, position_id, projection_as_of_date, payload)
select distinct on (projection_run_id) projection_run_id, position_id,
       (lineage ->> 'projectionAsOfDate')::date, lineage
from (
    select position_id, projection_run_id, payload -> 'projectionLineage' as lineage
    from __SCHEMA__.book_position_projections
    where projection_run_id is not null and jsonb_typeof(payload -> 'projectionLineage') = 'object'
    union all
    select position_id, projection_run_id, payload -> 'projectionLineage' as lineage
    from __SCHEMA__.position_economic_state_projections
    where projection_run_id is not null and jsonb_typeof(payload -> 'projectionLineage') = 'object'
) retained
order by projection_run_id
on conflict (projection_run_id) do nothing;

create index if not exists ix_position_projection_lineages_position_date
    on __SCHEMA__.position_projection_lineages (position_id, projection_as_of_date);

create or replace function __SCHEMA__.reject_position_projection_lineage_mutation()
returns trigger language plpgsql as $$
begin
    raise exception 'Position projection lineage is append-only; % is not permitted.', tg_op
        using errcode = '55000';
end $$;

drop trigger if exists trg_position_projection_lineages_no_update_delete on __SCHEMA__.position_projection_lineages;
create trigger trg_position_projection_lineages_no_update_delete
before update or delete on __SCHEMA__.position_projection_lineages
for each row execute function __SCHEMA__.reject_position_projection_lineage_mutation();

drop trigger if exists trg_position_projection_lineages_no_truncate on __SCHEMA__.position_projection_lineages;
create trigger trg_position_projection_lineages_no_truncate
before truncate on __SCHEMA__.position_projection_lineages
for each statement execute function __SCHEMA__.reject_position_projection_lineage_mutation();
