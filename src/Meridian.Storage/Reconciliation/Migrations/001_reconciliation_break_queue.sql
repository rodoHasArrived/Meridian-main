-- Migration: reconciliation-casework / reconciliation_break_queue
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
--
-- Payload columns use json (not jsonb) so retained, hash-bound evidence keeps its exact text.
-- Per-break persistence for the reconciliation break queue
-- (PostgresReconciliationBreakQueueStateStore). Payloads are the same JSON documents the file
-- store retains in reconciliation-break-queue.json; the scalar columns exist for addressing,
-- tenancy filtering, and optimistic concurrency.

CREATE SCHEMA IF NOT EXISTS __SCHEMA__;

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_queue_state (
    state_id smallint PRIMARY KEY CHECK (state_id = 1),
    revision bigint NOT NULL CHECK (revision >= 0),
    audit_sequence bigint NOT NULL CHECK (audit_sequence >= 0),
    close_scope_revision bigint NOT NULL CHECK (close_scope_revision >= 0),
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_queue_state IS
    'Single commit-head row: every queue commit locks it, so commits apply one at a time and audit sequences stay contiguous.';
INSERT INTO __SCHEMA__.reconciliation_break_queue_state (state_id, revision, audit_sequence, close_scope_revision)
VALUES (1, 0, 0, 0)
ON CONFLICT (state_id) DO NOTHING;

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_items (
    break_key text PRIMARY KEY,
    break_id text NOT NULL,
    tenant_id text NULL,
    company_id text NULL,
    tenant_key text NULL,
    company_key text NULL,
    status text NOT NULL,
    row_version bigint NOT NULL CHECK (row_version > 0),
    payload json NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_items IS
    'One row per reconciliation case. break_key is the case-insensitive break id, unique across tenants; row_version is the optimistic-concurrency token. Null tenant and company mark a legacy unscoped case that no scoped query returns.';
CREATE INDEX IF NOT EXISTS ix_reconciliation_break_items_scope
    ON __SCHEMA__.reconciliation_break_items (tenant_key, company_key, status);

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_audit (
    audit_sequence bigint PRIMARY KEY CHECK (audit_sequence > 0),
    event_key text NOT NULL UNIQUE,
    event_id text NOT NULL,
    break_id text NOT NULL,
    tenant_id text NULL,
    company_id text NULL,
    event_type text NOT NULL,
    occurred_at timestamptz NOT NULL,
    payload json NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_audit IS
    'Append-only, hash-bound reconciliation audit evidence in one contiguous sequence. Updates and deletes are rejected.';
CREATE INDEX IF NOT EXISTS ix_reconciliation_break_audit_break
    ON __SCHEMA__.reconciliation_break_audit (break_id);
CREATE INDEX IF NOT EXISTS ix_reconciliation_break_audit_scope
    ON __SCHEMA__.reconciliation_break_audit (tenant_id, company_id);

CREATE OR REPLACE FUNCTION __SCHEMA__.reject_reconciliation_break_audit_change()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'reconciliation break audit evidence is append-only'
        USING ERRCODE = 'restrict_violation';
END;
$$;
CREATE OR REPLACE TRIGGER reconciliation_break_audit_append_only
    BEFORE UPDATE OR DELETE ON __SCHEMA__.reconciliation_break_audit
    FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.reject_reconciliation_break_audit_change();

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_command_receipts (
    command_key text PRIMARY KEY,
    command_id text NOT NULL,
    break_id text NOT NULL,
    tenant_id text NULL,
    company_id text NULL,
    payload json NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_command_receipts IS
    'Terminal casework command receipts used for exact idempotent replay; keyed by case-insensitive command id.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_bulk_results (
    bulk_action_key text PRIMARY KEY,
    bulk_action_id text NOT NULL,
    payload json NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_bulk_results IS
    'Retained bulk casework results, including reviewed previews (dry runs).';

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_bulk_receipts (
    bulk_action_key text PRIMARY KEY,
    bulk_action_id text NOT NULL,
    tenant_id text NULL,
    company_id text NULL,
    payload json NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_bulk_receipts IS
    'Verified bulk casework receipts with their access scope and reviewed-preview binding.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_bulk_idempotency (
    idempotency_key_norm text PRIMARY KEY,
    idempotency_key text NOT NULL,
    bulk_action_id text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_bulk_idempotency IS
    'Binds each case-insensitive bulk idempotency key to the bulk action it admitted.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.reconciliation_break_close_scope_locks (
    scope_key text PRIMARY KEY,
    row_version bigint NOT NULL CHECK (row_version > 0),
    payload json NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE __SCHEMA__.reconciliation_break_close_scope_locks IS
    'Close-scope checkpoints (closing, hard-closed, reopened) that freeze casework for an accounting period.';
