-- Migration: ledger / ledger_book_policy_effective_dates
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
--
-- A governed policy revision of a ledger book is forward-only: it names the accounting date from
-- which the new policy version applies, who made it and why. Postings dated before that date stay
-- attributable to the prior version. Existing revision rows keep null values: their effective date,
-- actor and reason were never retained and are not inferred. Rows remain immutable (V_ledger_091
-- trigger); adding nullable columns rewrites no existing row.
alter table __SCHEMA__.ledger_book_identity_revisions
    add column if not exists effective_from date null,
    add column if not exists revised_by text null,
    add column if not exists revision_reason text null;

do $constraint$
begin
    if not exists (
        select 1
        from pg_constraint
        where conname = 'ck_ledger_book_identity_revisions_governed_policy'
          and conrelid = '__SCHEMA__.ledger_book_identity_revisions'::regclass) then
        -- A governed revision states all three facts together; none of them is partial.
        alter table __SCHEMA__.ledger_book_identity_revisions
            add constraint ck_ledger_book_identity_revisions_governed_policy
            check (
                (effective_from is null and revised_by is null and revision_reason is null)
                or (effective_from is not null
                    and change_kind = 'PolicyRevised'
                    and length(trim(revised_by)) > 0
                    and length(trim(revision_reason)) > 0));
    end if;
end
$constraint$;

create index if not exists ix_ledger_book_identity_revisions_effective
    on __SCHEMA__.ledger_book_identity_revisions (ledger_book_id, effective_from)
    where effective_from is not null;
