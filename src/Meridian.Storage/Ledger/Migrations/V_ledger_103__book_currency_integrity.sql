-- Migration: ledger / book_currency_integrity
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.

-- Book comparisons ignore case. Never rewrite historical spelling or immutable evidence.
-- NOT VALID skips the historical scan but enforces every subsequent insert/update.
set local lock_timeout = '3s';

alter table __SCHEMA__.ledger_books
    add constraint ck_ledger_books_base_currency
    check (base_currency collate "C" ~ '^[A-Za-z]{3}$') not valid;
alter table __SCHEMA__.ledger_book_identity_revisions
    add constraint ck_book_revision_base_currency
    check (base_currency collate "C" ~ '^[A-Za-z]{3}$') not valid;

-- The original regex checks return UNKNOWN for missing codes. Preserve fully
-- unspecified legacy legs while requiring a complete tuple for any FX detail.
alter table __SCHEMA__.journal_legs
    add constraint ck_journal_legs_currency_completeness
    check (num_nonnulls(transaction_currency, functional_currency, transaction_debit,
                       transaction_credit, fx_rate_to_functional) in (0, 5)) not valid;
