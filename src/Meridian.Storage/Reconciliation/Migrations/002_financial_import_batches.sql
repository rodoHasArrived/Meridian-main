-- Accounts have independent compare-and-swap heads. A head contains the batch history
-- and disposition of every delivery for its account. Large content is addressed by
-- digest and published before the head references it.
CREATE TABLE IF NOT EXISTS __SCHEMA__.financial_import_heads (
    account_key text PRIMARY KEY,
    revision bigint NOT NULL CHECK (revision > 0),
    digest text NOT NULL,
    payload bytea NOT NULL,
    CHECK (digest = encode(sha256(payload), 'hex'))
);

CREATE TABLE IF NOT EXISTS __SCHEMA__.financial_import_evidence (
    account_key text NOT NULL,
    digest text NOT NULL,
    payload bytea NOT NULL,
    CHECK (digest = encode(sha256(payload), 'hex')),
    PRIMARY KEY (account_key, digest)
);

COMMENT ON TABLE __SCHEMA__.financial_import_heads IS
    'Current version and verified journal of account import batches, decisions and publication receipts.';
COMMENT ON TABLE __SCHEMA__.financial_import_evidence IS
    'Immutable source, parsed records and selection evidence addressed by account and content digest.';

CREATE OR REPLACE FUNCTION __SCHEMA__.reject_financial_import_evidence_change()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'Financial import evidence is immutable.' USING ERRCODE = '55000';
END;
$$;

CREATE OR REPLACE TRIGGER financial_import_evidence_immutable
    BEFORE UPDATE OR DELETE OR TRUNCATE ON __SCHEMA__.financial_import_evidence
    FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__.reject_financial_import_evidence_change();
