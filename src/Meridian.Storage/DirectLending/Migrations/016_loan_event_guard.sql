-- Migration: direct-lending / loan_event_guard
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- loan_event is the source of truth for loans: balances are rebuilt from it. Any writer with rights to
-- the table could still change or delete an event (finding DL-31). Lending journals are not guarded
-- here, because they change while they are drafts.
-- Lock impact: brief, blocks writers of the named tables while the triggers are added; no row is read.
-- Recovery: drop the triggers and the function.
create or replace function __SCHEMA__.refuse_loan_event_rewrite() returns trigger language plpgsql as $$
begin
    raise exception 'Loan events are append-only; record a correcting event';
end;
$$;

create or replace trigger tr_loan_event_immutable before update or delete
on __SCHEMA__.loan_event for each row
execute function __SCHEMA__.refuse_loan_event_rewrite();
create or replace trigger tr_loan_event_no_truncate before truncate
on __SCHEMA__.loan_event for each statement
execute function __SCHEMA__.refuse_loan_event_rewrite();
