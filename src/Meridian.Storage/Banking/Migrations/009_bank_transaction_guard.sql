-- Migration: banking / bank_transaction_guard
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- Bank transactions are the evidence behind payments and fund receipts. Any writer with rights to the
-- table could change or delete one (finding DL-31). The only change left is voiding a transaction,
-- which cannot be undone.
-- Lock impact: brief, blocks writers of the named tables while the triggers are added; no row is read.
-- Recovery: drop the triggers and the function.
create or replace function __SCHEMA__.refuse_bank_transaction_rewrite() returns trigger language plpgsql as $$
begin
    if tg_op = 'UPDATE'
       and new.is_voided and not old.is_voided
       and to_jsonb(new) - 'is_voided' = to_jsonb(old) - 'is_voided' then
        return new;
    end if;
    raise exception 'Bank transactions are append-only; void the transaction and record a new one';
end;
$$;

create or replace trigger tr_bank_transactions_immutable before update or delete
on __SCHEMA__.bank_transactions for each row
execute function __SCHEMA__.refuse_bank_transaction_rewrite();
create or replace trigger tr_bank_transactions_no_truncate before truncate
on __SCHEMA__.bank_transactions for each statement
execute function __SCHEMA__.refuse_bank_transaction_rewrite();
