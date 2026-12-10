# Offline financial provider simulation and certification (OSS-01)

**Status:** candidate; compilation, restore, test execution and independent review pending.
**Owner:** core-team. **Reviewed baseline:** f5ced7d68c2996014969b8a9883275ee6a0b4914 (2026-12-10).

Use the existing provider conformance suite for network-free semantic and cancellation checks.
Use the new `ProviderSimulation` under `tests/Meridian.Tests/Infrastructure/Providers/Simulation/`
when the HTTP stack, request order, pagination, headers, status codes, delay, or state transitions
matter. It is test-only. A fresh server per scenario uses a local port, no proxy or redirect,
a guarded exact HTTPS origin rewritten to loopback, synthetic credentials, and ordered
WireMock mappings. A response marker and the request journal establish completion; the port,
wall clock and request headers are not in the scenario digest.

## Dependency and transport boundaries

WireMock.Net 2.36.0 (Apache-2.0), published 2026-12-06, is centrally pinned and privately referenced
only by Meridian.Tests. Upstream: https://github.com/wiremock/WireMock.Net and
https://www.nuget.org/packages/WireMock.Net/2.36.0. See https://wiremock.org/dotnet/stubbing/
and https://wiremock.org/dotnet/scenarios-and-states/. Restore, transitive license/advisory
review and locked-profile regeneration are required before acceptance. .NET 10 compatibility
is advertised via compatible target frameworks; actual Meridian restore is not yet verified.
HTTP/JSON is the only transport in scope for these candidate tests. HTTPS/TLS, native WebSocket,
FIX, gRPC, binary streams, SDK sockets and actual provider entitlements are not proven by
this loopback HTTP transport; use capability-specific harnesses and report unsupported.
Do not enable WireMock proxy/recording or the administration API in deterministic tests.

## Adding a scenario

Define a stable ID, version, expected vendor hostname and ordered SimulationStep list (method,
path, response status/body, optional query/header match, delay and Retry-After).
Use synthetic credentials, identifiers and the existing SyntheticScenarioGenerator for
market values. Each step advances the server state once; a wrong path, wrong cursor,
repeated or extra request cannot yield a complete transcript. Increment the scenario version
for intentional contract changes; retain the digest in certification evidence. A fresh
server and ephemeral data root isolate tests. No production provider wiring changes.

Use existing conformance fixtures and actual adapter entrypoints rather than writing a
second parser. The candidate contracts cover Alpaca paginated raw bars, Polygon split-adjusted
bars, FRED rate observations and missing/vintage semantics, EDGAR three-endpoint ticker
discovery, declarative connector sealed receipt/revision integrity with fixed fake clock,
plus a transport-level synthetic order/partial-fill/cancel/account activity sequence. The
broker scenario is not an actual brokerage-gateway certification. No live orders or accounts.

OfflineProviderCertification aggregates explicitly required probes: passed, failed,
incomplete or unsupported. Missing probes, cancellation and unexpected infrastructure
errors are incomplete, assertions/transcript mismatches fail, unsupported-only capability
remains unsupported. Partial coverage is not a pass. Receipt links use the real
DeclarativeAcquisitionReceipt IDs and do not create any production authority.
A deliberate drop-page, wrong-token or fabricated-close consumer is expected to fail.

## Reviewed replay

Do not capture credentials or commit raw provider responses. ReviewedResponseReplay accepts
only an explicit rights/review attestation and projects a narrowly allowlisted numeric OHLCV
shape; replaces symbol; discards all other fields. Unknown rights or unrecognized shapes
use a labeled synthetic substitute. This is not a general license decision engine or
general-purpose secret scanner. A human reviewer must verify provider agreement,
redistribution rights and the projection. No real recording is included.

## Validation and measurement

```sh
dotnet restore tests/Meridian.Tests/Meridian.Tests.csproj
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter 'FullyQualifiedName~Providers.Simulation|FullyQualifiedName~DeclarativeDailyBarConformanceTests|FullyQualifiedName~StooqDailyBarConformanceTests|FullyQualifiedName~DeclarativeConnectorEvidenceTests'
```

Run twice on the same revision (Linux and Windows where available). Compare scenario digests
and evidence outcomes, not ephemeral ports or wall-clock durations. Record TRX counts,
elapsed time, expected/detected defective implementations, and all required probes by
outcome. Compare median authoring minutes and nonfixture infrastructure lines across at
least three paired scenarios using existing scripted handlers and new simulation; report
sample sizes and the raw observations. Existing tests remain unchanged. No authoring-time
or reproducibility improvement has been empirically measured in the connector-only environment.

Outstanding: actual .NET execution and package graph validation; expand real gateway
and corporate-action adapter coverage, schema-drift and conflicting-observation negative
cases on all four provider families, point-in-time FRED/EDGAR and option contract fixtures
after overlapping PRs #4101/#4105/#4106/#4107 converge; receipt linkage across failure,
pagination and cancellation; independent reviewer-approved replay import for other shapes;
native transports and CI evidence. No production certification claim until supported by
executed tests and reviewed evidence.
