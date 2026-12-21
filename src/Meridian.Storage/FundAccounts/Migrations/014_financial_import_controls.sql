-- Validation is append-only. Retain the exact plan that was reviewed at each run version.
create table if not exists __SCHEMA__.financial_sync_evaluation (
    run_id uuid not null references __SCHEMA__.financial_sync_run,
    version bigint not null,
    attempt integer not null,
    plan jsonb not null,
    evaluated_at timestamptz not null default clock_timestamp(),
    primary key(run_id,version),
    foreign key(run_id,attempt) references __SCHEMA__.financial_sync_attempt
);
create table if not exists __SCHEMA__.financial_import_exception (
    issue_id uuid primary key,
    run_id uuid not null,
    version bigint not null,
    evidence jsonb not null,
    foreign key(run_id,version) references __SCHEMA__.financial_sync_evaluation
);
create index if not exists ix_financial_import_exception_run on __SCHEMA__.financial_import_exception(run_id,version);
create table if not exists __SCHEMA__.financial_import_exception_decision (
    issue_id uuid primary key references __SCHEMA__.financial_import_exception,
    decision jsonb not null,
    decided_at timestamptz not null default clock_timestamp()
);
create table if not exists __SCHEMA__.financial_sync_control_total (
    run_id uuid not null,
    version bigint not null,
    account_id uuid not null references __SCHEMA__.account_definition,
    currency text not null,
    evidence jsonb not null,
    primary key(run_id,version,account_id,currency),
    foreign key(run_id,version) references __SCHEMA__.financial_sync_evaluation
);
