-- Migration: ledger / journal_balance_once
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- V_ledger_030 adds up the whole journal again for every leg, so the cost grows with the square of the
-- number of legs (finding DL-38). V_ledger_031 later added a check that runs once per journal: it
-- requires two or more legs and equal totals, then writes the journal's seal. That check is queued
-- before the legs' checks and refuses the transaction itself, so when this transaction has written the
-- seal, the totals are already proven and no leg can have been added since.
-- Every other case still adds up the journal: a check forced early, a seal from an earlier
-- transaction, or no seal at all. The trigger stays in place.
-- Lock impact: none on the tables; only the function is replaced. No row is read or changed.
-- Recovery: restore the function body from V_ledger_030.
create or replace function __SCHEMA__.enforce_journal_entry_balance()
returns trigger
language plpgsql
as $function$
declare
    total_debit numeric;
    total_credit numeric;
begin
    if exists (
        select 1
        from __SCHEMA__.journal_entry_integrity_seals s
        where s.journal_entry_id = new.journal_entry_id
          and s.xmin = pg_current_xact_id()::xid
    ) then
        return null;
    end if;

    select coalesce(sum(debit), 0), coalesce(sum(credit), 0)
    into total_debit, total_credit
    from __SCHEMA__.journal_legs
    where journal_entry_id = new.journal_entry_id;

    if total_debit <> total_credit then
        raise exception
            'journal entry % does not balance: debits % <> credits %',
            new.journal_entry_id, total_debit, total_credit
            using errcode = '23514';
    end if;

    return null;
end
$function$;
