create table if not exists __SCHEMA__.financial_sync_receipt (
    receipt_id uuid primary key,
    run_id uuid not null unique,
    scope_key text not null references __SCHEMA__.financial_sync_checkpoint,
    checkpoint_version bigint not null,
    published_at timestamptz not null default clock_timestamp(),
    evidence jsonb not null,
    unique(scope_key,checkpoint_version),
    foreign key(scope_key,run_id) references __SCHEMA__.financial_sync_run(scope_key,run_id)
);
create table if not exists __SCHEMA__.financial_sync_outbox (
    receipt_id uuid not null references __SCHEMA__.financial_sync_receipt,
    account_id uuid not null references __SCHEMA__.account_definition,
    currency text not null,
    event jsonb not null,
    created_at timestamptz not null default clock_timestamp(),
    delivered_at timestamptz,
    primary key(receipt_id,account_id,currency)
);
create index if not exists ix_financial_sync_outbox_due on __SCHEMA__.financial_sync_outbox(created_at) where delivered_at is null;
