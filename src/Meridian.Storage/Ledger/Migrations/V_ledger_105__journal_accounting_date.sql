-- Migration: ledger / journal_accounting_date
-- Append-only: never rename or renumber applied migrations.

-- Build a derived, typed index without adding any field to the JSON snapshot
-- of a journal row. The runner owns this transaction. A transactional index
-- build allows reads but excludes writers until commit.
set local lock_timeout = '2s';

-- Only canonical civil dates use the index. Keep other legacy text on the
-- original comparison path. Inputs never depend on DateStyle, locale or the
-- caller's time zone. Do not declare the old to_char expression immutable.
create function __SCHEMA__.journal_accounting_date(metadata jsonb, occurred_at timestamptz)
returns date language plpgsql immutable parallel safe
set search_path = pg_catalog, pg_temp
as $$
declare
    raw text := nullif(btrim(metadata ->> 'effectiveDate'), '');
    y integer;
    m integer;
    d integer;
    value date;
begin
    if raw is null then
        value := (occurred_at at time zone 'UTC')::date;
        if value between date '0001-01-01' and date '9999-12-31' then
            return value;
        end if;
        return null;
    end if;
    if length(raw) <> 10 or raw collate "C" !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' then
        return null;
    end if;
    y := substr(raw, 1, 4)::integer;
    m := substr(raw, 6, 2)::integer;
    d := substr(raw, 9, 2)::integer;
    if y < 1 or m not between 1 and 12 or d not between 1 and 31 then
        return null;
    end if;
    value := make_date(y, m, 1) + (d - 1);
    if extract(month from value) <> m then
        return null;
    end if;
    return value;
end
$$;
comment on function __SCHEMA__.journal_accounting_date(jsonb,timestamptz) is
    'Canonical effective date, or UTC posting day when absent. Noncanonical data returns NULL for the retained text comparison.';

create index ix_journal_accounting_date
    on __SCHEMA__.journal_entries (__SCHEMA__.journal_accounting_date(metadata, occurred_at), period_id);
