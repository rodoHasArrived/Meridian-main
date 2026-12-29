# Meridian Provider Patterns

Use these source anchors and admission cases instead of copying an uncompiled universal skeleton.
Resolve paths and signatures at the task's inspected commit; each adapter has different capabilities.

## Current Source Anchors

| Need | Read first | What to verify |
| --- | --- | --- |
| Streaming | `src/Meridian.ProviderSdk/IMarketDataClient.cs` | Lifecycle, subscriptions, simulation, publication, cleanup |
| Historical data | `src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs` | Capabilities, declared price basis, `CoverageFeed`, unsupported outcomes |
| Options chains | `src/Meridian.ProviderSdk/IOptionsChainProvider.cs` | Optional observations, unavailable/incomplete exceptions, contract terms |
| Brokerage and accounts | `src/Meridian.Execution.Sdk/IBrokerageGateway.cs`, `IBrokerageAccountSync.cs` in the same directory | Read versus execution authority, account scope, capability boundaries |
| Accounting exports | `src/Meridian.ProviderSdk/AccountingSystem/IAccountingSystemProvider.cs` | Existing export and validation contract; no implicit posting authority |
| Module wiring | `src/Meridian.ProviderSdk/IProviderModule.cs`, `src/Meridian.Infrastructure/Adapters/Alpaca/AlpacaProviderModule.cs` | Current `Register` signature, concrete factories, lifetimes, interface forwarding |
| Historical admission | `src/Meridian.Infrastructure/Adapters/Alpaca/AlpacaHistoricalDataProvider.Admission.cs` | Envelope, instrument, completeness, continuation, rejection reasons |
| Trusted pagination | `src/Meridian.Infrastructure/Adapters/Polygon/PolygonPagination.cs` | HTTPS origin, credential-safe cursor identity, no fragment/user-info |
| Bounded options retrieval | `src/Meridian.Infrastructure/Adapters/Polygon/PolygonOptionsChainProvider.Pagination.cs` | Page/row bounds, repeated pages, later-page failure, cancellation |
| Price-set conversion | `src/Meridian.Contracts/Domain/Models/AdjustedHistoricalBar.cs` | Complete declared raw/adjusted sets; never infer raw from adjusted fields |

These paths are navigation evidence, not blanket endorsements. Inspect the relevant tests and
consumer before reusing a pattern. For banking or financing integrations, route through the current
source map and owning contracts; do not force them into an OHLCV interface.

## Outcome Contract

Before implementation, map each case to the existing return value, exception, status, or receipt:

| Case | Required meaning |
| --- | --- |
| Complete nonempty | All admitted pages/rows match the requested identity, period, and feed |
| Complete-empty | Provider explicitly proves an exhausted valid response with no observations |
| Unavailable | Acquisition cannot provide the requested observation or capability |
| Incomplete | Earlier rows exist, but a failure, limit, malformed page, or coverage gap prevents completeness |
| Cancelled | Caller cancellation propagates, without conversion to any successful result |

Do not introduce these words as new enum members unless the task needs and authorizes a contract
change. Keep existing explicit outcome representations and trace how each caller handles them.

## Admission Scenario Matrix

Choose applicable rows and state expected results before writing the test.

| Synthetic scenario | Expected behavior |
| --- | --- |
| Two valid pages, final continuation absent/null per vendor contract | All rows admitted once, completeness only after documented exhaustion |
| Valid first page, second page fails or contains malformed data | No complete result or successful empty fallback; existing incomplete/unavailable outcome |
| Repeated cursor, endless pages, row/page cap reached | Bounded termination with an explicit incomplete outcome |
| Continuation changes scheme, host, port, path, user-info, or fragment outside permitted contract | Refuse before sending credentials; test captured outbound requests |
| Envelope omits a required collection or identity field | Malformed/unavailable, not silently empty |
| HTTP partial response or content-range on a full-dataset request | Reject unless partial acquisition is explicitly represented and supported |
| Requested A, returned B; wrong expiration or adjusted option multiplier | Reject mismatch or preserve actual supported terms; never relabel |
| Source timestamp absent, stale, or in different units | Preserve absence or correctly normalized source time and feed freshness separately from receipt |
| Underlying price missing; valid numeric zero in another optional field | Keep missing distinct from zero; no invented midpoint, strike, or latest price |
| Adjusted OHLC without raw OHLC; incomplete adjusted set | Preserve declared basis; no raw substitution or mixed-component reconstruction |
| Cancellation before request, between pages, during mapping | Caller cancellation propagates with no later requests or successful publication |
| Server timeout after some rows | Explicit incomplete/unavailable outcome; not caller cancellation or empty success |
| Duplicate/reordered rows or parallel arrays of unequal lengths | Apply documented identity/order rules; never silently zip/truncate mismatched data |
| Secret-bearing URL appears in an HTTP exception | Operator-facing diagnostics retain safe reason codes, never credential values |

## Construction And Cleanup

Read the matching template only after selecting the current capability contract. Templates are
starting points: validate constructors, namespace ownership, options, JSON contexts, and registration
against working source. Keep vendor DTOs at the adapter boundary and reuse typed Security Master
terms rather than independently parsing economic conventions in every consumer.

Use the owning HTTP/WebSocket abstractions and rate limiting. In cleanup, cancel owned work,
await completion within a bounded timeout, dispose owned resources in `finally`, and prevent
reconnection during shutdown. Dispose injected resources only when the ownership contract says so.

## Test Seams

Use xUnit and FluentAssertions for .NET behavior, NSubstitute for substitutable interfaces, and a
stub `HttpMessageHandler` for controlled HTTP. Follow the local handler in
`tests/Meridian.Tests/Infrastructure/Providers/AlpacaHistoricalDataProviderTests.cs` or the
request-capturing handler in `PolygonOptionsChainProviderTests.cs` in the same directory. Do not
assume a shared helper, private method, or virtual seam exists without checking it.

Use a fixed `TimeProvider` or existing deterministic clock seam for freshness tests. Record the
request sequence, cancellation token, returned instrument, observation basis, and downstream outcome.
For wire format, consult official docs and recorded fixtures for the exact endpoint/feed; fabricated
payloads must still match that documented shape. Keep live credentials and real account data out of fixtures.

## Evidence Boundary

Package checks and example-lint controls verify instructions, not C# compilation, financial behavior,
or provider compatibility. Run the touched implementation's build and regression tests. State the
commit, commands, executed counts, skipped prerequisites, and remaining vendor assumptions.
