# Offline financial provider simulation and certification (OSS-01)

**Status:** implemented offline foundation. Exact-commit certification evidence is recorded in PR #4108 and its retained packets.
**Owner:** core-team. **Reviewed:** 2026-12-10.
**Inspected main baseline:** `f5ced7d68c2996014969b8a9883275ee6a0b4914`.
**Integrated main updates:** `23a5c7cde3b3d4f1c4a7e3b79fd70e0a5e04f6c0` (#4109, design-system documentation),
`0d325bf1b9d5a7d75c4b9ab5c01a2b5c74369435` (#4117, hook setup), and
`e6a5f794be583abea1ecffafd88c94f31b9f84e2` (#4128, setup continuity).
**Initial PR #4108 head:** `79eed5dce2a36b6765bf96fd320ce3ff1d17921e`.
These are inspection references; retained packets identify the exact revision they certify.

## Implementation boundary and ownership

OSS-01 adds bounded synthetic HTTP and WebSocket scenarios around existing Meridian adapters,
then checks their actual consumers and retained evidence. Production services still own parsing,
instrument identity, execution recovery, positions, accounting, reconciliation and authorization.
A transport response or a successful test method does not independently confer provider readiness.

| Component | Owner and role |
| --- | --- |
| Shared framework | `tests/Shared/ProviderSimulation/`; immutable scenario contracts, guarded transports, result contracts, report store and reviewed replay |
| Main provider host | `tests/Meridian.Tests/`; real adapters, cross-source reconciliation, bank ingestion, corporate-action projection, streaming and aggregate reports |
| Second host | `tests/Meridian.Execution.Tests/`; real retained order recovery, OMS, portfolio and accounting handoff; SDK cash-evidence serialization |
| Provider implementations | Existing `src/Meridian.Infrastructure/Adapters/`; the framework does not replace parsers or create passing substitute adapters |
| Financial consumers | Existing Execution, Instruments, Backtesting, PortfolioRecords and shared workstation service boundaries |
| Authoring and repetition | `scripts/dev/provider-scenario.py` and `scripts/dev/run-provider-certification.py` |

Both test hosts import `tests/Shared/ProviderSimulation/ProviderSimulation.props`. Shared C# sources
compile into each owning test assembly; no new production library or runtime provider is introduced.
Existing provider conformance helpers, synthetic financial worlds and independent treasury oracles
remain useful for narrower semantic tests. The small `SyntheticBrokerageWorld` serializes coherent
cash/order/position fixtures; it is not another OMS or a replacement accounting engine.

```mermaid
flowchart LR
    A["Synthetic terms and scenarios"] --> B["Guarded local transport"]
    B --> C["Real provider adapter"]
    C --> D["Existing financial consumer"]
    D --> E["Scoped evidence and assertions"]
```

## Dependencies and transport controls

The central dependency is **WireMock.Net.Minimal 2.36.0**, privately referenced by both test hosts.
It supplies the HTTP server, request matchers and native WebSocket APIs used here. The full package's
unused GraphQL, protobuf, MIME and other plugins are unnecessary. The dependency remains test-only.
The related IdentityModel family is aligned to 8.23.0 for these two test hosts; the production default
remains 6.36.0. See [central versions](../../Directory.Packages.props) and
[upstream WireMock.NET](https://github.com/wiremock/WireMock.Net) / the
[pinned package](https://www.nuget.org/packages/WireMock.Net.Minimal/2.36.0).
WireMock.NET's Apache-2.0 license grants no rights to provider data.

Restore-input checkout attributes pin LF so raw SHA-256 fingerprints match under Linux and Windows
Git line-ending settings. Validated `build/nuget-locks/*/*.packages.lock.json` files preserve their
generated LF or CRLF bytes through staging and checkout, keeping retained manifest digests valid.
For these files, Git recognizes CRLF as a line ending while continuing to reject trailing spaces,
blank lines at EOF and spaces before tabs. Existing archived evidence retains its byte policy.
This does not normalize hashes or relax candidate adoption: an older CRLF-input candidate still
fails the exact-byte comparison. Generate fresh candidates on each native OS/RID after publishing
the checkout policy; do not rewrite candidate manifests to make them match another checkout.

`ProviderScenario` states an ID, version, exact host, seed, UTC clock and ordered `SimulationStep`
list. Steps carry HTTP method/path, status/body, exact query and header expectations, an optional
JSON request subset, response headers, bounded delay, Retry-After and explicit clock advancement.
`Serialize`, `Parse`, `Snapshot` and `Digest` provide bounded authoring and immutable execution input.
Dictionary ordering is canonicalized; changed seeds, clocks or payloads change scenario identity.

The HTTP contract limits a scenario to 64 exchanges, a 4 MB serialized document, 1 MB per response
body, 3 MB of response bodies in total, bounded field dictionaries and at most one second per delay.
Unknown JSON members, duplicate JSON properties, invalid faults and ambiguous header declarations
are rejected before hosting. The exact source code is the authority for these limits.

Each server binds to loopback with its administration interface and static mapping discovery off.
The handler permits only the named HTTPS origin on port 443, rejects credentials in URLs and admin
paths, rewrites requests to its own loopback port, and disables redirects, proxies and cookies.
Concurrent ordered requests, repeated expected query/authentication fields, unmatched exchanges and
extra requests prevent completion. Body buffering and the total request count are bounded.
Completion requires every expected response marker and no invalid attempt; a 2xx code alone cannot pass.

`TimeoutAfterResponse` consumes the successful server exchange before the client receives a timeout.
This reproduces uncertain acceptance without issuing another order. It remains distinct from caller
cancellation. `AdvanceClockTicks` advances the supplied fake clock explicitly; wall-clock delay does
not silently rewrite source timestamps. Adapters with no injectable clock retain their existing
retrieval-time behavior, which these tests must not relabel as deterministic source time.

`ProviderStreamSimulation` supplies bounded per-connection JSON scripts over WireMock's native
WebSocket support. Exact authentication/subscription messages, explicit disconnect barriers,
reconnect ordering and cancellation exercise the real Alpaca client and collectors. The limits are
8 connections, 32 exchanges per connection, 16 KiB per message and 1 MB of scripted JSON in total.
Binary/fragmented control requests and unapproved paths are refused. Native FIX is not integrated.

## Implemented scenario portfolio

The following rows describe implemented assertions and real code paths. Read the scoped retained
outcomes and their source revision before asserting `synthetic-verified`; live-provider compatibility
remains untested by this offline suite.

| Provider or consumer | Implemented scenario and independent expectation | Scope limit |
| --- | --- | --- |
| Alpaca historical | Multiple pages; raw basis; duplicate conflict and breaking field drift reject the acquisition | Synthetic REST bars, not live entitlement |
| Polygon historical | Split-adjusted OHLC remains distinct from raw accounting evidence | Does not acquire raw-price authority |
| Cross-source reconciliation | Real Alpaca and Polygon parsers feed the application service; agreement, rounding, 3% conflict, one missing session and a shared calendar gap | Equal prices cannot erase missing sessions or different/unknown price bases |
| Alpaca options | Trading contract pagination plus data snapshots; USD4 per share × 100 shares = USD400 premium; open interest 42, session volume 170 rather than last trade size 3 | Positive scope is the supplied standard contract |
| Alpaca option admission | The negative-control probes verify rejection of adjusted or missing multipliers, missing style and wrong native expiration | Positive scope remains the supplied standard contract |
| Polygon options | Native identity/expiry/multiplier and separate delayed underlying evidence; schema/conflicting quote refusal | Extra cash deliverables, adjusted roots and absent multipliers refuse before market mapping |
| FRED | Percent fixing 5.12345, missing marker exclusion and retained vintage; malformed schema, conflicting values and future-vintage refusal | Full revision-history replay is not claimed |
| EDGAR | Three actual discovery endpoints; admission probes verify rejection of the wrong issuer and malformed company facts | Amended-filing historical-as-of coverage is outstanding |
| OpenFIGI | Actual mapping endpoint retains two bond candidates and removes the equity candidate | Ambiguity remains unresolved; no equity default or automatic identity approval |
| Alpaca brokerage | Acceptance timeout/uncertain status recovery uses the original client identity; partial fill and cancellation preserve cumulative quantity 4 | Real paper-shaped HTTP, with no external order submission |
| Execution host | Real file recovery store is reopened; gateway → reconciliation → OMS → portfolio sees duplicate cumulative observations | One position effect and one accounting handoff; no posted-book journal claim |
| Margin availability | Missing/invalid cash leaves margin debit unknown; explicit zero remains zero; a USD125 debit is retained | Margin case has securities400, cash−125 and equity275; unavailable input is never inferred zero |
| Plaid balances | Actual client and workstation service persist USD100 and EUR50 separately; zero current balance is valid | Missing current/currency, available-only, omitted/duplicate account and currency mismatch refuse before writes |
| Plaid transactions | Two pages retain a USD25 transfer and USD25 reversal as separate −25/+25 events; net USD effect is zero | Actual connector/account files reopen; failed later pages retain no partial transaction population or advanced cursor |
| Alpaca corporate actions | Multi-page dividend/split observations stay review-only; interrupted history is withheld | Observations do not grant approval or posting authority |
| Bond redemption | Provider rate/evidence plus explicitly reviewed USD terms feed the real projection service: cash100, carrying relief98, gain2, quantity100 | A projection, not a posted journal; denomination is supplied by reviewed terms |
| Preferred suspension | Actual preferred schedule → simulated portfolio → USD-bound simulation ledger; 100 shares at USD25; two distributions of USD37.50 | Reviewed fixed noncumulative terms only; no provider dividend-coverage or arrears claim |
| Declarative connector | Actual runtime, connector revision and sealed complete/rejected acquisition receipts | Retained connector revision and receipt bytes are required artifacts |
| Admission negative controls | The named EDGAR and Alpaca reports are `Passed` when every invalid input is refused | The reports establish rejection behavior within the tested synthetic scope |
| Independent treasury fixture | Existing financial world/oracle expects principal1,000,000 and coupon receipts57,000 | Financial contract evidence, not additional provider integration |

Preferred suspension is inclusive of May 15 through August 15. The February and November payments
leave cash USD7,575, dividend income USD75, shares100 and basisUSD2,500. This checks the existing
consumer under declared synthetic terms; issuer declarations and cumulative unpaid entitlements
require separate authoritative evidence.

Scenario clocks are declared fixture anchors, separate from run start/end times. Examples include
March2 15:30Z for brokerage, March3 15:30Z for the transfer reversal, August25 noon for redemption,
November5 15:31Z for Alpaca options and December9 15:31Z for Polygon options. The aggregate scope
uses the latest referenced scenario anchor; individual references retain their own clocks, seeds,
revisions and digests. This is not a common financial as-of or a claim that every adapter clock is
injected. Streaming uses an explicit March2 14:31Z fixture anchor after its last source trade;
the treasury scope uses its world's January1 2027 analysis start, with future cash flows remaining
contractual projections. A common referenced seed is retained at scope level; mixed worlds keep the
catalog seed zero and use per-scenario seeds as authority. Generated historical worlds explicitly
propagate their actual generator seed 421 into their scenario metadata.

## Capability status matrix

“Independently verified” below means synthetic assertions checked against independently stated
financial expectations or existing independent oracles. It does not mean independent human review,
live provider validation or operational approval. The exact packet and test revision remain the
source of execution evidence.

| Capability | Status | Boundary of the evidence |
| --- | --- | --- |
| Historical HTTP acquisition and cross-provider comparisons | Implemented and independently verified | Actual parsers; exact pagination, conflicting prices, missing sessions and price-basis refusal |
| Standard option units and contractual treasury cash flows | Implemented and independently verified | Explicit standard contracts and separate numeric oracles; no adjusted-option valuation claim |
| Brokerage recovery, margin evidence and bank persistence | Implemented and independently verified | Synthetic HTTP plus actual consumers; restart/repeated-fill behavior, currencies and admission before writes |
| Corporate-action and preferred financial effects | Implemented and independently verified | Reviewed redemption projection and noncumulative schedule/portfolio/ledger consumer; not posted-book approval |
| Native WebSocket simulation | Implemented with limited verification | Actual Alpaca authentication, subscription, duplicate, reconnect and cancellation paths; no long-running soak or network-wide fault claim |
| Versioned authoring, report retention and reviewed replay admission | Implemented with limited verification | Bounded formats and integrity controls; exact-commit CLI repetition and current hosted evidence are recorded in the PR |
| EDGAR and Alpaca option admission integrity | Partially implemented | Detected defects stay failed negative controls; owning provider batches remain open |
| Point-in-time research across full histories | Partially implemented | FRED vintage/future-vintage boundaries; no complete EDGAR amendment or FRED initial-release history |
| Accounting from execution to posted journals and trial balance | Partially implemented | One accounting handoff and separate projections; full governed posting is not certified |
| Native FIX and gRPC simulation | Unsupported | No integrated transport certification |
| Additional custody/financing providers and operator scenario UI | Not evaluated | No implementation/readiness claim from the representative roster |
| Live provider entitlements, production compatibility and native Windows runtime behavior | Not evaluated | Offline tests and native restore profiles cannot establish these properties |

## Three narrow production corrections

1. **Alpaca margin evidence:** optional `AccountInfo.CashEvidenceComplete` distinguishes valid cash
   from the legacy numeric fallback. Portfolio `MarginBalance` and account `MarginLoan` stay null
   when cash is missing or malformed. Legacy serialization omits an absent flag; true/false round-trip.
2. **Plaid balance admission:** currency is no longer fabricated as USD. Before writes, each linked
   external account needs exactly one current balance, an accessible matching account/entity and
   the retained base currency. Available funds cannot substitute for current cash. This admission
   check does not make later unrelated storage failures transactional.
3. **Historical comparability:** cross-source reconciliation refuses missing/undefined or mismatched
   price bases before computing price differences. Matching numbers cannot close those evidence gaps.

These changes update existing authority boundaries and their source READMEs. They do not promote
provider registry readiness, add live trading, or merge fixes from the overlapping provider PRs.

## Scoped certification and durable exports

`CertificationRequirement` records mandatory and applicable status separately from each result.
The eight outcomes remain distinct:

| Outcome | Meaning |
| --- | --- |
| Passed | Every applicable mandatory requirement in the named scope has passing evidence |
| Failed | An asserted contract or negative control exposes an actual mismatch |
| Incomplete | Evidence is partial, ambiguous, missing or insufficient for the declared scope |
| Unsupported | The assessed capability has no implemented support, such as native FIX |
| NotApplicable | The requirement explicitly does not apply to this scope |
| Cancelled | Caller cancellation interrupted execution |
| InfrastructureFailure | Execution or evidence infrastructure failed |
| NotEvaluated | A required probe was absent or supplied no certification evidence |

An omitted mandatory test, no captured result, duplicate evidence, cancellation or infrastructure
failure cannot become a pass. `RunTestAsync` requires exactly one typed evidence submission.
`Check` binds a real HTTP transcript; `CheckGroup` binds a sorted composite of two to eight distinct
scenario references. Alpaca's data/trading origins and cross-provider comparisons retain both
transcripts rather than certifying only the first origin. `CheckIndependent` identifies explicitly
separate financial-oracle evidence with expected/actual digests.

`CertificationScope` binds provider implementation, exact adapter checkout SHA, optional connector
revision, source schema, feed, framework/catalog versions, environment, clock/seed, evidence kind,
dependency versions and optional validity bound. Each operational scope names its actual tested
feed or consumer context, such as IEX/raw, indicative option snapshots with paper contract data,
or Plaid sandbox; offline provenance is recorded separately in `EvidenceKind`. WireMock version and
build metadata come from the loaded assembly's informational version, so stale restored assets
cannot be relabeled with a hardcoded configured version. A changed scope requires another run.
Offline reports accept synthetic or reviewed replay evidence, never live-connectivity certification.

`CertificationReportStore.Write`, `ReadVerified` and `WriteArtifact` export schema-v2 JSON packets.
`ResultDigest` covers stable normalized scope and outcomes plus source revision. UTC start/end and
measured elapsed/per-probe durations are stored separately in `Execution`; full packet hashes can
therefore differ across runs while the stable result digest repeats. Neither hash is a signature.
Reads check bounded size, duplicate/unknown fields, required constructor fields, enum values, roster,
computed outcome, scope, content hashes and referenced artifacts. Receipt/connector identities must
resolve to their retained `evidence/<digest>.json` artifacts; their existing seals are validated by
the acquiring test before export. Packets omit raw requests, credentials and exception messages.

The aggregate separates `CapabilityCertification`, `NegativeControl` and `TransportAssessment`.
Supported capability failures fail the aggregate test. The EDGAR and Alpaca negative controls
pass when their adapters reject the invalid inputs. The repeat runner requires both controls and
every probe in their retained evidence to pass. Unsupported FIX is retained as
an assessment; it neither masks a supported failure nor implies the entire provider is certified.

## Developer workflow and reproduction

Use the normal repository restore and workstation asset preparation first. The authoring CLI can
list templates, make a new copy without overwriting a file, and verify a retained result:

```sh
python scripts/dev/provider-scenario.py list
python scripts/dev/provider-scenario.py new --template alpaca-daily.v1 --id synthetic-price-pages --seed 421 --output tests/fixtures/provider-simulation/synthetic-price-pages.v1.json
python scripts/dev/provider-scenario.py inspect artifacts/oss01/run-1/<packet-digest>.json
```

A template is not a registered test or a passing certificate. State the financial inputs and
independent expectations, load it with `ProviderScenario.Parse`, exercise the real adapter/consumer,
assert unavailable versus zero and incomplete versus complete, and submit one evidence result.
Add the exact capability requirements to the aggregate. Intentionally changed contracts need a new
scenario version. Use bounded cancellation and deterministic cleanup for servers and temporary stores.

After committing the exact intended source and preparing dependencies:

```sh
python scripts/dev/run-provider-certification.py --output artifacts/oss01
python scripts/dev/run-provider-certification.py --output artifacts/oss01-reproduced --reproduce artifacts/oss01/run-1/<packet-digest>.json
```

The runner refuses tracked changes and untracked source inputs, identifies the offending paths in
its error, always builds both test hosts, and
then runs each suite two to five times. The old runner-level `--no-build` option was removed because
stale binaries must not inherit the current HEAD's identity. Internal test invocations reuse only
the binaries just built. `--configuration` selects Debug/Release; `--repeats` defaults to two.
The execution-host filter retains two OMS recovery cases and three cash-evidence serialization
cases as TRX evidence; this host does not emit a separate capability packet. The output records
actual TRX counts, suite execution, stable digests, paired measurements and reproduction results. `--reproduce` verifies the packet's exact source revision before rerunning.
Each run must retain 24 packets with their declared purposes. The roster includes
16 supported capabilities, two negative controls, five request-plan assessments
and one native transport assessment. Missing, duplicated or reclassified
packets fail verification. The stricter `--require-certified` mode also
requires all assessed non-control capabilities to pass.

### Request-plan assessments

Each run includes five `TransportAssessment` packets with the suffix
`-request-plan-v1`. Open `requestPlans` in the runner summary to see each
control and its outcome. Use the per-run packet for the reason code and the
digest of the observations. Reproduction requires the same build mode.

| Fixture | Request and admission checks |
| --- | --- |
| IBKR | One adjusted stock session, empty end time, present-anchored duration, 42-hour intraday cursor, socket budget and overfetch clipping |
| OpenFIGI | Anonymous 10 and 11 jobs, keyed 101 jobs, ordered US equity mappings, swapped response tickers |
| Alpha Vantage | Daily adjusted full history, date clipping, adjusted close and reported quantity, wrong-symbol response |
| Twelve Data | Qualified equity, 5,001 calendar dates with one overlapping boundary, split adjustment, fractional quantity and changed venue |
| FRED | Typed SOFR fixing, native percent, vintage and observation bounds, truncated population and future revision |

The twelve controls cover endpoint and measurement, instrument class,
credential and entitlement, parameters, date bounds, credential-dependent
batch limits, pre-dispatch budget, economic basis, cursor progress,
cancellation and partial results, response identity, and durable evidence.
Only OpenFIGI batches identifiers. Date windows and economic basis do not
apply to that mapping call. All applicable controls are mandatory.

The HTTP cases use explicit synthetic credentials and the guarded simulator.
Oversized anonymous mapping requests are stopped before forwarding. A
matched request cannot establish live entitlement. A request-bound series or
socket ID alone cannot establish an independent response identity. Those
limits remain visible as `NotEvaluated`. The three price-bar cases write and
reopen synthetic JSONL market events. This verifies that storage handoff
only. Mapping and fixing retention remains unverified.

The endpoint probe includes the time for the shared acquisition. The other
probes evaluate that same observation. The retained scenario artifact
contains fixture and observation digests with the adapter revision and feed.
It excludes request URLs, keys, headers and raw responses. A broken fixture
retains failure evidence and cannot confer partial credit.

The runner's ordinary success means that the required suites executed and
the retained results reproduced. It can coexist with failed assessments.
This branch still records known OpenFIGI batch and identity failures.
The Alpha Vantage wrong-symbol probe requires an explicit provider error.

### Alpha Vantage daily admission

The [daily adjusted endpoint](https://www.alphavantage.co/documentation/#dailyadj)
is a premium service. A quote probe cannot establish daily entitlement.
Meridian requests full history and checks HTTP completeness, unique JSON keys,
the echoed symbol and full output size. When supplied, the series description
must identify the adjusted daily series and the refresh date must equal the
latest session. The symbol alone does not establish exchange or asset class.

Every row must have a valid session date, coherent positive OHLC, positive
adjusted close and split coefficient, and a nonnegative dividend. Raw volume
must be a nonnegative whole quantity when supplied. Missing or null volume
remains unavailable. Cumulative adjusted close divided by raw close scales
prices. The daily split event does not rescale reported volume.

A malformed row anywhere in the response rejects the acquisition, including
rows outside the requested dates. Provider errors, partial responses and
empty source histories fail explicitly. A valid history can return an empty
inclusive date slice. Full output metadata cannot prove every expected
trading session was present. Calendar completeness requires separate evidence.

### FRED fixed-income admission

Both typed paths request [series metadata](https://fred.stlouisfed.org/docs/api/fred/series.html)
and [native observations](https://fred.stlouisfed.org/docs/api/fred/series_observations.html)
for the same real-time day. Latest rates use the St. Louis calendar day
at dispatch. Reviewed bond imports use the supplied vintage. Each endpoint
and each retry consumes its own request slot. Callers should budget two
requests for a successful single-page intake.

Metadata identifies the series and native units. Recognized USD benchmarks
also require the expected frequency and seasonal convention. Only listed
Treasury maturities receive yield classification. A reviewed binding cannot
turn one of those yields into a contractual fixing. A series name alone
does not establish the contractual index, which still requires review.

The adapter checks observation dates, vintage intervals, untransformed levels,
ordering, counts and page boundaries. Only the literal `.` marks missing data.
Zero and negative fixings survive. Excess decimal precision rejects the whole
response. FRED real-time bounds establish day-level evidence only. They do
not establish a publication instant or the first release of a revision.

Bond intake retains metadata and the single observation response separately
under the tenant and company. The receipt includes both hashes and references.
Existing observation hashes and replay rules stay unchanged. A multi-page
bond response is refused because that receipt describes one observation page.
The provider-only offline probe cannot prove durable storage or independently
identify a page that omits its series ID. The intake tests cover local retention.

For the offline IBKR socket build, restore both test hosts with
`-p:EnableIbApiSmoke=true` and run the following on a clean checkout.

```sh
python scripts/dev/run-provider-certification.py --ibapi-smoke --output artifacts/oss01-smoke
```

Without the smoke build the IBKR window and cursor checks still execute.
Socket-dependent checks report `Unsupported`. Neither mode connects to a
broker or requires live credentials.

## Reviewed replay, measurements and integration evidence

`ReviewedResponseReplay` accepts narrowly allowlisted daily bars, option quotes, economic rates and
corporate dividends. Approval metadata must establish authorized capture, sanitization review,
redistribution and derived-value rights, format/schema, capture date and unexpired review scope.
Missing rights, private account/order formats, invalid shapes or unknown fields cannot be treated as
permission. Numeric projection discards unrelated identity; review/license references are hashed.
`ImportSequence` admits up to 64 bounded frames under one reviewed scope; one rejected frame makes
the whole sequence use validated synthetic substitutes. No real vendor recordings are committed.
This helper is neither a legal decision engine nor a general secret scanner.

The paired benchmark runs the same Alpaca adapter with identical-page, conflicting-duplicate and
schema-drift scenarios through `ScriptedProviderTransport` and WireMock. Both execution orderings
are repeated, yielding twelve measured samples per benchmark run. Compare observed outcomes and
request counts, scenario digests, median execution time and repeat stability. The marked nonblank
source-line count is only an authoring-code proxy: shared framework, fixtures and assertions are
excluded. Human authoring time is unmeasured; no development-speed or throughput improvement is
claimed without actual measurements. Preserve the emitted `paired-transport-metrics.json`.

The existing Meridian CI .NET lane supplies the certification output directory and checkout SHA.
After the normal tests and complete-roster check pass, the same job selects exactly one passed
`edgar-admission-known-defects-v1` negative-control packet and invokes the runner with `--repeats 2`
and `--reproduce` for that packet. A missing, duplicate or reclassified baseline fails the step.
The runner retains its two mandatory Release host builds; the lane has already built those roots,
so these normally reuse incremental outputs, but their cost is not assumed to be zero. Its clean
source checks still apply. The two focused suite repetitions verify stable result digests, the
requested result and 24 paired benchmark samples without changing the normal roster's evidence.

Repeat reports, referenced artifacts, TRX files, metrics and `summary.json` live under
`artifacts/provider-certification/repeated/`; the runner log is retained with the build logs.
The existing `meridian-ci-dotnet-<run>-<attempt>` artifact includes these outputs and the original
lane evidence for **14 days**. For PRs, the recorded checkout SHA is the tested merge commit.
See [the workflow](../../.github/workflows/meridian-ci.yml).
Hosted required checks remain the integration authority; test discovery or local compilation does
not substitute for a passing required run. Governance files are subject to the repository's review.

## Validation state, overlaps and remaining work

Validation of the refined C# sources at `aa2e331e75688f3b1d84415c856673f60dc347a0` on
2026-12-10 compiled both test hosts with their normal analyzers enabled. The complete focused
main-host run passed **396 tests**, and the execution-host run passed **5 tests**,
with zero failures or skips in either run. The main run includes the 19-scope aggregate: 16 supported
capabilities, two deliberately failing known-defect reports and one unsupported FIX assessment.
The final scope-metadata regressions are included. Exact-commit repeat/reproduction outcomes and
current hosted CI status are recorded in PR #4108 rather than inferred from an earlier working tree.

The clean `6f292cb73f008536b5c86924e3a071d588076e81` checkout completed two certification runs
with **144 passing filtered tests, 19 packets and 61 probes per run**. Stable result digests and
paired outcomes matched. A second invocation explicitly reproduced its retained failed EDGAR
packet across two more runs. The six expected defect probes remain failed and FIX unsupported;
`allAssessedCapabilitiesPassed` is false. Later commits require their own source-bound evidence.

Python runner validation passed **15 tests**. NuGet signature verification passed for the pinned
WireMock package, and both restored test projects reported no vulnerable dependencies in their
transitive package audits. Dependency Lock Candidates run **48677518850** generated and verified
67 projects each for `linux-portable` on Linux and `windows-portable`, `win-x64` and `win-arm64`
on Windows with SDK 10.0.405. All four candidates were adopted after their **83 raw input hashes**
matched exactly. Three Linux launcher/setup locks differ from the earlier local SDK 10.0.100
candidate; the other 64, including both provider test hosts, are byte-identical. The retained
profiles record their actual generating SDK. Native Windows restore checks for the stated RIDs
do not establish Windows ARM runtime behavior. The byte-preservation and
cleanup-policy suite passed **31 tests**. Earlier interrupted checks are excluded from these counts.

PR #4108 declares overlap with #4107 (EDGAR), #4106 (FRED), #4105 (Alpaca options), and the adjacent
work recorded under #4101, #4094, #4093, #4083, #4058 and #4082. Those branches are not merged into
this work. Recheck open overlaps and final-head validation before publication; registry evidence
updates must not silently promote provider support. Use the repository's reviewed lock adoption
and `python build/python/cli/buildctl.py regen --fix` workflows for generated evidence.

Outstanding scope includes amended EDGAR filings and full historical-as-of research replay;
Alpaca adjusted deliverables/native identity and source-observation integrity; native FIX; broader
strategy/backtest integration; complete authorized posting through journals and trial balance;
and an operator scenario UI. Preferred suspension proves a reviewed consumer path only. The OMS
probe proves a single accounting handoff, and redemption proves a projection, not full posted-book
idempotency. Additional custody/financing providers and live integrations require their own real
boundaries and evidence. The current framework makes these gaps explicit rather than granting
support merely because a transport or fixture could represent them.
