# Reconciliation storage capabilities and replay

**Owners** Strategy Analytics, Accounting and Ledger · **Reviewed** 2026-12-27

## E5 · Choose the storage contract

| Surface | Durable operations | Limits |
| --- | --- | --- |
| `InMemoryReconciliationRunRepository` | None. One instance serializes writes, normalizes observation history and holds a lease through the read callback. | One host partition per instance. Data ends with the process. Production and hosts asserting durable stores reject it. |
| `FileReconciliationRunRepository` | Atomic snapshot replacement, serialized read-normalize-write, independent readers, restart and cross-instance mutation lease. | One isolated data directory per host partition. Requires a filesystem supporting the existing mutation lock and atomic replacement. |
| `PostgresReconciliationBreakQueueRepository` | Tenant and company scope, version checks, command and bulk receipts, audit rows and idempotency keys under the queue transaction. | Break casework has its own schema. It does not implement the run repository. |
| Journal and lot writers | Their existing domain-specific transactions. | Run history and casework grant no posting or lot mutation authority. |

A run ID addresses one strategy history within an authorized partition. A
reconciliation ID cannot be rebound to a different strategy or bank. Retain
the newest legacy copy of a duplicate ID within the same scope. Conflicting
ownership blocks both reads and writes. Scope the host root before opening it.
The run record has no tenant column. Use the scoped service for user reads and
never share a data directory between unrelated tenants. Scope and permissions
on casework remain mandatory.

Both run stores return detached evidence, list newest first and preserve commit
order for tied timestamps. Retrying the same observation cannot displace a later
resolution. An explicit update in the same scope retains one row for that ID.
The optional `SourceFirstObservedAt` records the original age input where a prior
break supplied an earlier time. Inserting a late match can therefore start a
new episode without waiting for redelivery. Rows predating this field preserve
their recorded age when the original observation cannot be recovered.

A cancellation before acquisition or while waiting cannot publish a mutation.
Release the lease even on failure. Never call back into the same repository
while holding its lease. Keep an acknowledgement lost after publication distinct
from a failed write. Retry the original ID and inspect the retained result.

For a durable implementation, implement `IDurableReconciliationRunRepository`,
including atomic continuity and the leased read. Older implementations can
still use the compatibility interface outside durable composition.
`RequiresProductionCapabilityAttribute` names the stronger contract on
`IReconciliationRunRepository`. The production policy checks the final
implementation, including factory results. A name-based exception cannot
bypass the requirement.

An absent history starts empty. An unreadable or inconsistent history must never
silently become empty. Compare summary counts, open status and required row IDs
before accepting the snapshot. On failure stop affected writers, preserve
`reconciliation-runs.json` and restore a verified backup. Reopen it through a
fresh instance and compare history and active breaks before resuming. Preserve
new observation metadata on rollback. An older writer can discard it.

### Test another store

Derive the backend fixture from [ReconciliationRunRepositoryContractTests](../../tests/Meridian.Tests/Application/ReconciliationRunRepositoryContractTests.cs).
Implement `OpenPartition` so two opens of one partition see the same history
and different partitions can use the same run ID independently. Use a fresh
partition root per test. For a durable implementation, add restart,
competing-writer and damaged-history tests, as in the [file fixture](../../tests/Meridian.Tests/Application/FileReconciliationRunRepositoryTests.cs).

```sh
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj \
  --filter 'FullyQualifiedName~ReconciliationRunRepository|FullyQualifiedName~ReconciliationRunProjectionEquivalence|FullyQualifiedName~ProductionRegistrationGuardService'
```

Run the queue fault tests against a disposable PostgreSQL instance. The
fixture adds a failing constraint only in its generated schema. A skipped
database test provides no evidence of transaction rollback.

```sh
python3 build/python/cli/buildctl.py integration-env up
python3 build/python/cli/buildctl.py integration-env run --suite meridian-integrations \
  --filter 'FullyQualifiedName~PostgresReconciliationBreakQueueStoreContractTests'
python3 build/python/cli/buildctl.py integration-env down
```

## E6 · Decision on derived events

**Defer a new outbox.** The concrete recovery requirement is to see the committed
break state and its audit after a lost acknowledgement. `ReconciliationRunService`
returns directly from the repository save. `StrategyRunContinuityService` reads
the stored latest result. Governance takes the latest-snapshot lease. Neither
depends on a second publish after a write. A new notification would add a second
delivery path without addressing a missed reader.

For durable casework, the existing queue transaction stores the mutation,
audit and receipt. Tests in `PostgresReconciliationBreakQueueStoreContractTests`
reject the final queue revision in an isolated schema after those writes.
Reopen and verify no case update, audit event, receipt or bulk key escaped.
Retry after removing the fault, discard the acknowledgement and redeliver on
a new repository instance. The case version, original outcome and receipt count
stay unchanged. A single command appends one `CaseworkReplayAccepted` audit
event without changing status or repeating the assignment. An exact bulk retry
returns its retained result without adding case transitions. These tests cover
transaction failure and a lost response. A physical power outage and external
broker delivery remain untested.

Revisit only for a named consumer that must receive every committed change
without polling retained history. Verify whether a durable existing event
stream can meet its ordering and replay needs first. A separate delivery path
would require stable event and correlation IDs, a versioned payload, a write
inside the owning transaction, retries, consumer deduplication and crash tests.
Never publish an uncommitted decision.
