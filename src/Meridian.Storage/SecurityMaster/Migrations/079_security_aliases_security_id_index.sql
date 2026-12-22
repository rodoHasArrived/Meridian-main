-- Migration 079: index current alias rows by their security.
--
-- Every projection read loads a security's aliases by security_id, but the only indexes on this table
-- lead with alias_kind, and a foreign key does not create one. Each read therefore scanned every
-- alias in the master. Reads and results are unchanged; each alias row gains one index entry.

create index if not exists ix_security_aliases_security_id
    on __SCHEMA__.security_aliases (security_id);
