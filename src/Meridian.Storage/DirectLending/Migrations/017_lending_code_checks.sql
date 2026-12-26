-- Migration: direct-lending / lending_code_checks
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- These columns hold the names of C# enums. A misspelt value was accepted here and failed later, when
-- the loan was read (finding DL-33). Add a value here before adding it to the enum.
-- Lock impact: ACCESS EXCLUSIVE on seven lending tables while each is read once.
-- Rows that already hold another value do not stop the upgrade: the check then applies to new and
-- changed rows only, and a warning names the table.
-- Recovery: drop the ck_*_code constraints.
do $$
declare
    item record;
    currencies constant text := '''USD'',''EUR'',''GBP'',''JPY'',''Other''';
    loan_states constant text := '''Draft'',''Approved'',''Active'',''Suspended'',''Matured'',''Closed'',''Defaulted'',''NonPerforming'',''Workout''';
begin
    for item in select * from (values
        ('loan_contract', 'status', loan_states),
        ('loan_contract', 'base_currency', currencies),
        ('loan_terms_version', 'base_currency', currencies),
        ('loan_servicing_projection', 'status', loan_states),
        ('projected_cash_flow', 'currency', currencies),
        ('projection_run', 'status', '''Requested'',''Completed'',''Failed'',''Superseded'''),
        ('journal_entry', 'status', '''Draft'',''Posted'',''Failed'''),
        ('journal_line', 'currency', currencies)
    ) as t(table_name, column_name, allowed)
    loop
        execute format('alter table __SCHEMA__.%I add constraint %I check (%I in (%s)) not valid',
            item.table_name, 'ck_' || item.table_name || '_' || item.column_name || '_code', item.column_name, item.allowed);
        begin
            execute format('alter table __SCHEMA__.%I validate constraint %I',
                item.table_name, 'ck_' || item.table_name || '_' || item.column_name || '_code');
        exception when check_violation then
            raise warning 'Existing rows in % hold an unknown %; only new and changed rows are checked', item.table_name, item.column_name;
        end;
    end loop;
end $$;
