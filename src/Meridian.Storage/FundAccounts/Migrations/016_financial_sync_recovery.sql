create table if not exists __SCHEMA__.financial_sync_migration_receipt (
    scope_key text primary key references __SCHEMA__.financial_sync_checkpoint,
    item_key text not null unique,
    evidence_digest text not null,
    decision text not null check(decision in ('Fresh','VerifiedHistory','Rebaseline')),
    baseline_count integer not null,
    actor text not null,
    created_at timestamptz not null default clock_timestamp()
);
-- Triggers are wake-ups. Their contents never become financial evidence, even when signed by the provider.
create table if not exists __SCHEMA__.financial_sync_trigger (
    scope_key text not null,
    command_id uuid not null,
    trigger_kind text not null,
    due_at timestamptz not null default clock_timestamp(),
    claims int not null default 0,
    finished_at timestamptz,
    primary key(scope_key,command_id)
);
create index if not exists ix_financial_sync_trigger_due on __SCHEMA__.financial_sync_trigger(scope_key,due_at) where finished_at is null;
create table if not exists __SCHEMA__.financial_sync_schedule (
    scope_key text primary key,
    next_due timestamptz not null
);
