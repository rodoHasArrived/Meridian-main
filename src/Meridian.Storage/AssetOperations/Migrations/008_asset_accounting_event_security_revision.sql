-- Migration 008: Find accounting event projections by the Security Master version they used.
-- Projections already store the security and its version; nothing indexed them, so "what used this
-- revision?" would scan the whole append-only table. The book leads the version's rows because every
-- read is limited to the caller's own ledger books.
create index if not exists ix_asset_accounting_event_security_revision
    on __SCHEMA__.asset_accounting_event_projections
        (security_id, expected_security_version, ledger_book_id, event_id, event_version, spine_version desc);
