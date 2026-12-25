-- Retain which way an approved payment moves money and which external bank account it uses, so a
-- bank transfer can be held to exactly what was approved.
-- Existing rows remain NULL: neither value was recorded and neither can be inferred, so transfer
-- creation refuses them until a new payment stating both is approved.
-- Schema placeholder replaced at runtime: __SCHEMA__

ALTER TABLE __SCHEMA__.pending_payments
    ADD COLUMN IF NOT EXISTS direction TEXT,
    ADD COLUMN IF NOT EXISTS external_bank_account_id TEXT;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_pending_payments_transfer_terms'
          AND conrelid = '__SCHEMA__.pending_payments'::regclass
    ) THEN
        ALTER TABLE __SCHEMA__.pending_payments
            ADD CONSTRAINT ck_pending_payments_transfer_terms
                CHECK (
                    (direction IS NULL AND external_bank_account_id IS NULL)
                    OR
                    (direction IS NOT NULL AND direction IN ('Debit', 'Credit')
                        AND external_bank_account_id IS NOT NULL
                        AND btrim(external_bank_account_id) <> '')
                ) NOT VALID;
    END IF;
END $$;
