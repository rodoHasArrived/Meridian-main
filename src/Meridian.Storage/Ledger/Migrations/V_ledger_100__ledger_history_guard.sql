-- Migration: ledger / ledger_history_guard
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- The event audit chain and the period close events were append-only by convention only. A changed row
-- was found by the next audit check, but nothing refused it (finding DL-31).
-- Lock impact: brief, blocks writers of the named tables while the triggers are added; no row is read.
-- Recovery: drop the triggers and the function.
create or replace function __SCHEMA__.refuse_ledger_history_rewrite() returns trigger language plpgsql as $$
begin
    raise exception 'Ledger history table % is append-only', tg_table_name;
end;
$$;

create or replace trigger tr_ledger_event_audit_events_immutable before update or delete
on __SCHEMA__.ledger_event_audit_events for each row
execute function __SCHEMA__.refuse_ledger_history_rewrite();
create or replace trigger tr_ledger_event_audit_events_no_truncate before truncate
on __SCHEMA__.ledger_event_audit_events for each statement
execute function __SCHEMA__.refuse_ledger_history_rewrite();

create or replace trigger tr_ledger_event_audit_genesis_immutable before update or delete
on __SCHEMA__.ledger_event_audit_genesis for each row
execute function __SCHEMA__.refuse_ledger_history_rewrite();
create or replace trigger tr_ledger_event_audit_genesis_no_truncate before truncate
on __SCHEMA__.ledger_event_audit_genesis for each statement
execute function __SCHEMA__.refuse_ledger_history_rewrite();

create or replace trigger tr_period_close_events_immutable before update or delete
on __SCHEMA__.period_close_events for each row
execute function __SCHEMA__.refuse_ledger_history_rewrite();
create or replace trigger tr_period_close_events_no_truncate before truncate
on __SCHEMA__.period_close_events for each statement
execute function __SCHEMA__.refuse_ledger_history_rewrite();
