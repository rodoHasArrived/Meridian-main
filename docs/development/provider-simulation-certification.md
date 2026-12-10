# Offline financial provider simulation and certification (OSS-01)

**Status:** candidate; final-head compilation, test execution, generated outputs and independent review pending.
**Owner:** core-team.
**Reviewed baseline:** f5ced7d68c2996014969b8a9883275ee6a0b4914 (2026-12-10).

Use existing provider conformance and SyntheticProviderTestHarness for network-free semantic and cancellation checks.
Use `ProviderSimulation` in `tests/Meridian.Tests/Infrastructure/Providers/Simulation/` for HTTP-level
request order, pagination, query/header/JSON-body matching, status codes, delays and state transitions.
It is test-only. Each scenario gets a new loopback server; guarded HTTPS vendor origins are rewritten
to loopback, with no proxies or redirects, and only synthetic credentials. The response step marker,
ordered attempts and matched response count establish completion. No production wiring is changed.

## Dependency and transport boundary

WireMock.Net 2.36.0 (Apache-2.0) is centrally pinned and privately referenced by Meridian.Tests.
Upstream: https://github.com/wiremock/WireMock.Net and https://www.nuget.org/packages/WireMock.Net/2.36.0.
Its IdentityModel dependency floor is 8.23.0; the test-host-specific central property keeps the
related family aligned without upgrading the production 6.36.0 pins. Initial CI reported NU1109;
the subsequent Linux portable lock candidate completed successfully. Other profiles and final-head
restore/build/test checks must be verified. No license is conferred on vendor data by the library.

Native WebSocket, FIX, TLS, gRPC and other non-HTTP capabilities are not certified by this HTTP
harness. Do not enable recording proxies or administration endpoints. All examples are synthetic.

## Scenario and probe authoring

Define a stable scenario ID, revision, exact host and ordered SimulationStep list. Each step may
specify method/path, status/body, exact query/header, JSON subset, delay and Retry-After.
Use existing financial generators and independent contractual oracles for expected values.
A wrong or missing page, incorrect request, extra request, or fabricated observation must fail.
Increment the revision on intentional contract changes. The digest identifies the fixture inputs.

The candidate suite covers real Alpaca historical, brokerage and corporate-action adapters;
Polygon historical and option contract snapshots; FRED vintage-bound rate admission;
EDGAR discovery, issuer identity and malformed schema; and declarative connector receipts.
Brokerage requests are synthetic paper-shaped HTTP only and do not submit real orders.
The fixed-income check reuses the independent treasury oracle (face 1,000,000; coupons 57,000).
Provider contract failures in EDGAR are reported explicitly; Batch O owns its production fixes.

## Durable certification

AggregateProviderCertificationTests executes the required roster. Passed, Failed, Incomplete and
Unsupported are distinct. Missing probes, interruption and execution errors cannot pass.
Assertions, scenario digests and actual sealed acquisition receipt identifiers are retained where
available. Reports are content-addressed JSON, with exact checkout SHA, sorted probe identities,
and no raw requests, responses or exception messages. Their digest is not a signature.
The existing Meridian CI .NET lane retains certification and benchmark output as evidence;
a green test run does not establish that every provider capability certified. Inspect the packet.

## Reviewed replay

Only narrowly allowlisted numeric OHLCV, option quote, economic rate and corporate dividend
projections may be imported with an explicit reviewer-approved format, expiry, redistribution and
derived-data rights. Unknown rights, invalid shape, duplicate fields, expiry, unsupported formats
or private account/order recordings use a labeled synthetic substitute. Original identity is
replaced; unapproved fields are discarded; approval references are hashed.
No real vendor recordings are included. Humans must verify license evidence and scope.

## Validation and benchmark

Prerequisite: normal reviewed dependency restore and workstation asset preparation.

```sh
python scripts/dev/run-provider-certification.py --output artifacts/oss01-repeat
```

The runner builds with no restore, executes the focused test filter at least twice, records actual
TRX counts, elapsed time, paired samples and content digests, and compares reproducible outcomes.
Use `--no-build` only for an already built exact checkout. Use `--require-certified` to reject
anything other than complete certification; EDGAR and unsupported transports currently prevent
an all-capability pass.

Three matched Alpaca scenarios (identical page, conflicting duplicate, schema drift) exercise the
same adapter via both ScriptedProviderTransport and WireMock. Two repetitions alternate order.
The marked, nonblank, noncomment helper lines in the committed benchmark source are 20 versus 8
(60% fewer in this narrow authoring proxy); shared fixture and assertion code are excluded.
This is not measured human authoring time or a throughput claim. Actual paired timings, failure
detection results and repeated report hashes must come from execution.

Regenerate documentation via the repository-owned command, not manual edits of generated outputs:

```sh
python build/python/cli/buildctl.py regen --fix
```

Generate/verify the native lock profiles via the existing Dependency Lock Candidates workflow
(linux-portable, windows-portable, win-x64, win-arm64). Adopt only reviewed, verified candidates
using the existing dependency-locks.py adoption process. Registry source evidence has been updated
without changing provider readiness. Final generated registry files and native lock adoption
remain outstanding until actual generation and review.

Do not merge without independent review and separate authorization. No production financial
authority, live provider connections, real orders or credentials are authorized by these tests.
