-- Retain the caller's key for a payment request, so a request repeated after a timeout returns the
-- payment it already created instead of adding a second one for approval.
-- Existing rows remain NULL: they were created without a key and stay outside the unique index, so
-- no retained payment can be refused or merged. Callers that send no key behave as before.
-- external_ref is deliberately not unique: separate payments can share an invoice or reference.
-- Schema placeholder replaced at runtime: __SCHEMA__

ALTER TABLE __SCHEMA__.pending_payments
    ADD COLUMN IF NOT EXISTS request_key TEXT;

CREATE UNIQUE INDEX IF NOT EXISTS ux_pending_payments_request_key
    ON __SCHEMA__.pending_payments (entity_id, request_key)
    WHERE request_key IS NOT NULL;
