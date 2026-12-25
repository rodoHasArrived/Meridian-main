-- Migration: ledger / ledger_audit_checks
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- Results of full ledger audit checks. The check that started last decides whether posting is
-- blocked, so a result is never changed or removed: a later passing check supersedes a failed one.
create table if not exists __SCHEMA__.ledger_audit_checks (
    check_id bigint generated always as identity primary key,
    trigger_kind text not null check (trigger_kind in ('Scheduled', 'NewJournals', 'OnDemand', 'PeriodChange')),
    requested_by text null check (requested_by is null or length(btrim(requested_by)) > 0),
    started_at_utc timestamptz not null,
    completed_at_utc timestamptz not null default now(),
    succeeded boolean not null,
    chained_events bigint not null check (chained_events >= 0),
    failure_kind text null,
    failed_sequence bigint null check (failed_sequence > 0),
    detail text null,
    check (succeeded = (detail is null)),
    check (not succeeded or (failure_kind is null and failed_sequence is null))
);

create index if not exists ix_ledger_audit_checks_latest
    on __SCHEMA__.ledger_audit_checks (started_at_utc desc, check_id desc);

comment on table __SCHEMA__.ledger_audit_checks is
    'Append-only results of full ledger audit checks; the check that started last decides whether posting is blocked.';

create or replace function __SCHEMA__.refuse_ledger_audit_check_rewrite() returns trigger language plpgsql as $$
begin
    raise exception 'Ledger audit check results are append-only; run another check';
end;
$$;

create or replace trigger tr_ledger_audit_checks_immutable before update or delete
on __SCHEMA__.ledger_audit_checks for each row
execute function __SCHEMA__.refuse_ledger_audit_check_rewrite();
create or replace trigger tr_ledger_audit_checks_no_truncate before truncate
on __SCHEMA__.ledger_audit_checks for each statement
execute function __SCHEMA__.refuse_ledger_audit_check_rewrite();
