-- A cursor window can be replayed after the feed projection was committed. The receipt
-- identifies the accepted window and retains retractions, including absent transactions.
alter table __SCHEMA__.bank_statement_batch
    add column if not exists feed_delivery jsonb;
