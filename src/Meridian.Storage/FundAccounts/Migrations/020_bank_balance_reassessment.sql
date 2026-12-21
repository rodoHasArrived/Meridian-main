-- Original sync controls and receipts stay immutable. A current pointer advances with each reassessment.
create table if not exists __SCHEMA__.financial_balance_assessment (
    assessment_id uuid primary key,
    scope_key text not null references __SCHEMA__.financial_sync_checkpoint,
    account_id uuid not null references __SCHEMA__.account_definition,
    currency text not null,
    window_key text not null,
    previous_assessment_id uuid references __SCHEMA__.financial_balance_assessment,
    feed_receipt_id uuid not null references __SCHEMA__.financial_sync_receipt,
    checkpoint_version bigint not null check (checkpoint_version > 0),
    evidence_digest text not null,
    evidence jsonb not null,
    assessment jsonb not null,
    actor text not null,
    recorded_at timestamptz not null
);
comment on table __SCHEMA__.financial_balance_assessment is
    'Immutable bank comparisons with opening and closing statement revisions, posted movement lineage and prior assessment.';
create index if not exists ix_balance_assessment_history
    on __SCHEMA__.financial_balance_assessment (scope_key, account_id, currency, window_key, recorded_at desc);
create index if not exists ix_balance_assessment_account
    on __SCHEMA__.financial_balance_assessment (account_id);
create index if not exists ix_balance_assessment_receipt
    on __SCHEMA__.financial_balance_assessment (feed_receipt_id);
create unique index if not exists ix_balance_assessment_previous
    on __SCHEMA__.financial_balance_assessment (previous_assessment_id);

create table if not exists __SCHEMA__.financial_balance_refresh (
    scope_key text not null references __SCHEMA__.financial_sync_checkpoint,
    account_id uuid not null references __SCHEMA__.account_definition,
    currency text not null,
    checkpoint_version bigint not null check (checkpoint_version > 0),
    statement_version text not null,
    assessment_ids uuid[] not null check (cardinality(assessment_ids)>0),
    refreshed_at timestamptz not null default clock_timestamp(),
    primary key (scope_key, account_id, currency)
);
comment on table __SCHEMA__.financial_balance_refresh is
    'One current assessment set per financial account and currency, invalidated by feed or statement changes.';
create index if not exists ix_balance_refresh_account on __SCHEMA__.financial_balance_refresh (account_id);
