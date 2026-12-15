-- Migration: ledger / ledger_book_event_recognition_declarations
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
--
-- Which source event types a ledger book recognizes, and therefore must post, is a property of the
-- book's basis and accounting policy, not of each event. A book declares the set once per policy
-- version. The declaration is immutable: a different set is declared under a revised policy
-- version, so coverage and close checks for past periods keep evaluating against the declaration
-- that applied then. No declaration is inferred for existing books; a book without one has an
-- unknown requirement and is never treated as missing an event.
create table if not exists __SCHEMA__.ledger_book_event_recognition_declarations (
    ledger_book_id uuid not null references __SCHEMA__.ledger_books(ledger_book_id),
    accounting_policy_id text not null,
    accounting_policy_version text not null,
    source_event_types jsonb not null,
    declared_by text not null,
    reason text not null,
    recorded_at_utc timestamptz not null,
    tenant_id text null,
    primary key (ledger_book_id, accounting_policy_id, accounting_policy_version),
    constraint ck_ledger_book_event_recognition_types_array check (jsonb_typeof(source_event_types) = 'array'),
    constraint ck_ledger_book_event_recognition_declared_by check (length(trim(declared_by)) > 0),
    constraint ck_ledger_book_event_recognition_reason check (length(trim(reason)) > 0)
);

create or replace function __SCHEMA__.protect_ledger_book_event_recognition_declarations()
returns trigger language plpgsql as $function$
begin
    raise exception 'Ledger book event-recognition declarations are immutable; declare under a revised policy version instead';
end
$function$;

create or replace trigger ledger_book_event_recognition_declarations_immutable
    before update or delete on __SCHEMA__.ledger_book_event_recognition_declarations
    for each row execute function __SCHEMA__.protect_ledger_book_event_recognition_declarations();

create or replace trigger ledger_book_event_recognition_declarations_no_truncate
    before truncate on __SCHEMA__.ledger_book_event_recognition_declarations
    for each statement execute function __SCHEMA__.protect_ledger_book_event_recognition_declarations();

create index if not exists ix_ledger_book_event_recognition_declarations_tenant
    on __SCHEMA__.ledger_book_event_recognition_declarations (lower(tenant_id), ledger_book_id);
