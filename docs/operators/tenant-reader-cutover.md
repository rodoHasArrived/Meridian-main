# Check a tenant reader before opening traffic

Use this procedure after a grant, credential rotation, pool change or restore. Keep traffic closed until the owner reviews the result. Run the check separately for every login and target database, including each replica that will serve reads. It requires PostgreSQL 16 or later.

## Prepare a connection

1. Have the credential manager provision a dedicated database login per tenant and surface. Use separate credentials and pools for journal headers, reporting metadata, privileged jobs and migrations. Keep passwords, certificates, service files and customer identifiers out of Git, shell history and shared logs. Configure a private libpq service and a protected password file or client certificate. Verify the server name and certificate chain over TLS.
2. Follow [journal reader provisioning](tenant-journal-reader.md) or [reporting isolation](reporting-database-isolation.md). Inventory default privileges, service grants, function owners and other database access. A reader should own no objects. Rehearse the same grants on an isolated copy first.
3. As owner, verify the target database, schema and tenant against the deployment inventory. Join `journal_reader_logins` or `reporting_database_principals` to `pg_roles` on **both** `login_oid = oid` and `login_name = rolname`. Require exactly one matching row for the approved tenant and login. For reporting require `access_kind = 'TenantReader'`. Use this reviewed OID as `reader_oid`. Never discover the expected identity through the connection being tested.
4. For journals, choose two distinct, existing journal entry IDs. Confirm that the first belongs to the approved tenant and the other to a different tenant. Verify each entry's period, book and current fund binding independently. For reporting, use the exact expected and other tenant IDs. Both must have a known nonempty package and catalog. Run the test in both directions. Missing fixtures leave access unverified.

## Verify the effective login

Start a new process through the same database route and authentication method as the reader. Set the variables below from the private deployment inventory. Use `journal` or `reporting` as the surface. Put no password or connection URI in these variables. Disable shell tracing. The arguments contain identifiers, so run from a trusted operator host with private process visibility.

```bash
psql -X -w "service=$READER_SERVICE" \
  -v database="$TARGET_DATABASE" -v schema="$TARGET_SCHEMA" -v surface="$SURFACE" \
  -v reader="$EXPECTED_LOGIN" -v reader_oid="$EXPECTED_LOGIN_OID" \
  -v expected="$EXPECTED_FIXTURE" -v excluded="$OTHER_FIXTURE" \
  -f database/operations/check_tenant_reader.sql
```

Require exit zero and the final verification message. The repeatable-read transaction writes no data. It takes ordinary read locks and limits lock waits to two seconds and each statement to 30 seconds. On timeout close the connection, investigate and retry in a quieter window. The reporting check can read all visible metadata. It sets a conflicting tenant value locally and checks both tables for foreign rows. The journal probe checks the two supplied entries. Never use a missing negative fixture as proof.

The script checks the authenticated session, effective role, login attributes, memberships in either direction, database identity, schema creation rights and effective table, column and sequence privileges. It checks the journal barrier or active reporting policies and rejects additional accessible security-definer functions. System schemas are outside the privilege inventory. The result is a point-in-time check. It cannot verify the upstream application caller, independently prove a fixture's owner, certify all function bodies or protect against later grants. Review the actual grants and test denied payload and base-table access separately.

## Rotate, stop or recover

Keep the new pool closed until it passes. For a replacement login, repeat the owner binding and credential checks, switch the intended pool, then disable the old login and drain its connections and transactions. For in-place rotation, invalidate the old credential and prove that a new connection using it fails. Existing sessions survive a password change. Never leave a previous pool running as a fallback after revoking its authority.

On any mismatch, stop routing the reader, disable the affected login, drain sessions and follow the matching revocation runbook. Check service access separately. Never route readers through a privileged job to maintain availability. After a restore, repeat the [routine privilege checks](../../database/operations/restore_routine_privileges.sql) and re-establish owner-verified bindings before testing new connections. Retain only a private record of deployment revision, time, target, approved binding, check result and rollback decision.

For a local rehearsal, run `bash database/tests/journal_reader.sh` and `bash database/tests/reporting_reader_isolation.sh`. Both generate and rotate synthetic SCRAM credentials on isolated PostgreSQL 16.14 servers. Repeat each command with `17` as its argument to use the integration runner's pinned image and test the additional `MAINTAIN` privilege. No deployment credentials are needed.
