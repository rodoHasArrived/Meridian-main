-- Accounts have independent compare-and-swap heads. A head contains the batch history
-- and disposition of every delivery for its account. Large content is addressed by
-- digest and published before the head references it.
CREATE TABLE IF NOT EXISTS __SCHEMA__.financial_import_heads (
    account_key text PRIMARY KEY,
    revision bigint NOT NULL CHECK (revision > 0),
    digest text NOT NULL,
    payload bytea NOT NULL
);

CREATE TABLE IF NOT EXISTS __SCHEMA__.financial_import_evidence (
    account_key text NOT NULL,
    digest text NOT NULL,
    payload bytea NOT NULL,
    PRIMARY KEY (account_key, digest)
);
