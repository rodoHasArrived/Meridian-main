# Host capabilities and access

**Owners** Application composition and Workstation Shell · **Reviewed** 2026-12-26

Use `GET /api/workstation/extensibility/catalog` to explain which features a host
selected. The catalog cannot tell a caller whether a particular portfolio, price,
workflow or account is ready to use. Its existing route permission and every
feature's own authorization and eligibility checks still apply.

## Read the catalog

| State | Meaning | Example and follow-up |
| --- | --- | --- |
| Configured | A module ran during composition or the host owns process-wide workers. | `module-storage` has reason `module-selected`. Check the storage feature's own prerequisites before relying on it. |
| Disabled | The feature was switched off or this host does not own the work. | A child host reports `process-wide-workers` with reason `child-host`. Check the parent for background processing. |
| Available | Required registrations are present. | `market-data-collection` requires both the event publisher and the quote collector. Check operational health separately. |
| Degraded | An optional dependency is absent. | With Security Master persistence configured, read access can remain available without the corporate action fetcher. Its reason is `optional-refresh-unavailable`. |
| Blocked | A required registration is missing. | Inspect the ordered prerequisite IDs, for example `security-projection-store`. Correct host composition. Never substitute a successful empty result. |

Capability IDs and prerequisite IDs are public constants chosen by the owning
module. Keep storage paths, connection strings, configuration values, type names,
exception messages and tenant or operator IDs out of this response.

## Compare existing profiles

`ServiceCompositionRoot.AddMarketDataServices` records each selected module after
its registration succeeds. `HostCapabilityPlan` retains the names, process
ownership and the refresh switch from the bound Security Master options.
`RegistrationCapabilityProvider` uses `IServiceProviderIsService` on the final
provider. Reading the catalog neither starts workers nor probes a database.
Hosts that compose only the workstation catalog continue to report their local
workflow and strategy prerequisites.

| Profile | Active modules and workers |
| --- | --- |
| `CompositionOptions.Minimal` | Configuration, coordination, storage and ledger. Collection and request refresh are disabled. |
| `BackfillOnly` | Adds credentials, providers, routing, symbols, backfill, ETL, pipeline and HTTP. No live collector. |
| `WebDashboard` | Also selects maintenance, diagnostics, collectors and canonicalization. Process-wide work belongs to the owning host. |
| Child dashboard | Selects the same dashboard modules with `EnableProcessWideHostedServices = false`. Explicit refresh requests still require an enabled switch, an available projection, the adapter and the queue. |

The bound Security Master storage options distinguish an inactive placeholder
from configured persistence. Invalid settings fail startup validation. Removing
the event publisher prevents collector resolution even if discovery is skipped.
A user with `ViewConfig` alone may inspect strategy validation but cannot submit
a validation request. The server independently checks `ViewStrategies`.

## Registration changes

The [six composition snapshots](modularity-registration.md#reproduce-the-comparison)
measure service type, lifetime and order. The first column uses the original
composition. The second includes the changes through persistence. The final
column includes the strategy registration helper and this capability catalog.
Each final digest is the first 16 digits of the SHA-256 measurement on Linux x64.

| Profile | Phase 0 | Before T1 | After T2 | Final digest |
| --- | ---: | ---: | ---: | --- |
| default | 735 | 737 | 738 | `3d54e5d34491ef2b` |
| minimal | 321 | 323 | 324 | `ab370df98d31355d` |
| web | 735 | 737 | 738 | `3d54e5d34491ef2b` |
| child | 732 | 734 | 735 | `4bed11227b83ed51` |
| durable | 828 | 832 | 833 | `22ea5c92073aa69b` |
| workstation | 1,362 | 1,375 | 1,376 | `cf4874b5537d5bcd` |

All six profiles added the instrument module, its registry and one
`HostCapabilityPlan` singleton. The durable profile also added a refresh adapter
and queue. The workstation added three strategy providers, one capability
provider, three Security Master conflict and impact services and four
reconciliation contributors. Removing just these additions from each
measurement reproduces the original ordered service types and lifetimes.
Compared with the pre-T1 measurements, only the plan is new. Moving the
strategy registrations into their helper changed no other descriptor.

## Extend and verify

Give a new module a stable ID alongside its existing predicate. Declare any
additional capability under the owner that knows its mandatory dependencies.
Use the same switches as the registration path. Check the feature without
resolving a worker, test an absent dependency and try the actual protected
operation with a less privileged principal.

Run `HostCapabilityPlanTests` and `StrategyDesignerWorkstationEndpointsTests`
in `Meridian.Tests`. See the [registration rules](modularity-registration.md)
and the [synthetic extension guide](../development/modularity-extensions.md).
