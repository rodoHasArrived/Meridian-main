-- Remove five indexes built by migration 005_direct_lending_operations that migration
-- 005_direct_lending_workflows built again under another name. Each
-- dropped index has the same columns, order, uniqueness and filter as the one named beside it, so
-- the same rules are enforced and the same reads are served; every write now maintains one copy.
--
-- Lock impact: each drop briefly blocks reads and writes of its table; no table is scanned.
-- Recovery: recreate the index with the definition in migration 005_direct_lending_operations.

drop index if exists __SCHEMA__.ix_loan_event_event_position;      -- keeps ux_loan_event_position
drop index if exists __SCHEMA__.ix_cash_transaction_loan;          -- keeps ix_cash_txn_loan_settle
drop index if exists __SCHEMA__.ux_cash_transaction_external_ref;  -- keeps ux_cash_txn_external_ref
drop index if exists __SCHEMA__.ix_journal_entry_loan;             -- keeps ix_journal_entry_loan_date
drop index if exists __SCHEMA__.ix_outbox_message_pending;         -- keeps ix_outbox_unprocessed
