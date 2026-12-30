-- Run database/operations/posting_identity_preflight.sql first. Use a
-- maintenance window. SHARE blocks writes for both scans but permits reads.
-- Lock before checking to close the gap between the preflight and the build.
set local lock_timeout = '2s';
lock table __SCHEMA__.journal_entries in share mode;

do $$
begin
    if exists (
        select 1
        from __SCHEMA__.journal_entries
        where nullif(btrim(metadata ->> 'idempotencyKey'), '') is not null
        group by aggregate_id, lower(btrim(metadata ->> 'idempotencyKey'))
        having count(*) > 1
    ) then
        -- Do not report raw keys, alter retained metadata or pick a winner.
        raise exception 'Conflicting aggregate posting identities require governed review'
            using errcode = '23505';
    end if;
end
$$;

-- Same key as the replay lookup. Keep the historical index during rollout.
create unique index ux_journal_entries_normalized_identity
    on __SCHEMA__.journal_entries (aggregate_id, lower(btrim(metadata ->> 'idempotencyKey')))
    where nullif(btrim(metadata ->> 'idempotencyKey'), '') is not null;
