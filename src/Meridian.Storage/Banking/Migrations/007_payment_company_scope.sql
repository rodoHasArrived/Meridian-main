-- Let a payment record its tenant and company without naming a ledger book, so each company can list
-- its own pending payments. A ledger book still needs both.
-- Existing rows without a tenant and company stay that way: no owner can be inferred safely from an
-- opaque entity id. They remain readable by entity id.
-- Schema placeholder replaced at runtime: __SCHEMA__

ALTER TABLE __SCHEMA__.pending_payments
    DROP CONSTRAINT IF EXISTS ck_pending_payments_book_binding;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_pending_payments_company_scope'
          AND conrelid = '__SCHEMA__.pending_payments'::regclass
    ) THEN
        ALTER TABLE __SCHEMA__.pending_payments
            ADD CONSTRAINT ck_pending_payments_company_scope
                CHECK (
                    (tenant_id IS NULL AND company_id IS NULL AND ledger_book_id IS NULL)
                    OR
                    (tenant_id IS NOT NULL AND btrim(tenant_id) <> ''
                        AND company_id IS NOT NULL AND btrim(company_id) <> '')
                ) NOT VALID;
    END IF;
END $$;

-- status 0 is Pending.
CREATE INDEX IF NOT EXISTS ix_pending_payments_company_pending
    ON __SCHEMA__.pending_payments (lower(btrim(tenant_id)), lower(btrim(company_id)), initiated_at)
    WHERE status = 0;
