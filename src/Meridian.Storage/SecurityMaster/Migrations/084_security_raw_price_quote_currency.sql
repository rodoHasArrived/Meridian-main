-- Migration 084: the currency a retained source price is quoted in.
--
-- Additive and nullable. Earlier observations keep null, which means the source did not say; no
-- currency is inferred or backfilled. GBX (pence sterling) is a quote currency in its own right.

alter table __SCHEMA__.security_raw_prices
    add column if not exists quote_currency text
        constraint ck_security_raw_prices_quote_currency check (quote_currency ~ '^[A-Z]{3}$');
comment on column __SCHEMA__.security_raw_prices.quote_currency is
    'Currency the source states for this price, for example GBP or GBX (pence). Null means unstated.';
