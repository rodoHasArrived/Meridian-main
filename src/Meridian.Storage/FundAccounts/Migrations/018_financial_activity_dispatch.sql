-- Consumer state is separate from the immutable published receipt. A later consumer gets its own fence.
create table if not exists __SCHEMA__.financial_activity_delivery (
    receipt_id uuid not null,
    account_id uuid not null,
    currency text not null,
    consumer text not null,
    attempts integer not null check (attempts > 0 or (attempts=0 and status='Retry')),
    retries jsonb not null default '[]'::jsonb check (jsonb_typeof(retries)='array'),
    claim_id uuid not null,
    status text not null check (status in ('Leased','Retry','Exhausted','Delivered')),
    available_at timestamptz not null,
    failure_code text,
    completed_at timestamptz,
    primary key(receipt_id,account_id,currency,consumer),
    foreign key(receipt_id,account_id,currency) references __SCHEMA__.financial_sync_outbox,
    check ((status='Delivered') = (completed_at is not null))
);
comment on table __SCHEMA__.financial_activity_delivery is
    'Fenced worker claims, bounded retries and final reconciliation delivery results for published bank events.';
create index if not exists ix_activity_delivery_due
    on __SCHEMA__.financial_activity_delivery (consumer, available_at) where status in ('Leased','Retry');

-- Keep a separate impact for every receipt, including older receipts that arrive out of order.
create table if not exists __SCHEMA__.financial_activity_impact (
    tenant_id text not null,
    company_id text not null,
    scope_key text not null,
    account_id uuid not null references __SCHEMA__.account_definition,
    currency text not null,
    source_kind text not null,
    receipt_id uuid not null,
    source_version bigint not null check (source_version > 0),
    affected_date date not null,
    evidence jsonb not null,
    review_status text not null default 'Required' check (review_status in ('Required','Reviewed')),
    created_at timestamptz not null default clock_timestamp(),
    primary key(source_kind,receipt_id,account_id,currency,affected_date)
);
comment on table __SCHEMA__.financial_activity_impact is
    'Account and booking dates requiring reconciliation review, with retained source revisions and delivery identity.';
create index if not exists ix_activity_impact_account
    on __SCHEMA__.financial_activity_impact (account_id, currency, affected_date);
create index if not exists ix_activity_impact_open
    on __SCHEMA__.financial_activity_impact (tenant_id,company_id,scope_key,created_at) where review_status='Required';
