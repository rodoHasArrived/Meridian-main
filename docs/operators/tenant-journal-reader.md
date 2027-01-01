# Provision a tenant journal reader

Ledger migration 106 installs a login registry and a PostgreSQL security-barrier view. It grants no reader access. It takes ordinary read locks on the source tables while creating the view and exclusive locks on the new objects. There is no table scan, data backfill or journal rewrite. The migration waits up to two seconds to acquire locks. Rehearse on a disposable restore and schedule after ledger migrations 104 and 105. Do not apply an ordinal out of order.

The view exposes four fields for each visible posting. A login can see ledger book, period and journal identifiers and the posting timestamp. Descriptions, payloads, content hashes, global sequence numbers, amounts and journal legs remain private. The view excludes orphaned entries, unbound periods, and records where period, book and the current fund registry disagree. It covers **an entire tenant**, including each of that tenant's companies. A caller who has narrower permissions must use the authorized application. An empty result cannot establish that a posting does not exist.

## Provision

1. Run `bash database/tests/journal_reader.sh` from the repository root. It uses an isolated PostgreSQL 16.14 server. Review current role ownership, PUBLIC rights, inherited and default privileges, accessible views and security-definer functions in every schema. Keep trusted owners, role administrators, migration runners, replay workers and other global services separate. The journal view does not restrict any pre-existing base-table permissions.
2. Use a fresh, dedicated LOGIN per tenant reader with no memberships in either direction. Use a connection pool that authenticates as that login. A connection broker that authenticates with a shared identity cannot supply this boundary. SET ROLE and tenant session variables do not change the authenticated identity.
3. As the ledger owner, supply the actual schema, login and canonical lower-case tenant registered in `fund_profile_tenancy`. Use `psql -X -v schema=ledger -v reader=example_reader -v tenant=example_tenant -f database/operations/grant_journal_reader.sql`. The transaction binds both role name and PostgreSQL OID, grants schema usage and grants column-level SELECT on the view. It creates no role or password.
4. Use the dedicated reader to check fixture IDs in `ledger.tenant_journal_headers` against the expected book and period. Verify denied base-table access and another tenant's absence. Repeat after any role, grant, schema, pool or restore change. Do not give this login to the application store. The normal store must continue to perform tenant authorization, posting, replay and global collision checks with its separately reviewed service authority.

Before routing any reader traffic, [check the actual tenant login](tenant-reader-cutover.md) using owner-verified journal entry IDs. Repeat after every credential or pool change.

## Revoke and recover

Use `psql -X -v schema=ledger -v reader=example_reader -f database/operations/revoke_journal_reader.sql` as owner. Drain the pool and terminate old sessions and outstanding transactions before reassigning privileges. Revocation cannot retract previously delivered results or alter existing transaction snapshots. A failed grant or revocation rolls back as a unit. A renamed login or a reused name requires owner reconciliation of both the mapping and direct ACLs. Never rely on a name alone.

After restoring to another cluster, keep reader traffic closed. Rebuild the mapping and grants from independently verified roles before admitting connections. OIDs can change or be reused. To disable the feature revoke every binding and grant, then check remaining access paths. Retiring the view or registry requires a separate forward migration after dependents have moved. No base-table policy or journal repair is needed.
