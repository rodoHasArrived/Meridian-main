-- Use a maintenance window. The paired check and partial index scan old rows.
-- The runner holds the table lock through commit, so fail fast on concurrent activity.
lock table __SCHEMA__.atomic_tax_lot_posting_batches in access exclusive mode nowait;

-- Retain the reference versions already verified and locked by acquisition/disposal posting.
-- A historical fingerprint is not a recoverable input. Leave existing batches unpinned.
alter table __SCHEMA__.atomic_tax_lot_posting_batches
    add column security_master_version bigint,
    add column book_position_version bigint,
    add constraint ck_atomic_lot_reference_versions check (
        (security_master_version is null and book_position_version is null)
        or (mutation_kind in ('Acquisition', 'Disposal')
            and security_master_version is not null and security_master_version > 0
            and book_position_version is not null and book_position_version > 0)
    );

create index ix_atomic_lot_security_revision
    on __SCHEMA__.atomic_tax_lot_posting_batches (security_id, security_master_version, ledger_book_id)
    where security_master_version is not null;
