-- Migration: security-master / option_series_contract_index
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.

-- Replacing a contract cascades by symbol alone. The series primary key
-- starts with chain id and cannot bound that lookup on PostgreSQL 16.
-- Schedule the transactional build off peak. SHARE blocks writes until
-- commit. Retry a lock timeout later; revert with a forward DROP INDEX.
set local lock_timeout = '3s';
create index ix_option_series_projection_contract_symbol
    on __SCHEMA__.option_series_projection (contract_symbol);
