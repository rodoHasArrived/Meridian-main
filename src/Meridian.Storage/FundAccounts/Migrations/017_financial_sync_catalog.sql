-- Keep the bank feed and the independent statement evidence distinguishable in the database catalog.
comment on table __SCHEMA__.financial_sync_checkpoint is
    'Published provider continuation for one tenant, company, connection, environment, item and stream. Advances only with a receipt.';
comment on table __SCHEMA__.financial_sync_account_scope is
    'Retained account bindings required to authorize access to historical runs and publication evidence.';
comment on table __SCHEMA__.financial_sync_run is
    'One idempotent synchronization command. Completion records publication, independently of statement balance verification.';
comment on table __SCHEMA__.financial_sync_lease is
    'Expiring exclusive worker claim and fencing token for one synchronization scope.';
comment on table __SCHEMA__.financial_sync_attempt is
    'Retrieval attempts from a committed checkpoint, including abandoned pagination windows and refetch reasons.';
comment on table __SCHEMA__.financial_sync_page is
    'Ordered page counts, digests and protected candidate continuations within a single retrieval attempt.';
comment on table __SCHEMA__.financial_sync_staged_record is
    'Source operations retained by page and ordinal for validation, review and revalidation before publication.';
comment on table __SCHEMA__.financial_source_transaction is
    'Stable relation between a scoped external transaction and its internal account and bank feed line.';
comment on table __SCHEMA__.financial_transaction_revision is
    'Immutable source observations, corrections, pending replacements and removals. Baseline revisions may predate a governed run.';
comment on table __SCHEMA__.financial_transaction_current is
    'Latest retained revision for each source identity, including inactive or pending observations.';
comment on table __SCHEMA__.financial_sync_evaluation is
    'Versioned assessment of a complete attempt. Publication must match the evaluated plan.';
comment on table __SCHEMA__.financial_import_exception is
    'Individual source or balance concern linked to the assessment that first identified it.';
comment on table __SCHEMA__.financial_import_exception_decision is
    'Retained operator decision, actor and reason for an import exception. An acknowledgment does not change cash.';
comment on table __SCHEMA__.financial_sync_control_total is
    'Account and currency totals for an assessment with independent statement balances when comparable.';
comment on table __SCHEMA__.financial_sync_receipt is
    'Atomic publication evidence linking a completed run to the new checkpoint, bank deliveries and balance observations.';
comment on table __SCHEMA__.financial_sync_outbox is
    'Account and currency changes awaiting reconciliation review. These messages are not ledger postings.';
comment on table __SCHEMA__.financial_sync_migration_receipt is
    'Cutover decision and evidence digest for a fresh stream, verified legacy history or authorized rebaseline.';
comment on table __SCHEMA__.financial_sync_trigger is
    'Deduplicated schedule or verified webhook wake-ups with claim and retry state, independent of provider evidence.';
comment on table __SCHEMA__.financial_sync_schedule is
    'Next host-configured retrieval time for a synchronization scope.';

-- Cover foreign keys on the referencing side for account, run and revision lookups.
create index if not exists ix_financial_source_account
    on __SCHEMA__.financial_source_transaction(account_id);
create index if not exists ix_financial_control_account_currency
    on __SCHEMA__.financial_sync_control_total(account_id, currency);
create index if not exists ix_financial_evaluation_attempt
    on __SCHEMA__.financial_sync_evaluation(run_id, attempt);
create index if not exists ix_financial_lease_scope_run
    on __SCHEMA__.financial_sync_lease(scope_key, run_id);
create index if not exists ix_financial_outbox_account_currency
    on __SCHEMA__.financial_sync_outbox(account_id, currency);
create index if not exists ix_financial_receipt_scope_run
    on __SCHEMA__.financial_sync_receipt(scope_key, run_id);
create index if not exists ix_financial_current_revision
    on __SCHEMA__.financial_transaction_current(source_key, revision);
create index if not exists ix_financial_revision_source
    on __SCHEMA__.financial_transaction_revision(scope_key, source_key);
