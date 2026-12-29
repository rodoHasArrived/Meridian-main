-- Retain who initiated each payment intent so approval can require a different operator
-- (maker-checker). Existing rows remain NULL: their initiator was never recorded and cannot be
-- inferred, so approval of a legacy intent cannot check separation and the browser says so.
-- Schema placeholder replaced at runtime: __SCHEMA__

ALTER TABLE __SCHEMA__.pending_payments
    ADD COLUMN IF NOT EXISTS initiated_by TEXT;
