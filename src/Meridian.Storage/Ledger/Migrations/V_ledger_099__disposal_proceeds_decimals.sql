-- Migration: ledger / disposal_proceeds_decimals
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- The decimals a disposal's proceeds were rounded to. Null means 2, which every earlier disposal used
-- and every currency with 2 decimals still uses, so nothing is backfilled and history replays as before.
alter table __SCHEMA__.atomic_tax_lot_posting_batches
    add column if not exists proceeds_decimals smallint null
        constraint ck_atomic_tax_lot_batch_proceeds_decimals check (
            proceeds_decimals is null or (proceeds_decimals between 0 and 4 and mutation_kind = 'Disposal'));

comment on column __SCHEMA__.atomic_tax_lot_posting_batches.proceeds_decimals is
    'Decimals the disposal proceeds were rounded to; null means 2.';
