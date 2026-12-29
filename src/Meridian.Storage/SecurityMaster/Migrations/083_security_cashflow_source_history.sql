-- Migration 083: who recorded a cash-flow source, and what it replaced.
--
-- security_cashflow_source_assignments keeps one current row per security, and client_confirmed_by is
-- the confirmer the request NAMES. recorded_by is the signed-in person or workload that stored it. The
-- history table is append-only and receives one row for every accepted assignment, so a replaced
-- confirmation stays readable. Existing assignments are copied as the first history row with a null
-- recorded_by: who stored them was never recorded, and is not inferred.

alter table __SCHEMA__.security_cashflow_source_assignments
    add column if not exists recorded_by text null;

create table if not exists __SCHEMA__.security_cashflow_source_history (
    history_id          bigint generated always as identity primary key,
    security_id         uuid not null,
    source_kind         text not null,
    last_updated_utc    timestamptz null,
    is_client_override  boolean not null,
    client_confirmed_by text null,
    client_confirmed_at timestamptz null,
    recorded_by         text null,
    recorded_at         timestamptz not null default now()
);

comment on table __SCHEMA__.security_cashflow_source_history is
    'Append-only cash-flow source assignments: the claimed client confirmer beside the authenticated recorder. A null recorded_by predates migration 083.';

create index if not exists ix_security_cashflow_source_history_security
    on __SCHEMA__.security_cashflow_source_history (security_id, history_id);

insert into __SCHEMA__.security_cashflow_source_history
    (security_id, source_kind, last_updated_utc, is_client_override, client_confirmed_by, client_confirmed_at, recorded_by)
select security_id, source_kind, last_updated_utc, is_client_override, client_confirmed_by, client_confirmed_at, null
from __SCHEMA__.security_cashflow_source_assignments;

create or replace function __SCHEMA__.reject_cashflow_source_history_mutation() returns trigger
language plpgsql as $$
begin
    raise exception 'Security cash-flow source history is append-only' using errcode = '23514';
end;
$$;

create trigger security_cashflow_source_history_append_only
    before update or delete on __SCHEMA__.security_cashflow_source_history
    for each row execute function __SCHEMA__.reject_cashflow_source_history_mutation();

create trigger security_cashflow_source_history_no_truncate
    before truncate on __SCHEMA__.security_cashflow_source_history
    for each statement execute function __SCHEMA__.reject_cashflow_source_history_mutation();
