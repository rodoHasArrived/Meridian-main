-- psql -X -d service=isolated_restore -v schema=ledger -f database/operations/check_journal_line_metadata.sql
-- Whole ledger, on an isolated copy. Compare the fields JournalEntry checks on
-- every line. Counts only. Run the audit chain, balances and replay separately.
\set ON_ERROR_STOP on
begin isolation level repeatable read read only;
set local search_path = pg_catalog, pg_temp;
-- As with pg_dump, refuse a policy-filtered scan. This does not bypass RLS.
set local row_security = off;
select set_config('lock_timeout', least(nullif(setting::integer, 0), 2000)::text || 'ms', true) as lock_wait
from pg_settings where name = 'lock_timeout'
\gset

-- Check the full name before PostgreSQL truncates any overlong SQL identifier.
select count(*) = 2 as eligible
from pg_class c join pg_namespace n on n.oid = c.relnamespace
where n.nspname::text collate "C" = :'schema'
  and n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
  and c.relkind in ('r', 'p') and c.relname in ('journal_entries', 'journal_legs')
\gset
\if :eligible
\else
    do $$ begin raise exception 'Expected journal tables in the specified application schema'; end $$;
\endif

-- String.IsNullOrWhiteSpace includes Unicode separators and control whitespace.
-- Compare descriptions ordinally, even on a case-insensitive database.
with headers as (
    select count(*) as headers,
           count(*) filter (where description is null or length(btrim(description,
               U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000'
           )) = 0) as blank_descriptions
    from :"schema".journal_entries
), pairs as (
    select count(l.entry_id) as legs,
           count(*) filter (where j.journal_entry_id is null) as orphan_legs,
           count(*) filter (where l.entry_id is null) as empty_headers,
           count(*) filter (where j.journal_entry_id is not null and l.entry_id is not null
                            and j.occurred_at is distinct from l.occurred_at) as different_instants,
           count(*) filter (where j.journal_entry_id is not null and l.entry_id is not null
                            and j.description collate "C" is distinct from l.description) as different_descriptions
    from :"schema".journal_entries j
    full join :"schema".journal_legs l on l.journal_entry_id = j.journal_entry_id
)
select headers.*, pairs.*,
       blank_descriptions = 0 and orphan_legs = 0 and empty_headers = 0
       and different_instants = 0 and different_descriptions = 0 as consistent
from headers cross join pairs
\gset

\echo headers :headers legs :legs blank_descriptions :blank_descriptions empty_headers :empty_headers orphan_legs :orphan_legs
\echo different_instants :different_instants different_descriptions :different_descriptions
\if :consistent
    commit;
\else
    do $$ begin raise exception 'Journal metadata check failed. Keep the restored database isolated.'; end $$;
\endif
