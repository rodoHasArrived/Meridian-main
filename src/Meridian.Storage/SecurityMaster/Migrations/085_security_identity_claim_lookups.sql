-- Identifier kinds are emitted by the typed writer. Legacy primary and alias kinds are text,
-- and case variants must resolve identically without falling back to a projection scan.
-- Lock impact: ordinary index builds read each table and block writes until commit.
-- Recovery: drop the two lookup indexes. Neither enforces an identity or changes stored data.
create index if not exists ix_security_aliases_active_claims
    on __SCHEMA__.security_aliases (normalized_alias_value, lower(alias_kind), normalized_provider)
    where is_enabled = true;
create index if not exists ix_securities_legacy_primary_claims
    on __SCHEMA__.securities (normalized_primary_identifier_value, lower(primary_identifier_kind));
