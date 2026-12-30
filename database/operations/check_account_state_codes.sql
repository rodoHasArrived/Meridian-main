-- psql -X -v schema=fund_accounts -f database/operations/check_account_state_codes.sql
-- Before 025 or validation. A single read-only snapshot, counts only.
\set ON_ERROR_STOP on
select 'account_definition' as relation_name, codes.column_name, codes.invalid_rows
from (
  select
    count(*) filter (where account_type collate "C" <> all ('{Brokerage,Custody,Bank,Margin,PrimeBroker,LedgerControl,Other}'::text[])) as account_type,
    count(*) filter (where operational_status collate "C" <> all ('{Active,Suspended,Closed}'::text[])) as operational_status
  from :"schema".account_definition
) totals
cross join lateral (values
    ('account_type', totals.account_type),
    ('operational_status', totals.operational_status)
) codes(column_name, invalid_rows)
union all
select 'account_sync_history' as relation_name, codes.column_name, codes.invalid_rows
from (
  select
    count(*) filter (where status collate "C" <> all ('{Pending,Succeeded,Degraded,Failed,Cancelled}'::text[])) as status,
    count(*) filter (where provider_link_status collate "C" <> all ('{NotLinked,Linked,Verified,Degraded,Revoked,Expired,Unauthorized,Unsupported,SyncPending,SyncFailed}'::text[])) as provider_link_status,
    count(*) filter (where failure_kind collate "C" <> all ('{None,CredentialMissing,Unauthorized,ProviderUnavailable,RateLimited,Timeout,Cancelled,ValidationFailed,Unsupported,Duplicate,Unknown}'::text[])) as failure_kind
  from :"schema".account_sync_history
) totals
cross join lateral (values
    ('status', totals.status),
    ('provider_link_status', totals.provider_link_status),
    ('failure_kind', totals.failure_kind)
) codes(column_name, invalid_rows)
union all
select 'account_margin_snapshot' as relation_name, codes.column_name, codes.invalid_rows
from (
  select
    count(*) filter (where margin_type collate "C" <> all ('{None,Cash,RegT,PortfolioMargin,House,Unsupported}'::text[])) as margin_type,
    count(*) filter (where margin_call_status collate "C" <> all ('{None,Potential,Active,Satisfied,Waived}'::text[])) as margin_call_status
  from :"schema".account_margin_snapshot
) totals
cross join lateral (values
    ('margin_type', totals.margin_type),
    ('margin_call_status', totals.margin_call_status)
) codes(column_name, invalid_rows);
