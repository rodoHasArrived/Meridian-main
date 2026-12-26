-- Refuse a payment whose stored amount is zero or negative. The service already requires a positive
-- amount; before it also refused amounts finer than the currency allows, 0.00004 was rounded to
-- 0.0000 by the column and could be approved.
-- Existing rows are not checked or changed (NOT VALID), so an old zero amount cannot stop an upgrade.
-- Such a payment can still be rejected or cancelled, but no longer approved.
-- Lock impact: a brief exclusive lock to add the constraint; the table is not scanned.
-- Recovery: drop the constraint.
-- Schema placeholder replaced at runtime: __SCHEMA__

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_pending_payments_amount_positive'
          AND conrelid = '__SCHEMA__.pending_payments'::regclass
    ) THEN
        ALTER TABLE __SCHEMA__.pending_payments
            ADD CONSTRAINT ck_pending_payments_amount_positive
                CHECK (amount > 0 OR status IN (2, 3)) NOT VALID;
    END IF;
END $$;
