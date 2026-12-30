-- Version 1 entries retain NULL. Decimal amounts in JSONB are not coerced to the posted amount scale.
alter table __SCHEMA__.accrual_entry_projection
    add column if not exists period_totals jsonb;

alter table __SCHEMA__.loan_terms_version
    add column if not exists projection_version integer,
    add column if not exists accrual_formula_version integer;
