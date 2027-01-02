# Isolate reporting metadata by PostgreSQL login

Reporting migration 017 installs an owner-managed binding table, two lookup functions and an explicit cutover function. The migration grants no reader access and leaves all existing reporting policies in place. The schema-control baseline therefore still reports the reporting tables without RLS. Use this runbook only for an approved deployment that needs dedicated database readers.

A reader sees its own tenant's package IDs, counts, artifact IDs and storage timestamps. It gets no payloads, token hashes, grants, job content, audit trail, identity records or ledger access. Access is tenant-wide within that metadata. Keep company-specific and end-user authorization in the application. Do not use this login for a caller entitled to only part of a tenant.

## Before activation

1. Rehearse on a disposable restore with `bash database/tests/reporting_reader_isolation.sh`. The script uses an isolated container and synthetic records. It exercises a non-superuser owner, two tenant logins, an unknown login, a privileged worker, a name change, conflicting policy rollback and revocation.
2. Inventory every login and inherited privilege on the reporting schema. Check schema ownership, default grants, role memberships, security-definer functions and views. Remove any public or indirect path to business data. The database owner, migration owner, superusers, members of owning roles and roles with BYPASSRLS are privileged. Never pool a reader through one of those accounts or a proxy that authenticates to PostgreSQL with one shared login. Restrict access to the database and other schemas separately.
3. Separate global schedulers, audit jobs, token lookup and the existing application connection from tenant readers. Register **every non-owner service login** that must keep its existing cross-tenant SQL privileges. Omitted non-owners will see no reporting rows after cutover. A service binding grants no SQL privileges by itself. The financial tables still require their existing transaction-local tenant and company settings.

Using psql as the schema owner, set `schema` and `service` to the reviewed schema and service login. Confirm the returned OID belongs to that login. Repeat for each trusted service.

```sql
select oid as service_oid from pg_catalog.pg_roles
where rolname = :'service' and rolcanlogin
\gset
insert into :"schema".reporting_database_principals (login_oid, login_name, access_kind)
values (:service_oid, :'service', 'Service');
grant execute on function :"schema".reporting_service_login(), :"schema".reporting_reader_tenant() to :"service";
```

After any logical restore to a different cluster, keep application and reader traffic closed. Reconcile role names and role OIDs against the reviewed identity inventory, including the current function owner. Recreate bindings and grants for the restored logins before reopening connections. OIDs are local to the cluster and a reused name is insufficient proof of identity.

## Activate and grant

Schedule a maintenance window. The following **one-time** call takes ACCESS EXCLUSIVE locks across 18 reporting tables and installs an additional restrictive policy on each of the two existing forced-RLS tables. Lock waits time out after two seconds per lock. The call rewrites no data. A policy conflict or lock failure rolls back the entire call. Keep the owner session available for recovery.

```sql
select :"schema".activate_reporting_login_isolation();
```

Verify the application and global jobs before admitting readers. Provision a separate, least-privileged LOGIN through the deployment credential manager for each tenant. Use a separate pool per authenticated login. Run the grant script as owner with the exact, case-sensitive tenant ID.

```sh
psql -X -v schema=reporting -v reader=report_reader_alpha -v tenant=alpha -f database/operations/grant_reporting_reader.sql
```

The script refuses an unactivated schema, wildcard binding, privileged role, inherited membership or existing reporting table rights. The policies check the authenticated login name and OID on each statement. A changed session setting or SET ROLE cannot select a different binding. Never grant TRUNCATE, ownership, role administration or bypass rights to readers. PostgreSQL row security does not govern TRUNCATE.

From each reader connection, compare `select distinct tenant_id from reporting.reporting_artifact_catalog` with the reviewed tenant and check that selecting a payload is refused. Test a known nonempty package in each tenant. A zero-row result alone cannot establish isolation.

Before routing any metadata traffic, [check the actual tenant login](tenant-reader-cutover.md) with a positive fixture in each tenant. Memberships in either direction, database creation rights and sequence privileges in the reporting schema block provisioning.

## Recover or revoke

On a failed activation, investigate the conflicting policy or lock holder before retrying. After activation, restore a missing service binding through the owner account. Retain the original financial policies. For a reader rollback, stop traffic, disable its login, drain existing sessions including long-running transactions, and revoke its mapping and column grants as owner.

```sh
psql -X -v schema=reporting -v reader=report_reader_alpha -f database/operations/revoke_reporting_reader.sql
```

Revoke before renaming or dropping the login. The script refuses a reused name. For a stale principal, verify the historical OID and role grants with the database owner before removing its binding. An application rollback can keep isolation in place with only the original trusted services. Removing policies would require a separate reviewed forward migration. Never edit migration 017 or relax the two financial scopes.
