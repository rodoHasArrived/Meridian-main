-- The two 005 scripts used different primary key names for transaction lines and cash.
-- Simple updatable views expose one spelling without touching data, keys or foreign keys.
-- Require the actual UUID primary key and refuse ambiguous, unrecognized layouts.
do $servicer_layout$
declare
    transaction_key text;
    cash_key text;
begin
    select min(a.attname::text) into transaction_key
      from pg_catalog.pg_attribute a
     where a.attrelid = '__SCHEMA__.servicer_transaction_report_line'::regclass
       and a.attname in ('servicer_report_line_id', 'servicer_transaction_line_id')
       and a.attnum > 0 and not a.attisdropped
    having count(*) = 1 and bool_and(a.atttypid = 'uuid'::regtype and exists (
        select 1 from pg_catalog.pg_constraint c
         where c.conrelid = a.attrelid and c.contype = 'p' and c.conkey = array[a.attnum]));

    select min(a.attname::text) into cash_key
      from pg_catalog.pg_attribute a
     where a.attrelid = '__SCHEMA__.cash_transaction'::regclass
       and a.attname in ('cash_txn_id', 'cash_transaction_id')
       and a.attnum > 0 and not a.attisdropped
    having count(*) = 1 and bool_and(a.atttypid = 'uuid'::regtype and exists (
        select 1 from pg_catalog.pg_constraint c
         where c.conrelid = a.attrelid and c.contype = 'p' and c.conkey = array[a.attnum]));

    if transaction_key is null or cash_key is null then
        raise exception 'Ambiguous or invalid servicer transaction or cash primary key. Inspect the two 005 layouts.';
    end if;

    execute format('
        create or replace view __SCHEMA__.servicer_remittance_transaction_line with (security_invoker = true) as
        select %I as servicer_transaction_line_id, servicer_report_batch_id, loan_id, servicer_transaction_id,
               transaction_type, effective_date, transaction_date, settlement_date, gross_amount,
               principal_amount, interest_amount, fee_amount, penalty_amount, currency, external_ref,
               raw_payload, created_at
          from __SCHEMA__.servicer_transaction_report_line', transaction_key);

    execute format('
        create or replace view __SCHEMA__.servicer_remittance_cash with (security_invoker = true) as
        select %I as cash_transaction_id, loan_id, transaction_type, effective_date, transaction_date,
               settlement_date, amount, currency, counterparty, external_ref, source_event_id, recorded_at, voided_at
          from __SCHEMA__.cash_transaction', cash_key);
end
$servicer_layout$;

-- This row serializes statement state transitions AND the final financial claim check.
-- Preserve the exact JSON bytes of the versioned application document. Its scoped aliases,
-- revisions, decisions, attempt history and mapping generations move in one CAS.
create table if not exists __SCHEMA__.servicer_remittance_state (
    singleton boolean primary key check (singleton),
    version bigint not null check (version >= 0),
    state_json json,
    check ((version = 0 and state_json is null) or
           (version > 0 and state_json is not null and json_typeof(state_json) in ('object','array')))
);
insert into __SCHEMA__.servicer_remittance_state(singleton, version)
    values (true, 0) on conflict (singleton) do nothing;

-- The active claim is an index over the snapshot's open, unfenced attempts only.
-- Revoking a claim never removes its history from the snapshot or a committed receipt.
create table if not exists __SCHEMA__.servicer_remittance_claim (
    owner_id uuid primary key,
    attempt_id uuid unique not null,
    command_id uuid unique not null,
    loan_id uuid not null,
    fence jsonb not null check (jsonb_typeof(fence) = 'object')
);

-- One successful financial effect per logical receipt even across corrected loan targets.
-- The loan event is the link to its actual payload, allocations, journal and outbox.
create table if not exists __SCHEMA__.servicer_remittance_receipt (
    owner_id uuid primary key,
    attempt_id uuid unique not null,
    command_id uuid unique not null,
    loan_id uuid not null,
    event_id uuid unique not null references __SCHEMA__.loan_event(event_id),
    intent_hash text not null check (intent_hash ~ '^[0-9a-f]{64}$'),
    fence jsonb not null check (jsonb_typeof(fence) = 'object'),
    committed_at timestamptz not null default now()
);

create or replace function __SCHEMA__.keep_remittance_evidence() returns trigger
language plpgsql as $guard$
begin
    raise exception 'Remittance evidence is immutable. Preserve it through migration and correction.';
end
$guard$;

create or replace trigger keep_servicer_transaction_lines
    before update or delete on __SCHEMA__.servicer_transaction_report_line
    for each statement execute function __SCHEMA__.keep_remittance_evidence();

create or replace trigger keep_servicer_remittance_receipts
    before update or delete on __SCHEMA__.servicer_remittance_receipt
    for each statement execute function __SCHEMA__.keep_remittance_evidence();

create or replace trigger keep_servicer_remittance_state
    before delete on __SCHEMA__.servicer_remittance_state
    for each statement execute function __SCHEMA__.keep_remittance_evidence();

comment on table __SCHEMA__.servicer_remittance_state is
    'Versioned servicer history covering scoped aliases, accepted revisions, deliveries, reviews, mappings and attempts.';
comment on table __SCHEMA__.servicer_remittance_claim is
    'Currently authorized servicing attempts, replaced under the same version lock as remittance history.';
comment on table __SCHEMA__.servicer_remittance_receipt is
    'Immutable remittance owner to committed loan event linkage, unique across all facilities and aliases.';
