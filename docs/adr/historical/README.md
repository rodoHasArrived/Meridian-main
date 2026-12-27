# Historical Architectural Decision Records

**Status:** archived
**Owner:** core-team
**Reviewed:** 2026-11-12

These eleven records are retained because current source still names their IDs through
`ImplementsAdr` attributes. They were recovered from the
[complete historical ADR snapshot](https://github.com/rodoHasArrived/Meridian-main/tree/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr).
Their decision text, original status, and dates are preserved; relative references to material
outside this restored set now point to that immutable snapshot. Recovery does not reapprove a
decision or establish that every historical implementation claim remains true.

Use the [current ADR index](../../../docs/adr/README.md),
[architecture references](../../../docs/architecture/README.md), and
[Engineering](../../../docs/engineering/README.md) for maintained guidance.

| Historical record | Example current source reference | Where current guidance lives |
| --- | --- | --- |
| [001: Provider Abstraction Pattern](001-provider-abstraction.md) | [BackfillCoordinator](../../../src/Meridian.Application/Backfill/BackfillCoordinator.cs) | [Provider management](../../architecture/provider-management.md), [provider implementation guide](../../development/provider-implementation.md) |
| [002: Tiered Storage Architecture](002-tiered-storage-architecture.md) | [PortableDataPackager](../../../src/Meridian.Storage/Packaging/PortableDataPackager.cs) | [Storage design: storage policies](../../architecture/storage-design.md#storage-policies) |
| [004: Async Streaming Patterns](004-async-streaming-patterns.md) | [AlpacaBrokerageGateway](../../../src/Meridian.Infrastructure/Adapters/Alpaca/AlpacaBrokerageGateway.cs) | [Repository rule set](../../development/repository-rule-set.md) |
| [005: Attribute-Based Provider Discovery](005-attribute-based-discovery.md) | [AlpacaBrokerageGateway](../../../src/Meridian.Infrastructure/Adapters/Alpaca/AlpacaBrokerageGateway.cs) | [Provider management: attribute-based discovery](../../architecture/provider-management.md#attribute-based-discovery-adr-005) |
| [006: Domain Events Polymorphic Payload Pattern](006-domain-events-polymorphic-payload.md) | [OptionDataCollector](../../../src/Meridian.Domain/Collectors/OptionDataCollector.cs) | [Domains](../../architecture/domains.md), [data dictionary](../../reference/data-dictionary.md) |
| [007: Write-Ahead Log and Event Pipeline Durability](007-write-ahead-log-durability.md) | [DeadLetterSink](../../../src/Meridian.Application/Pipeline/DeadLetterSink.cs) | [Storage design: event pipeline](../../architecture/storage-design.md#event-pipeline), [write-path invariants](../../architecture/write-path-invariants.md) |
| [010: HttpClientFactory for HTTP Client Lifecycle Management](010-httpclient-factory.md) | [AlpacaCorporateActionProvider](../../../src/Meridian.Infrastructure/Adapters/Alpaca/AlpacaCorporateActionProvider.cs) | No maintained page restates this decision; `ImplementsAdr("ADR-010", ...)` call sites are the current evidence |
| [013: Bounded Channel Pipeline Policy with Backpressure](013-bounded-channel-policy.md) | [OrderManagementSystem](../../../src/Meridian.Execution/OrderManagementSystem.cs) | [Storage design: event pipeline](../../architecture/storage-design.md#event-pipeline). The policy type is now `EventPipelinePolicy` in `src/Meridian.Core/Pipeline/` |
| [014: High-Performance JSON Serialization via Source Generators](014-json-source-generators.md) | [RobinhoodOptionsChainProvider](../../../src/Meridian.Infrastructure/Adapters/Robinhood/RobinhoodOptionsChainProvider.cs) | [Repository rule set](../../development/repository-rule-set.md) |
| [015: Strategy Execution Contract](015-strategy-execution-contract.md) | [BrokerageGatewayAdapter](../../../src/Meridian.Execution/Adapters/BrokerageGatewayAdapter.cs) | [Module map: OMS runtime ownership](../../architecture/module-map.md#oms-runtime-ownership-and-lifecycle). Broker adapters now implement `IBrokerageGateway` in `src/Meridian.Execution.Sdk/`; `BrokerageGatewayAdapter` bridges it to the ADR's `IOrderGateway` |
| [016: Platform Architecture Migration Mandate](016-platform-architecture-migration.md) | [StrategyLifecycleManager](../../../src/Meridian.Strategies/Services/StrategyLifecycleManager.cs) | [Layer boundaries](../../architecture/layer-boundaries.md), [module map](../../architecture/module-map.md), and [ADR-017](../017-modular-operational-monolith.md) for the current modular-monolith decision |

The third column routes readers to maintained pages; it does not mark a historical decision as
superseded unless that page says so.

The historical snapshot also contains a second record numbered 016,
[custody-position and cash reconciliation break typing](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr/016-custody-cash-reconciliation-break-typing.md).
The restored platform-architecture record is the one named by `StrategyLifecycleManager`'s
attribute description. The duplicate historical number is retained in provenance rather than
silently renumbered or treated as a new decision.
