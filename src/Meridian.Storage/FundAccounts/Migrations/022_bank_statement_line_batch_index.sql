-- ux_bank_statement_source_sequence skips lines without a source order, so PostgreSQL cannot use it to
-- find every line of a statement and read the whole account, or the whole table, instead.
create index if not exists ix_bank_statement_line_batch
    on __SCHEMA__.bank_statement_line (batch_id);
