-- Migration: fund-accounts / account_state_codes
-- Append-only: never rename or renumber applied migrations.
-- Only columns stored via Enum.ToString and read with case-sensitive
-- Enum.Parse. Do not rewrite historical evidence or scan tables at startup.
set local lock_timeout = '2s';

do $codes$
declare
    rule record;
    relation regclass;
    constraint_name text;
    expected text;
    installed text;
begin
    for rule in
        select * from (values
            ('account_definition', 'account_type',
             '{Brokerage,Custody,Bank,Margin,PrimeBroker,LedgerControl,Other}'::text[]),
            ('account_definition', 'operational_status',
             '{Active,Suspended,Closed}'::text[]),
            ('account_sync_history', 'status',
             '{Pending,Succeeded,Degraded,Failed,Cancelled}'::text[]),
            ('account_sync_history', 'provider_link_status',
             '{NotLinked,Linked,Verified,Degraded,Revoked,Expired,Unauthorized,Unsupported,SyncPending,SyncFailed}'::text[]),
            ('account_sync_history', 'failure_kind',
             '{None,CredentialMissing,Unauthorized,ProviderUnavailable,RateLimited,Timeout,Cancelled,ValidationFailed,Unsupported,Duplicate,Unknown}'::text[]),
            ('account_margin_snapshot', 'margin_type',
             '{None,Cash,RegT,PortfolioMargin,House,Unsupported}'::text[]),
            ('account_margin_snapshot', 'margin_call_status',
             '{None,Potential,Active,Satisfied,Waived}'::text[])
        ) as codes(table_name, column_name, allowed)
    loop
        relation := format('__SCHEMA__.%I', rule.table_name)::regclass;
        constraint_name := format('ck_%s_%s_code', rule.table_name, rule.column_name);
        expected := format('((%I COLLATE "C") = ANY (%L::text[]))', rule.column_name, rule.allowed);
        select pg_catalog.pg_get_expr(c.conbin, c.conrelid) into installed
        from pg_catalog.pg_constraint c
        where c.conrelid = relation and c.conname = constraint_name;

        if not found then
            execute format('alter table %s add constraint %I check %s not valid',
                           relation, constraint_name, expected);
        elsif installed is distinct from expected then
            raise exception 'Unexpected definition of %.%', relation, constraint_name;
        end if;
    end loop;
end
$codes$;
