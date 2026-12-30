-- Migration: security-master / contract_series_lookup
-- Append-only: never rename or renumber applied migrations.
-- The runner owns the transaction. Contract replacement cascades by
-- contract_symbol alone. The series primary key begins with chain id.
-- SHARE blocks writes through commit. Schedule this after rehearsing the
-- build on a disposable restore. A lock timeout rolls the transaction back.
set local lock_timeout = '3s';

create index ix_option_series_projection_contract_symbol
    on __SCHEMA__.option_series_projection (contract_symbol);
