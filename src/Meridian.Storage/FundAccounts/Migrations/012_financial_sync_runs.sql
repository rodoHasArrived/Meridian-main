-- An item-level checkpoint spans every mapped account. Continuations are protected by the host's key ring.
create table if not exists __SCHEMA__.financial_sync_checkpoint (
    scope_key text primary key,
    tenant_id text not null,
    company_id text not null,
    scope jsonb not null,
    version bigint not null default 0 check (version >= 0),
    cursor bytea,
    last_run_id uuid,
    last_success_at timestamptz
);
create table if not exists __SCHEMA__.financial_sync_account_scope (
    scope_key text primary key references __SCHEMA__.financial_sync_checkpoint,
    accounts jsonb not null check (jsonb_typeof(accounts) = 'array')
);
create table if not exists __SCHEMA__.financial_sync_run (
    run_id uuid primary key,
    scope_key text not null references __SCHEMA__.financial_sync_checkpoint,
    command_id uuid not null,
    request jsonb not null,
    status text not null,
    started_at timestamptz not null default clock_timestamp(),
    updated_at timestamptz not null default clock_timestamp(),
    version bigint not null default 1,
    attempt integer not null default 0,
    page_count integer not null default 0,
    retrieval_complete boolean not null default false,
    receipt_id uuid,
    stream_response jsonb,
    failure_code text,
    counts jsonb not null default '{}',
    verification text not null default 'Unavailable',
    unique(scope_key, command_id),
    unique(scope_key, run_id),
    check ((status = 'Completed') = (receipt_id is not null))
);
create index if not exists ix_financial_sync_history on __SCHEMA__.financial_sync_run(scope_key, started_at desc, run_id desc);
create table if not exists __SCHEMA__.financial_sync_lease (
    scope_key text primary key references __SCHEMA__.financial_sync_checkpoint,
    run_id uuid not null,
    worker_id uuid not null,
    fence bigint not null,
    expires_at timestamptz not null,
    foreign key(scope_key, run_id) references __SCHEMA__.financial_sync_run(scope_key, run_id)
);
create table if not exists __SCHEMA__.financial_sync_attempt (
    run_id uuid not null references __SCHEMA__.financial_sync_run,
    attempt integer not null check (attempt > 0),
    checkpoint_version bigint not null,
    started_at timestamptz not null default clock_timestamp(),
    outcome text,
    requested_by text not null,
    refetch_reason text,
    primary key(run_id, attempt)
);
create table if not exists __SCHEMA__.financial_sync_page (
    run_id uuid not null,
    attempt integer not null,
    ordinal integer not null check (ordinal > 0),
    request_id text,
    received integer not null check (received >= 0),
    has_more boolean not null,
    digest text not null,
    next_cursor bytea not null,
    primary key(run_id, attempt, ordinal),
    foreign key(run_id, attempt) references __SCHEMA__.financial_sync_attempt
);
create table if not exists __SCHEMA__.financial_sync_staged_record (
    run_id uuid not null,
    attempt integer not null,
    page integer not null,
    ordinal integer not null check (ordinal > 0),
    evidence jsonb not null,
    primary key(run_id, attempt, page, ordinal),
    foreign key(run_id, attempt, page) references __SCHEMA__.financial_sync_page
);
