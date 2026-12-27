# Module registration and validation

**Status** Active
**Owner** Core Team
**Reviewed** 2026-12-26

Phase 1 compares the [Phase 0 baseline](modularity-baseline.md) at `b8350aaf01`
with the explicit registration paths below. No module is discovered by scanning assemblies.

## M1 · Workflow actions

`IWorkflowDefinitionProvider` contributes a workflow with a unique ID. The
[registry](../../src/Meridian.Ui.Shared/Workflows/WorkflowRegistry.cs) indexes its actions
once per host. It sorts workflows by workspace, title and ID. The library and the
extensibility provider consume the same validated registry.

- Put a shared action in each workflow where it is available. Keep all its fields
  identical, including alias and route order. Define the three built-in evidence
  actions in `BuiltInWorkflowDefinitionProvider.EvidenceActions` only.
- Each workflow owns its evidence and market-pattern tags. The action registration
  includes all workflow IDs in display order followed by the action ID. It carries
  the union of the applicable evidence tags and core objects. Reading workflow
  registrations preserves the association between individual workflows and their tags.
- IDs and aliases share one case-insensitive namespace. A conflicting definition,
  repeated workflow, duplicate action within a workflow or colliding alias reports
  both sources. A route on an inbox item takes precedence over its kind. The explicit
  break-queue route opens retained cases. An unrouted reconciliation break opens
  reconciliation review.

The built-in fixture contains 9 workflows, 43 actions and 52 registrations. Only the
packet, validation and manifest action registrations gained membership, evidence
and target-object metadata. All four workflows keep their original definitions.

## M2 and M3 · Host registration

[ServiceCompositionRoot](../../src/Meridian.Application/Composition/ServiceCompositionRoot.cs)
already had one ordered `IServiceFeatureRegistration` plan at the baseline. It retains
the feature predicates, credentials before providers, pipeline before canonicalization,
production checks and the hosted guard that inspects late registrations. The storage
step delegates to the [Security Master](../../src/Meridian.Application/Composition/Features/SecurityMasterServiceRegistration.cs)
and [instrument](../../src/Meridian.Application/Composition/Features/InstrumentServiceRegistration.cs)
adapters. They live in Application because they select storage implementations and
hosted workers. The instrument project remains independent of host composition.

1. When a host supplies `IConfiguration`, read only that configuration, including
   missing keys. Otherwise use the legacy process environment.
2. A nonblank domain connection string wins. A participating store can inherit
   `MERIDIAN_DATABASE_URL` when its domain connection is missing. Security Master
   uses `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` and Asset Operations uses
   `MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING`. Supply a PostgreSQL connection
   string with a host. Errors name the offending setting and omit supplied values.
3. Each enabled store binds its schema at composition. The defaults are
   `security_master` and `asset_operations`. The Security Master snapshot interval
   and replay batch size default to 50 and 500. Overrides in
   `MERIDIAN_SECURITY_MASTER_SNAPSHOT_INTERVAL` and
   `MERIDIAN_SECURITY_MASTER_REPLAY_BATCH_SIZE` must be positive integers.
4. Without a connection, the module uses its existing inactive or in-memory services.
   No Security Master warmup, listener or vendor worker starts for an inactive master.
   A child host retains local cache initialization and omits process-wide workers.
   The history reader shares the projection store. Inactive operator, ingest and
   publication aliases share one inactive service. A custom operator service never
   acquires the other two authorities through this fallback.

### Reproduce the comparison

The table records the Phase 1 comparison. See the
[host capability measurements](modularity-capabilities.md#registration-changes)
for the additional registrations through Phase 5.

Run the following after building the test project. The fixture creates local temporary
data, inspects service descriptors twice and starts no worker. Each snapshot is the
UTF-8 sequence of service type, tab, lifetime and LF for every descriptor in order.
The table shows counts and the first 16 digits of each SHA-256 digest on Linux x64.

```sh
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --no-build \
  --filter 'FullyQualifiedName~CompositionSnapshotTests' --logger 'console;verbosity=detailed'
```

| Profile | Before | After | Before digest | After digest |
|---|---:|---:|---|---|
| default | 735 | 735 | `f3b79d72b1a63ad8` | `f3b79d72b1a63ad8` |
| minimal | 321 | 321 | `1c82cd7594479ffb` | `1c82cd7594479ffb` |
| web | 735 | 735 | `f3b79d72b1a63ad8` | `f3b79d72b1a63ad8` |
| child | 732 | 732 | `0bae4faeaf0b9f85` | `0bae4faeaf0b9f85` |
| durable | 828 | 828 | `1766fd66da572539` | `1766fd66da572539` |
| workstation | 1362 | 1366 | `e11fca1d0d9cd70c` | `5424230917e57723` |

The durable fixture configures Security Master and Asset Operations without opening
a database. The workstation fixture also calls `AddWorkstationSharedServices`.
Only the workstation gains descriptors, for three strategy providers and a capability
provider. Filtering those additions reproduces every original type and lifetime in order.
The composition tests also verify alias identity and process-wide worker counts.

## M4 · Strategy versions

Register an [IStrategyEngineDefinitionProvider](../../src/Meridian.Strategies/Services/IStrategyEngineDefinitionProvider.cs)
as a singleton beside the built-in providers. The registry validates every ID/version
pair case-insensitively, rejects surrounding whitespace, and copies nested input lists
before validation. Each revision needs an owner. Versions are opaque strings.

`Browse(id)` selects the first entry in display order by name, ID and version.
`GetExact(id, version)` is the run path. No missing revision silently selects a
different revision. The original 11 serialized definitions, supported modes and
covered-call validation hashes are preserved. Discovery cannot execute an order,
accept a promotion or override a blocked dependency.

## M5 · Shared diagnostics

[ExtensionDiagnostics](../../src/Meridian.Core/Diagnostics/ExtensionDiagnostics.cs)
checks IDs, owners, required versions and prerequisite facts. Workflow action reuse,
inbox routing and strategy revision matching remain separate. A duplicate includes
both source names. A disabled feature has reason `capability-disabled`. A configured
consumer missing a prerequisite is blocked with `missing-prerequisite` and public
prerequisite names. A registered capability describes wiring only.

The existing configuration-protected extensibility endpoint carries an additive
`capabilities` list. A missing list reads as empty. Catalog providers cannot replace
each other's entries, grant permissions or report credentials. Live readiness and
command authorization remain the responsibility of each operation.

## Verification and rollback

Exercise `CoreExtensibilityContractsTests`, `WorkflowLibraryEndpointTests`,
`StrategyEngineValidationServiceTests`, `ServiceCompositionRootTests`,
`ProcessWideHostedServiceRegistrationTests` and `StorageFeatureRegistrationTests`.
The fixtures reverse provider order, supply conflicting aliases and versions, mutate
provider inputs and verify unavailable modes. Run the browser Designer and
design-system tests for rule editing and the submitted order time.

A failing registration is corrected at its source before the next startup. Remove
the new provider or restore the previous host composition together with its
registrations. This phase introduces no new writer, schema migration, retained ID
or credential. Older catalog readers can ignore the additive field.
