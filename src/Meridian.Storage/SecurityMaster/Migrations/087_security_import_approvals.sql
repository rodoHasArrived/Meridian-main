-- Lock impact: short metadata lock to add a nullable column, followed by an index build
-- over revisions. Schedule outside the approval window for a large revision history.
-- Recovery: keep the evidence and index. Pause review and publication of imported drafts
-- before rolling back to a host that cannot enforce subject-scoped import approvals.
create table if not exists __SCHEMA__.security_master_import_batches (
    batch_id uuid primary key,
    tenant_id text not null,
    company_id text null,
    created_at timestamptz not null default now(),
    manifest jsonb not null
);

alter table __SCHEMA__.security_master_revisions
    add column if not exists import_member jsonb null;

create unique index if not exists ux_security_master_import_row
    on __SCHEMA__.security_master_revisions
        ((import_member ->> 'BatchId'), ((import_member ->> 'SourceRowNumber')::integer))
    where import_member is not null;
