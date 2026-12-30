-- Migration: ledger / ledger_book_operation_declarations
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
--
-- Whether one person may prepare and approve the work of a ledger book. A book without a row keeps
-- separate reviewers, so every existing book is unchanged. Each change is a new row; steps approved
-- by one person keep their label after the setting is turned off.
create table if not exists __SCHEMA__.ledger_book_operation_declarations (
    ledger_book_id uuid not null references __SCHEMA__.ledger_books(ledger_book_id),
    sequence_no integer not null,
    mode text not null,
    declared_by text not null,
    reason text not null,
    recorded_at_utc timestamptz not null,
    tenant_id text null,
    primary key (ledger_book_id, sequence_no),
    constraint ck_ledger_book_operation_sequence check (sequence_no > 0),
    constraint ck_ledger_book_operation_mode check (mode in ('SeparateReviewers', 'SinglePerson')),
    constraint ck_ledger_book_operation_declared_by check (length(trim(declared_by)) > 0),
    constraint ck_ledger_book_operation_reason check (length(trim(reason)) > 0)
);

create or replace function __SCHEMA__.protect_ledger_book_operation_declarations()
returns trigger language plpgsql as $function$
begin
    raise exception 'Ledger book operation changes are immutable; record a new change instead';
end
$function$;

create or replace trigger ledger_book_operation_declarations_immutable
    before update or delete on __SCHEMA__.ledger_book_operation_declarations
    for each row execute function __SCHEMA__.protect_ledger_book_operation_declarations();

create or replace trigger ledger_book_operation_declarations_no_truncate
    before truncate on __SCHEMA__.ledger_book_operation_declarations
    for each statement execute function __SCHEMA__.protect_ledger_book_operation_declarations();

create index if not exists ix_ledger_book_operation_declarations_tenant
    on __SCHEMA__.ledger_book_operation_declarations (lower(tenant_id), ledger_book_id);
