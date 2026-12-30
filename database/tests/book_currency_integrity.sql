-- Run bash database/tests/book_currency_integrity.sh from the repository root.
-- On deployment, preflight the same predicates against all three real tables.
-- Invalid historical rows remain readable but block later updates. Investigate
-- exceptions without editing evidence. Validate each constraint separately once
-- clean (SHARE UPDATE EXCLUSIVE). Adding or dropping the checks takes a brief
-- ACCESS EXCLUSIVE lock. Recover via a forward migration dropping only these
-- three checks, never by rewriting ledger rows or replaying postings.
\set ON_ERROR_STOP on
begin;
create schema currency_test;
set local search_path = currency_test, pg_catalog;
create table ledger_books (base_currency text not null);
create table ledger_book_identity_revisions (base_currency text not null);
create table journal_legs (entry_id int);
-- Substitute the migration runner's schema token before piping to psql.
insert into ledger_books values ('legacy'), ('USD');
insert into ledger_book_identity_revisions values ('legacy'), ('USD');
-- @currency-detail
insert into journal_legs values (1,null,null,1,0,1);
-- @currency-integrity
do $test$
begin
    if (select count(*) from ledger_books where base_currency = 'legacy') <> 1
       or (select count(*) from ledger_book_identity_revisions where base_currency = 'legacy') <> 1
       or (select count(*) from journal_legs where transaction_currency is null and transaction_debit = 1) <> 1 then
        raise exception 'legacy rows changed';
    end if;
    insert into ledger_books values ('usd'), ('EUR');
    insert into ledger_book_identity_revisions values ('usd'), ('EUR');
    insert into journal_legs values (2,null,null,null,null,null), (3,'EUR','USD',1,0,1.25);
    begin
        insert into ledger_books values ('US1');
        raise exception 'invalid book currency accepted';
    exception when check_violation then null;
    end;
    begin
        insert into ledger_book_identity_revisions values ('USDT');
        raise exception 'invalid revision currency accepted';
    exception when check_violation then null;
    end;
    for mask in 1..30 loop
        begin
            insert into journal_legs values (4, case when mask & 1 > 0 then 'USD' end,
                case when mask & 2 > 0 then 'USD' end, case when mask & 4 > 0 then 1 end,
                case when mask & 8 > 0 then 0 end, case when mask & 16 > 0 then 1 end);
            raise exception 'partial currency detail accepted for mask %', mask;
        exception when check_violation then null;
        end;
    end loop;
end;
$test$;
rollback;
