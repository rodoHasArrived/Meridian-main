-- Keep the institution's own balance time apart from the time Meridian read it.
-- Existing rows stay NULL: the institution's time was discarded when they were recorded, so their
-- age is unknown and cannot be inferred from recorded_at.
alter table __SCHEMA__.account_balance_snapshot
    add column if not exists provider_balance_at timestamptz,
    add column if not exists fetched_at timestamptz;
comment on column __SCHEMA__.account_balance_snapshot.provider_balance_at is
    'When the institution says the balance was last updated; null means it did not say.';
comment on column __SCHEMA__.account_balance_snapshot.fetched_at is
    'When Meridian read the balance from the provider; null when it was not read from one.';
