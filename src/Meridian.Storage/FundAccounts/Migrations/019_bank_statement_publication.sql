-- Retention precedes publication. A lost connection never requires rereading a remote file.
create table if not exists __SCHEMA__.bank_statement_import (
    run_id uuid primary key,
    scope_key text not null,
    tenant_id text not null,
    company_id text not null,
    account_id uuid not null references __SCHEMA__.account_definition,
    entity_id uuid,
    currency text not null,
    statement_date date not null,
    statement_revision integer not null check (statement_revision > 0),
    command_key text not null,
    source_digest text not null,
    source_bytes bytea not null,
    plan_digest text not null,
    normalized_plan text not null,
    profile_id text not null,
    profile_version integer not null check (profile_version > 0),
    channel text not null,
    counts jsonb not null,
    status text not null check (status in ('Staged','ReviewOnly','Retryable','Published','Conflict')),
    failure_code text,
    version bigint not null default 1 check (version > 0),
    created_by text not null,
    created_at timestamptz not null default clock_timestamp(),
    updated_at timestamptz not null default clock_timestamp(),
    unique (scope_key,command_key)
);
comment on table __SCHEMA__.bank_statement_import is
    'Scoped source bytes, immutable normalized rows and row dispositions, with recovery state for a bank statement delivery.';
create index if not exists ix_bank_statement_import_scope
    on __SCHEMA__.bank_statement_import (account_id,scope_key,updated_at desc);

create table if not exists __SCHEMA__.bank_statement_import_event (
    run_id uuid not null references __SCHEMA__.bank_statement_import,
    version bigint not null,
    actor text not null,
    outcome text not null,
    reason text,
    recorded_at timestamptz not null default clock_timestamp(),
    primary key (run_id,version)
);
comment on table __SCHEMA__.bank_statement_import_event is
    'Append-only evidence for each staging, recovery, failure, conflict and successful publication transition.';

create table if not exists __SCHEMA__.bank_statement_publication (
    receipt_id uuid primary key,
    run_id uuid not null unique references __SCHEMA__.bank_statement_import,
    batch_id uuid not null unique references __SCHEMA__.bank_statement_batch,
    account_id uuid not null references __SCHEMA__.account_definition,
    statement_date date not null,
    statement_revision integer not null check (statement_revision > 0),
    currency text not null,
    replaces_batch_id uuid references __SCHEMA__.bank_statement_batch,
    closing_balance numeric(24,6),
    published_at timestamptz not null default clock_timestamp(),
    unique(account_id,statement_date,statement_revision)
);
comment on table __SCHEMA__.bank_statement_publication is
    'Immutable link to one complete statement revision. The bank batch, its cash lines and reconciliation impacts commit together.';
create index if not exists ix_bank_statement_publication_replaces
    on __SCHEMA__.bank_statement_publication (replaces_batch_id);
