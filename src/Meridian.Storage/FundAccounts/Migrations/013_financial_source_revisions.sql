-- Source identity never depends on an amount, bank date or mutable mapping version.
create table if not exists __SCHEMA__.financial_source_transaction (
    source_key text primary key,
    scope_key text not null references __SCHEMA__.financial_sync_checkpoint,
    external_account_id text not null,
    transaction_id text not null,
    account_id uuid not null references __SCHEMA__.account_definition,
    line_id uuid not null unique,
    unique(scope_key,external_account_id,transaction_id),
    unique(scope_key,source_key)
);
create table if not exists __SCHEMA__.financial_transaction_revision (
    scope_key text not null,
    source_key text not null,
    revision integer not null check (revision > 0),
    run_id uuid,
    evidence jsonb not null,
    recorded_at timestamptz not null default clock_timestamp(),
    primary key(source_key,revision),
    foreign key(scope_key,source_key) references __SCHEMA__.financial_source_transaction(scope_key,source_key),
    foreign key(scope_key,run_id) references __SCHEMA__.financial_sync_run(scope_key,run_id)
);
create index if not exists ix_financial_revision_run on __SCHEMA__.financial_transaction_revision(scope_key,run_id);
create table if not exists __SCHEMA__.financial_transaction_current (
    source_key text primary key,
    revision integer not null,
    foreign key(source_key,revision) references __SCHEMA__.financial_transaction_revision
);
