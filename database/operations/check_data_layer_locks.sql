-- A point-in-time lock inventory, never a reservation. Run for each pending
-- migration or separate owner action before touching the application tables.
-- Example: psql -X -v database=meridian -v schema=ledger -v configured_schema=Ledger -v window=ledger-108 -f ...
\set ON_ERROR_STOP on
begin read only;
set local search_path = pg_catalog, pg_temp;
set local lock_timeout = '2s';
set local statement_timeout = '15s';

-- Match text exactly, including identifiers longer than PostgreSQL's name limit.
select d.oid as database_oid, n.oid as schema_oid
from pg_database d cross join pg_namespace n
where d.datname = current_database() and d.datname::text = :'database'
  and n.nspname::text = :'schema' and n.nspname !~ '^pg_' and n.nspname <> 'information_schema'
  -- The runner hashes the configured spelling. Only Reporting quotes it in DDL.
  and :'configured_schema' collate "C" ~ '^[A-Za-z_][A-Za-z0-9_]*$'
  and n.nspname::text = case when :'window' in ('reporting-017','reporting-activate')
                             then :'configured_schema' else lower(:'configured_schema' collate "C") end
  and not pg_is_in_recovery()
\gset

-- PostgresMigrationRunner holds the migration-scoped transaction lock, then
-- ensures its receipt table (ALTER TABLE ADD COLUMN IF NOT EXISTS). The owner
-- actions below are separate transactions without that runner.
with runners(scope, receipts) as (
    values ('ledger', 'ledger_journal_schema_migrations'),
           ('fund_accounts', 'fund_account_schema_migrations'),
           ('security_master', 'schema_migrations'),
           ('reporting', 'reporting_schema_migrations')
), windows(name, scope, required, relations) as (
    values
    ('ledger-103', 'ledger', 'AccessExclusiveLock', array['ledger_books','ledger_book_identity_revisions','journal_legs']),
    ('ledger-104', 'ledger', 'ShareLock', array['journal_entries']),
    ('ledger-105', 'ledger', 'ShareLock', array['journal_entries']),
    ('ledger-106', 'ledger', 'AccessShareLock', array['ledger_books','fund_profile_tenancy','accounting_periods','journal_entries']),
    ('ledger-107', 'ledger', 'ShareLock', array['intercompany_proposal_links']),
    ('ledger-108', 'ledger', 'ShareLock', array['bond_coupon_recognition']),
    ('ledger-109', 'ledger', 'ShareRowExclusiveLock', array['ledger_books']),
    ('fund-022', 'fund_accounts', 'ShareLock', array['bank_statement_line']),
    ('fund-023', 'fund_accounts', 'ShareRowExclusiveLock', array['account_balance_snapshot']),
    ('fund-024', 'fund_accounts', 'AccessExclusiveLock', array['account_balance_snapshot']),
    ('fund-025', 'fund_accounts', 'AccessExclusiveLock', array['account_definition','account_sync_history','account_margin_snapshot']),
    ('fund-validate', null, 'ShareUpdateExclusiveLock', array['account_definition','account_sync_history','account_margin_snapshot']),
    ('fund-contract', null, 'AccessExclusiveLock', array['account_balance_snapshot']),
    ('security-089', 'security_master', 'ShareLock', array['option_series_projection']),
    ('reporting-017', 'reporting', 'AccessExclusiveLock', array[]::text[]),
    ('reporting-activate', null, 'AccessExclusiveLock', array[
        'reporting_access_grants', 'reporting_artifact_audit', 'reporting_artifact_audit_chain_head',
        'reporting_artifact_blobs', 'reporting_artifact_catalog', 'reporting_artifact_packages',
        'reporting_delivery_jobs', 'reporting_delivery_receipts', 'reporting_governance_audit',
        'reporting_governed_runs', 'reporting_reconciliation_evidence', 'reporting_reconciliation_evidence_v2',
        'reporting_restatement_requests', 'reporting_run_create_claims', 'reporting_run_snapshots',
        'reporting_schedule_snapshots', 'reporting_statement_reconciliation_document_revisions',
        'reporting_statement_reconciliation_documents', 'reporting_financial_dependencies',
        'reporting_financial_impact_revisions'])
), selected as (
    select w.*, r.receipts, hashtextextended('meridian.' || w.scope || '.migrations.' || :'configured_schema', 0) as key
    from windows w left join runners r using (scope)
    where name = :'window'
), targets as (
    select unnest(relations) as target, required from selected
    union all
    select receipts, 'AccessExclusiveLock' from selected where scope is not null
), locks as materialized (
    select * from pg_locks
    where database = :'database_oid'::oid and pid is distinct from pg_backend_pid()
      and locktype in ('relation','advisory')
      -- Predicate locks from serializable transactions do not block DDL.
      and mode <> 'SIReadLock'
), checks as (
    select t.target, t.required, c.oid is null as missing,
           count(*) filter (where l.granted) as held,
           count(*) filter (where not l.granted) as queued
    from targets t
    left join pg_class c on c.relnamespace = :'schema_oid'::oid
          and c.relname::text = t.target and c.relkind = 'r' and not c.relispartition
    left join locks l on l.locktype = 'relation' and l.relation = c.oid and case t.required
        when 'AccessShareLock' then l.mode = 'AccessExclusiveLock'
        when 'ShareLock' then l.mode not in ('AccessShareLock','RowShareLock','ShareLock')
        when 'ShareRowExclusiveLock' then l.mode not in ('AccessShareLock','RowShareLock')
        when 'ShareUpdateExclusiveLock' then l.mode not in ('AccessShareLock','RowShareLock','RowExclusiveLock')
        else true
    end
    group by t.target, t.required, c.oid
    union all
    -- A bigint advisory key occupies two unsigned halves and objsubid = 1.
    -- A prepared transaction has no PID and can still hold a conflicting lock.
    select 'migration advisory lock', 'ExclusiveLock', false,
           count(*) filter (where l.granted), count(*) filter (where not l.granted)
    from selected s left join locks l on l.locktype = 'advisory' and l.objsubid = 1
        and l.classid::bigint = ((s.key >> 32) & 4294967295)
        and l.objid::bigint = (s.key & 4294967295)
    where s.scope is not null
    group by s.scope
)
select bool_or(missing or held > 0 or queued > 0) as blocked,
       string_agg(format('%s  %s  missing=%s  conflicting_held=%s  conflicting_queued=%s',
                         target, required, missing, held, queued), E'\n' order by target) as report
from checks
having count(*) > 0
\gset
\echo :report
\if :blocked
    do $$ begin raise exception 'Window blocked. Review missing targets and conflicting locks before retrying.'; end $$;
\endif
commit;
