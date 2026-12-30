-- psql -X -v schema=fund_accounts -f database/operations/validate_account_state_codes.sql
-- Run in autocommit so each validation releases its lock independently.
\set ON_ERROR_STOP on
set lock_timeout = '2s';

alter table :"schema".account_definition validate constraint ck_account_definition_account_type_code;
alter table :"schema".account_definition validate constraint ck_account_definition_operational_status_code;
alter table :"schema".account_sync_history validate constraint ck_account_sync_history_status_code;
alter table :"schema".account_sync_history validate constraint ck_account_sync_history_provider_link_status_code;
alter table :"schema".account_sync_history validate constraint ck_account_sync_history_failure_kind_code;
alter table :"schema".account_margin_snapshot validate constraint ck_account_margin_snapshot_margin_type_code;
alter table :"schema".account_margin_snapshot validate constraint ck_account_margin_snapshot_margin_call_status_code;
