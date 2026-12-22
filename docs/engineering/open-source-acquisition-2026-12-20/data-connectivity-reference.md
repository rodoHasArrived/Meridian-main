# Open-source acquisition: data, connectivity, calendars and interchange

**Assessment date:** 2026-12-20 (America/Phoenix).
**Meridian baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`.
**Scope:** independent passes D, E, M and Q; related S, R and T findings.
**Status:** research and prioritization. This lane incorporates no upstream source, adds no runtime dependency and changes no financial behavior.

The machine-readable [candidate register](data-candidates.json) contains 24 distinct components across 20 repositories. The [opportunity portfolio](data-opportunities.json) contains 17 proposals with implementation scope, competing simpler alternatives, acceptance tests and subjective weighted scores. Every candidate includes an immutable inspected commit, source locations, license evidence, Meridian source references and explicitly unmeasured effort estimates.

## Executive findings

Meridian already has substantial relevant capability. Its native FRED acquisition retains bounded as-of evidence; its New York Fed provider preserves publisher percentages and revision information; its EDGAR adapter handles company facts and basic N-PORT/13F holdings; its OpenFIGI client handles lookup and batching. Native Skender indicators, QuickFIX/n read-only drop copy, a bounded OFX importer and an optional exchange-calendar differential script also exist. Reintroducing these as new acquisitions would duplicate working foundations. The most useful additions are richer structured filing interpretation, international calendar snapshots, SDMX macroeconomic dimensions, ECB non-FX curves and targeted independent verification.

The most consequential licensing finding is that the **current inspected StockSharp source is not generally open source**. Its license directs use to a proprietary EULA; the current component is rejected for incorporation without independently established rights. Conversely, current OpenBB v5-era source carries Apache-2.0, following an organizational and licensing transition. Historical AGPL releases remain governed by their own license; a repository rename is not permission to relicense historical code. See the exact [StockSharp license](https://github.com/StockSharp/StockSharp/blob/085fc220d6578aef47a3c77350499b547d3c1db8/LICENSE) and [OpenBB license](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/LICENSE).

A high-value connectivity extension is available inside the existing QuickFIX/n adapter: configure and validate the library's authenticated stream support instead of writing transport security. This is a proposal for an independently reviewed security-sensitive batch, not a claim that the inspected upstream head and Meridian's pinned 1.14.1 have identical APIs. It does not justify adding live order routing.

## Evidence method and limits

The investigation read current Meridian source and package pins, then upstream repository metadata, immutable commit identifiers, relevant implementations, licenses, package manifests and selected test source. Paths and commits are recorded in the JSON register. Upstream test files demonstrate intended contracts and useful fixtures; they were **not executed** here. No live market-data API, bank, broker, exchange session or financial account was used.

The upstream snapshot is a source inspection, not a release recommendation. Some projects' latest source differs materially from Meridian's existing package. Repository activity dates indicate changes, not support commitments. The review did not establish complete transitive SBOMs, publish-package/source equivalence, vulnerability clearance, provider data redistribution rights, or performance claims. Those are explicit adoption gates for later implementation.

Baseline claims below refer to code at the stated Meridian SHA, rather than roadmap or PR descriptions. Relevant open PRs supplied by the parent review concerned Polygon reference review (#4383) and round-lot backfill (#4480); this lane avoids that scope. Absence claims are limited to the inspected adapter, contract, package and test paths.

## Baseline capabilities and gaps

| Meridian evidence | Current behavior | Acquisition implication |
|---|---|---|
| [Provider module](../../../src/Meridian.ProviderSdk/IProviderModule.cs), [calendar contract](../../../src/Meridian.ProviderSdk/ITradingCalendarProvider.cs) | Existing modules, capability discovery and provider calendar provenance | Extend the existing contracts; a universal new integration framework is not justified |
| [FRED as-of snapshot](../../../src/Meridian.Infrastructure/Adapters/Fred/FredHistoricalDataProvider.AsOfSnapshot.cs) | Bounded pagination, malformed/conflicting data rejection and retained raw evidence | Keep native acquisition; add release discovery or independent vintage comparisons |
| [New York Fed reference rates](../../../src/Meridian.Infrastructure/Adapters/NewYorkFed/NewYorkFedReferenceRateProvider.cs) | Explicit publisher percent unit, exact decimal raw value, revision transformation and duplicate/type checks | Prefer native primary source over a lossy upstream normalization |
| [ECB reference FX](../../../src/Meridian.Infrastructure/Adapters/Ecb/EcbReferenceFxSource.cs) | Bounded EUR reference-rate CSV acquisition | ECB term curves are a genuine adjacent capability gap |
| [EDGAR provider](../../../src/Meridian.Infrastructure/Adapters/Edgar/EdgarReferenceDataProvider.cs), [document parser](../../../src/Meridian.Infrastructure/Adapters/Edgar/EdgarSecurityDocumentParser.cs) | CIK/ticker/submissions/company facts and basic N-PORT/13F holdings | Acquire derivative legs, counterparty and lending detail rather than another filing downloader |
| [OpenFIGI client](../../../src/Meridian.Infrastructure/Adapters/OpenFigi/OpenFigiClient.cs) | Native lookup, batching, rate limits and credentials | Official examples are reference material, not a superior production client |
| [Technical indicator service](../../../src/Meridian.Instruments/Indicators/TechnicalIndicatorService.cs) | Skender 2.7.4 supports the existing indicator set | Consider independent comparison and measured incremental-state migration |
| [FIX adapter](../../../src/Meridian.Connectivity.Fix/README.md) | QuickFIX/n 1.14.1, read-only execution reports, exact-decimal admission, duplicate/correction handling, journal replay | Extend authenticated transport and diagnostics; do not rebuild session recovery |
| [IB brokerage gateway](../../../src/Meridian.Infrastructure/Adapters/InteractiveBrokers/IBBrokerageGateway.cs) | Native account-scoped gateway and recovery | Use another client's synthetic protocol fixtures for conformance, not a second primary gateway |
| [OFX parser](../../../src/Meridian.FinancialOperations/Reconciliation/Connectors/Ofx/OfxDocumentParser.cs) | Bounded OFX SGML/XML parsing and mapping | LibOFX can inform independent verification only after licensing review |
| [Exchange-calendar differential](../../../build/scripts/verification/exchange-calendar-differential.py), [its tests](../../../tests/scripts/test_exchange_calendar_differential.py) | Optional pinned exchange_calendars 4.13.4 XNYS comparison, bounded HTTP/output/time and explicit mismatch outcomes | International snapshots and retained comparison receipts are new; first-time XNYS verification is not |

Existing native package presence is verified in [Directory.Packages.props](../../../Directory.Packages.props). It includes QLNet, Math.NET, DuckDB.NET, Arrow and FsCheck as well as the components above; those foundations must not be counted as newly acquired by this investigation.

## Pass D — Financial data provider acquisition

### OpenBB/OpenBQ: component acquisition, not platform replacement

The exact inspected OpenBB commit is `97d575ea360144bafb71e986040f27f9df5d6cef`. Its core Fetcher separates query transformation, retrieval and result transformation, making individual provider behavior inspectable. This architecture is useful for comparing contracts, but Meridian already has a provider module/SDK and should not embed a second provider platform merely for capability discovery. [Fetcher source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/core/openbb_core/provider/abstract/fetcher.py)

The official [v5 release record](https://github.com/openbq-org/OpenBB/releases/tag/v5.0.0) identifies the Apache-2.0 transition; the [OpenBQ transition announcement](https://openbq.org/news/a-new-home-for-openbb-projects.html) describes the new stewardship. The inspected core manifest is 2.0.1, ECB/FRED/FederalReserve provider manifests are 2.0.0, and IMF is 3.0.0. These component versions are separate from the aggregate platform release. Package provenance, exact lock resolution and license notices still need verification for an actual distribution.

**ECB yield curves (DATA-02)** are a credible acquisition. The fetcher constructs ECB YC keys, handles spot/instantaneous-forward/par curve selection, maps maturity labels and normalizes yields. The implementation also makes financial choices that Meridian must expose: duplicate date/maturity observations collapse with last-write-wins; an as-of selection can return an earlier available date; percent values become binary-float fractions after division by 100. A wrapper that sees only final normalized output cannot independently detect discarded conflicts. Admission therefore needs retained raw rows and validation before that transformation, or an explicitly modified upstream component with recorded provenance. Current Meridian ECB code handles FX, making this an actual coverage expansion. [source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/ecb/openbb_ecb/models/yield_curve.py) [upstream tests](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/ecb/tests/test_yield_curve_model.py)

**IMF panels (DATA-03)** offer more development acceleration than writing repeated endpoint-specific CSV parsers. The inspected model constructs SDMX keys and validates country/dataflow dimensions. A useful Meridian output must preserve the complete dimension tuple, observation status, frequency, unit multiplier and data-structure version. A period label is not a publication timestamp; missing status must not become zero. The reusable Python SDMX client (DATA-13) supplies information models, source adapters and DSD key validation. Combining both packages should be justified by an implemented need, not assumed necessary. [source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/imf/openbb_imf/models/economic_indicators.py) [source](https://github.com/khaeru/sdmx/blob/beaac45bd1e8ad15fb4525d3373d3bacbb3dece0/sdmx/client.py)

**FRED release-table discovery (DATA-05)** can improve navigation of releases and their hierarchy. Selected series should still enter Meridian's existing native bounded as-of workflow. The inspected OpenBB series code uses metadata/observation calls and a rate limiter, but replacement would discard already implemented admission/reproducibility behavior without an identified gain. The smaller alternative is native release-id filtering for a handful of known releases. [source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/fred/openbb_fred/models/release_table.py) [source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/fred/openbb_fred/models/series.py)

**Federal Reserve SOFR (DATA-04)** is useful as a normalization comparator, not the primary implementation. Its transformation removes type, footnote and revision fields and converts rate percentages to float fractions. Meridian already retains revision information and publisher units. A cross-source comparison must align date, measure type, unit and revision before declaring equivalence; equal final numbers alone do not establish equal financial evidence. [source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/federal_reserve/openbb_federal_reserve/models/sofr.py)

### Structured filings and XBRL

EdgarTools' FundReport implementation (DATA-06) has richer N-PORT interpretation than Meridian's basic holdings mapper: structured derivative positions and legs, notionals, counterparties and lending flags are modeled in source using Decimal fields. This can deliver look-through research without rebuilding the schema knowledge. The inspected HTTP infrastructure also has SEC identity and throttling/retry behavior, but an initial integration should parse already retained synthetic or permitted XML locally rather than create a competing acquisition path. Existing Meridian filing identity and original document provenance remain authoritative. [source](https://github.com/dgunning/edgartools/blob/35d5e1227372626fbfe6c947fa08890aa54142bc/edgar/httprequests.py) [source](https://github.com/dgunning/edgartools/blob/35d5e1227372626fbfe6c947fa08890aa54142bc/edgar/funds/reports.py) [derivative fixtures](https://github.com/dgunning/edgartools/blob/35d5e1227372626fbfe6c947fa08890aa54142bc/tests/funds/test_fundreports_derivatives.py)

Arelle (DATA-07) can independently validate XBRL contexts, units, dimensions and taxonomy relations. This addresses a different problem from HTTP ingestion or extracting company-fact JSON. It should return evidence about comparability and validation failures, not silently replace the chosen financial statement fact. A bounded offline worker with a pinned taxonomy cache is preferable to uncontrolled taxonomy/network resolution. The Apache-2.0 core license does not establish a uniform license for every bundled plugin and dependency. [source](https://github.com/Arelle/Arelle/blob/8e8396d6baf62368510c302998331cfb0627ab85/arelle/ModelXbrl.py) [source](https://github.com/Arelle/Arelle/blob/8e8396d6baf62368510c302998331cfb0627ab85/tests/unit_tests/arelle/test_modelxbrl.py)

### Government-data coverage still requiring discovery

The concrete acquisition candidates here cover ECB, IMF, FRED/ALFRED, New York Fed and SEC structured reports. This pass does not claim source-level validation of every FINRA, Treasury, CFTC, CBOE, BLS, BEA, EIA, OECD or Ken French adapter. Those remain discovery leads. A later provider batch should start with one demanded dataset and its data rights, point-in-time semantics, pagination and publication calendar, then reuse a reviewed upstream implementation if it materially reduces that work.

## Pass E — Institutional financial connectivity

### Extend the existing FIX foundation

Meridian's read-only FIX adapter already delegates session sequencing, logon, resend and message dictionaries to QuickFIX/n. It retains responsibility for account/currency admission, exact decimal interpretation, execution identity, corrections and durable journal replay. Outbound application messages are refused. The upstream Session and session-resend tests support retaining this boundary. [source](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/QuickFIXn/Session.cs) [source](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/UnitTests/SessionCmeEnhancedResendTest.cs)

The current Meridian README requires an external tunnel for encrypted transport; its session options do not expose TLS. Upstream SslStreamFactory supplies authenticated client/server streams and certificate validation facilities. A bounded extension could configure those facilities, reject invalid peer identity, preserve normal sequence/journal recovery and give operators actionable certificate errors. Acceptance must use synthetic loopback peers, including wrong host, untrusted/expired certificates, reconnect and cancellation. First verify the exact existing 1.14.1 API; do not use a development-head inspection as a reason to upgrade automatically. [source](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/QuickFIXn/Transport/SslStreamFactory.cs) [TLS test source](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/UnitTests/SslStreamFactoryTest.cs)

The QuickFIX license is a named custom permissive license with acknowledgment and naming conditions. Calling it simply BSD would obscure obligations. Existing third-party records need to retain the exact text for the incorporated package.

### Select one exchange client for one named venue

CCXT contains native C# implementations; Python is not automatically required. Its inspected Kraken adapter covers metadata, account history and ledger/trade operations, while a native throttler implements request budgets. Dynamic dictionaries, venue-specific precision, pagination and missing capability outcomes still require typed Meridian admission. The inspected C# manifest uses a wildcard Newtonsoft.Json dependency, which must be resolved and pinned before adoption. [source](https://github.com/ccxt/ccxt/blob/a0ac70d6ff40c0b891efcd53d27bb70377810209/cs/ccxt/exchanges/kraken.cs) [source](https://github.com/ccxt/ccxt/blob/a0ac70d6ff40c0b891efcd53d27bb70377810209/cs/ccxt/base/Throttler.cs) [package manifest](https://github.com/ccxt/ccxt/blob/a0ac70d6ff40c0b891efcd53d27bb70377810209/cs/ccxt/ccxt.csproj)

CryptoExchange.Net supplies an alternative native shared lifecycle/rate-limit base. Its RateLimitGate and tests cover weighted guards and wait/fail behavior. Current 13.1.0 source includes newer Microsoft.Extensions/System.Text.Json dependencies even on some earlier runtime targets; compatibility must be measured against Meridian's package graph. ExchangeSharp supplies another decimal-based native abstraction but brings a different legacy transport/dependency surface. These are competing choices, not a reason to acquire all three. [source](https://github.com/JKorf/CryptoExchange.Net/blob/3580b944048af70a754ce842ab1fd5ddca520061/CryptoExchange.Net/RateLimiting/RateLimitGate.cs) [source](https://github.com/JKorf/CryptoExchange.Net/blob/3580b944048af70a754ce842ab1fd5ddca520061/CryptoExchange.Net.UnitTests/RateLimitTests.cs) [source](https://github.com/DigitalRuby/ExchangeSharp/blob/7aebe46b6485ec2ab7679645e8f86c57c28e5d14/src/ExchangeSharp/API/Exchanges/_Base/ExchangeAPI.cs)

Start with read-only balances, activity, fees and positions for one specifically required venue. Require account identity, valuation currency, decimal token preservation, transfer/trade distinction, fee currency and incomplete-history outcomes. A connector's order methods do not authorize order routing through Meridian.

### Reuse tests and concepts where production replacement adds little

Hummingbot's AsyncThrottler has weighted linked pools under a common coordination mechanism. Meridian already has weighted short/daily admission, shared credential/quota groups, cancellation and cooldown tests in [RateLimiter](../../../src/Meridian.Infrastructure/Adapters/Core/RateLimiting/RateLimiter.cs) and [shared-budget tests](../../../tests/Meridian.Tests/Infrastructure/Providers/SharedProviderRequestBudgetTests.cs). Upstream fixtures are useful only where they add independent overlapping-budget coverage; they do not justify rebuilding the limiter. Porting the idea independently is architectural inspiration; copying permitted fixtures with attribution is selective source reuse; importing the entire bot runtime is a much larger choice. No latency or throughput improvement is established here. [source](https://github.com/hummingbot/hummingbot/blob/3351adad0a09f6a57a202219d3e52fe794672421/hummingbot/core/api_throttler/async_throttler.py) [source](https://github.com/hummingbot/hummingbot/blob/3351adad0a09f6a57a202219d3e52fe794672421/test/hummingbot/core/api_throttler/test_async_throttler.py)

ib_async's client distinguishes TCP connection from protocol readiness and has tests around nextValidId/accounts sequencing. That supports synthetic cross-client handshake/recovery checks of Meridian's existing IB gateway, rather than replacing it. Pin the IB protocol version and separately review IBKR artifact terms. vn.py's BaseGateway defines event/lifecycle expectations, but inspecting that base class does not certify an individual regional brokerage gateway. [source](https://github.com/ib-api-reloaded/ib_async/blob/a99250062f825edf9bf273e041183220039eab10/ib_async/client.py) [source](https://github.com/ib-api-reloaded/ib_async/blob/a99250062f825edf9bf273e041183220039eab10/tests/test_client_session_properties.py) [source](https://github.com/vnpy/vnpy/blob/c521d911ad326dadb7b987a5adab209dedcc25c5/vnpy/trader/gateway.py)

**StockSharp current-source incorporation is rejected.** The repository's current custom license notice states a proprietary distribution model controlled by its EULA. Meridian's optional runtime registration marker does not prove deployment rights or that a licensed adapter exists. An earlier permissive release, if desired, would require a separate exact-version and provenance review.

## Pass M — Exchange calendars and financial reference data

Meridian already separates local operational scheduling from provider-supplied calendar evidence. Its optional XNYS differential script pins exchange_calendars 4.13.4 and rejects runtime/version/boundary failures; tests deliberately introduce mismatches. That is meaningful implemented verification and should be reused.

The next acquisition is **international, versioned calendar snapshots** through the existing ITradingCalendarProvider contract. Upstream exchange_calendars includes historical holidays and ad-hoc closures; pandas_market_calendars additionally provides useful trading-time history and interruption modeling. Snapshot identity needs venue, timezone, session date, UTC open/close/break intervals, source version and effective range. Trading sessions and settlement business days are distinct domains and must not be silently substituted. [source](https://github.com/gerrymanoim/exchange_calendars/blob/eb6e13dbd430ab3dfc9770d19a419defa99b626f/exchange_calendars/exchange_calendar_xnys.py) [source](https://github.com/gerrymanoim/exchange_calendars/blob/eb6e13dbd430ab3dfc9770d19a419defa99b626f/tests/test_xnys_calendar.py) [source](https://github.com/rsheftel/pandas_market_calendars/blob/4d7203ee8f94345d74abd191eca4a066f4dd6d11/pandas_market_calendars/market_calendar.py) [source](https://github.com/rsheftel/pandas_market_calendars/blob/4d7203ee8f94345d74abd191eca4a066f4dd6d11/tests/test_nyse_calendar.py)

The two Python calendar families have common historical roots; agreement between them is not fully independent proof. Exchange-published notices remain important adjudication evidence for financially consequential discrepancies. Tests must include daylight-saving transitions, overnight sessions, exceptional closures, early closes and a deliberately wrong closure.

The current script prints a JSON result but does not itself attach retained evidence to a research run. A narrowly scoped follow-up can persist a receipt with Meridian revision, external package version, parameters, bounded input digest and differences. This would expose model/data drift and support reproducibility without making the Python environment a startup dependency.

OpenFIGI's official Python example demonstrates mapping and search wire shapes, but lacks the operational bounds of Meridian's existing client. It is an architectural/API reference, not a package to import. External identifiers remain observations attached to governed canonical identities; a successful mapping does not authorize replacement of established instrument economics. [source](https://github.com/OpenFIGI/api-examples/blob/56a0f365185f6ef42d0190407470f76d216b8a55/python/example.py)

Skender indicators are already integrated. Current upstream RSI source and test coverage can support a separate migration study, but its changed namespace/API and net10/net11 target set mean the source head is not a drop-in substitute for 2.7.4. TA-Lib's RSI implementation and regression test can supply an independent numerical comparison if warmup, Wilder initialization, missing values and session sampling are aligned. Differences should be explained, not averaged away. [source](https://github.com/facioquo/stock-indicators-dotnet/blob/0b875b4e1c94c94ae4e32efc47c18207cdf2abac/src/Indicators/r-s/Rsi/Rsi.Series.cs) [source](https://github.com/facioquo/stock-indicators-dotnet/blob/0b875b4e1c94c94ae4e32efc47c18207cdf2abac/tests/Library/Indicators/r-s/Rsi/RsiSeriesTests.cs) [source](https://github.com/TA-Lib/ta-lib/blob/aec670e6080ceffd5555be90bee1a66660b38e01/src/ta_func/ta_RSI.c) [source](https://github.com/TA-Lib/ta-lib/blob/aec670e6080ceffd5555be90bee1a66660b38e01/src/tools/ta_regtest/ta_test_func/test_rsi.c)

## Pass Q — Financial interoperability and standardized exchange

**OFX:** Meridian already has a bounded SGML/XML statement import path. Its implementation was not copied from LibOFX, and future documentation must preserve that distinction. The inspected LibOFX transaction code handles FITID, replacement/deletion corrections, posted/user/availability dates, currency and original currency. Those are good independent semantic comparisons for synthetic statements. Source numeric representation and rounding need review before comparing only aggregate totals. [source](https://github.com/libofx/libofx/blob/ea5d1cb71a6319b689a87249d53c96f719821113/lib/ofx_container_transaction.cpp)

LibOFX's inspected source is GPL-2.0-or-later and its default-branch activity is substantially older than the other candidates. A separately invoked binary does not automatically remove distribution obligations. A user-installed, offline verifier remains conditional on explicit distribution review, bounded file/process access and demonstrated detection of an intentionally changed correction or monetary token. No claim of modern parser robustness follows merely from a repository of malformed sample files.

**FinTS:** python-fints supplies banking dialog, statement and resume/TAN-related state. It also contains payment capabilities. An acquisition should expose only read-only accounts/statements and preserve the authorized interaction boundary; a worker is not permission to invoke other operations. Product registration, credentials, bank compatibility, LGPL-3.0-or-later obligations and operator demand are adoption prerequisites. Financial timestamps and identifiers need explicit normalization into existing reconciliation contracts. [source](https://github.com/raphaelm/python-fints/blob/eda20b4fec2e612dc7942234884be2e8c4fe632f/fints/client.py) [source](https://github.com/raphaelm/python-fints/blob/eda20b4fec2e612dc7942234884be2e8c4fe632f/tests/test_client.py)

**SDMX:** exchange of economic series requires dimensions, units, observation status and period meaning in addition to numeric values. Lossless import/export should retain raw structure references and a mapping receipt; round-trip value equality alone cannot detect a lost scale or frequency. This is the strongest reusable standardized-data extension identified by this lane.

**FIX:** normalized drop-copy observations and sequence state are already present. Retaining original message and admission evidence is more useful than introducing an application-specific trade export that discards ExecID/correction semantics.

Arrow interoperability and accounting-engine interchange are covered by other investigation lanes. This lane does not duplicate their assessments or propose unstructured document/OCR ingestion.

## Pass S — Licensing, supply chain and operational boundaries

| Topic | Finding | Required action before implementation |
|---|---|---|
| OpenBB/OpenBQ transition | Inspected current commit is Apache-2.0; older AGPL code is not retroactively relicensed | Pin exact package/source; retain LICENSE/NOTICE and verify provider/transitive packages |
| StockSharp | Current proprietary custom notice/EULA prevents assuming OSS rights | Reject current incorporation until rights are independently established |
| QuickFIX/n | Named custom permissive license includes acknowledgment/name restrictions | Preserve exact notice and distribution acknowledgment |
| Arelle | Apache-2.0 core; plugin/dependency licenses vary | Inventory only the chosen distribution and plugin set |
| pandas_market_calendars | MIT root with retained Apache-derived notices | Preserve both applicable notices |
| python-fints | LGPL-3.0-or-later | Review worker/library modifications and intended distribution |
| LibOFX | GPL-2.0-or-later source | Explicit combined-work/distribution review; no isolation exemption assumed |
| CCXT C# | Wildcard transitive Newtonsoft.Json in inspected manifest | Produce reviewed lock and verify package/source provenance |
| CryptoExchange.Net | Newer transitive runtime package versions | Resolve compatibility before dependency addition |
| IBKR and exchange gateways | OSS client license is separate from vendor protocol/service terms | Review exact artifacts and institution permissions |
| Market and economic data | Software license does not grant underlying data rights | Record source attribution, access and redistribution conditions per dataset |

The investigation reads normal TLS/session APIs and secure configuration expectations; it does not assess cryptographic algorithms or attempt to defeat protections. Security work required for any selected connector is standard implementation hardening: protect credentials, bound response/process resources, redact sensitive logs, validate identities and fail explicitly.

Optional workers must have typed schemas, exact version receipts, cancellation, time/output/memory limits and actionable unavailable outcomes. None may overwrite instruments, ledger entries or reconciled positions. Observed data, projections, synthetic fixtures and independent comparison results need distinct provenance. A provider outage must not prevent the core workstation from starting.

## Pass R — Application integration and operator value

Reuse Meridian's existing provider configuration, capability discovery, research results and reconciliation surfaces. A usable provider acquisition needs the supported dataset, credentials/configuration where applicable, freshness/status, source observation date, unit, normalization, errors and version provenance visible in the existing workflow.

A research curve view should distinguish requested date from source date and par from spot/forward measures. A filing look-through view should show underlying document/CIK and derivative leg/currency/counterparty evidence before proposing canonical mappings. A calendar comparison should show the conflicting interval and version pair, not a generic healthy badge. FIX transport diagnostics should identify unavailable certificates and readiness without exposing secrets.

These are integration requirements, not UI work delivered by this lane. There is no justification to import a competing upstream frontend or add a new primary navigation section merely because a library was acquired.

## Pass T — Cross-domain proposals derived from inspected source

1. **Normalization drift receipts.** Compare native New York Fed/FRED output with pinned alternative transformations on retained synthetic payloads. Detect lost revision fields, unit changes, duplicate collapse and changed date selection separately from numeric differences. This derives directly from the observed OpenBB SOFR/ECB transformation behavior.
2. **Calendar impact analysis.** Attach a changed-calendar receipt to affected accrual, settlement and research windows, leaving governed schedules unchanged pending review. Reuse the existing comparator and upstream session generation.
3. **Structured filing identity reconciliation.** Preserve derivative legs, LEIs, source identifiers and report dates from EdgarTools; compare with Security Master evidence while reporting unresolved identities. Rich parsing becomes useful across portfolio look-through and concentration research without auto-authorizing new economics.
4. **Financial fact comparability evidence.** Arelle verifies that two apparently equal figures have compatible contexts, units and dimensions before performance or fundamental workflows treat them as a time series.
5. **Provider conformance scenarios.** Reuse weighted throttler, IB handshake and malformed OFX scenarios to test Meridian's actual SDK boundaries. These would turn upstream operational knowledge into reproducible engineering evidence.

These are proposals backed by specific source behavior, not claims of newly implemented capabilities.

## Inspected component inventory

The exact source files, full SHAs, test/package paths, maintenance timestamps and per-component validation gates are in the candidate JSON.

| ID | Project and component | Inspected commit | License | Recommendation |
|---|---|---|---|---|
| DATA-01 | OpenBB: Provider Fetcher extension contract | `97d575ea3601` | Apache-2.0 | Use as an architectural reference |
| DATA-02 | OpenBB: ECB yield-curve fetcher | `97d575ea3601` | Apache-2.0 | Integrate through an external worker |
| DATA-03 | OpenBB: IMF economic-indicator and dimension modeling | `97d575ea3601` | Apache-2.0 | Integrate through an external worker |
| DATA-04 | OpenBB: Federal Reserve SOFR fetcher | `97d575ea3601` | Apache-2.0 | Use as an independent verification engine |
| DATA-05 | OpenBB: FRED release-table fetcher | `97d575ea3601` | Apache-2.0 | Integrate through an external worker |
| DATA-06 | edgartools: Structured N-PORT derivative and securities-lending interpretation | `35d5e1227372` | MIT | Integrate through an external worker |
| DATA-07 | Arelle: XBRL semantic and taxonomy validation | `8e8396d6baf6` | Apache-2.0 core; separately licensed dependencies and plugins | Use as an independent verification engine |
| DATA-08 | exchange_calendars: Exchange-session and ad-hoc closure calendars | `eb6e13dbd430` | Apache-2.0 | Integrate through an external worker |
| DATA-09 | pandas_market_calendars: Trading-time history and interruption model | `4d7203ee8f94` | MIT with retained Apache-2.0-derived source notices | Use as an independent verification engine |
| DATA-10 | ta-lib: RSI and technical-indicator reference calculations | `aec670e6080c` | BSD-3-Clause | Use as an independent verification engine |
| DATA-11 | stock-indicators-dotnet: RSI series and streaming indicator APIs | `0b875b4e1c94` | Apache-2.0 | Integrate as a library |
| DATA-12 | api-examples: Mapping/search wire examples | `56a0f365185f` | Apache-2.0 | Use as an architectural reference |
| DATA-13 | sdmx: SDMX information model and client | `beaac45bd1e8` | Apache-2.0 | Integrate through an external worker |
| DATA-14 | fredapi: ALFRED first-release and as-of helpers | `d0a0ba3001eb` | Apache-2.0 | Use as an independent verification engine |
| DATA-15 | quickfixn: FIX session recovery and authenticated stream support | `87a13bb25afd` | QuickFIX Software License 1.0 (acknowledgment and naming clauses) | Integrate as a library |
| DATA-16 | ccxt: Native C# exchange metadata and account-history adapters | `a0ac70d6ff40` | MIT | Defer |
| DATA-17 | hummingbot: Weighted linked-pool throttling | `3351adad0a09` | Apache-2.0 | Use as an architectural reference |
| DATA-18 | StockSharp: Message-adapter framework (licensing blocked) | `085fc220d657` | Proprietary StockSharp Custom License Notice; website EULA controls | Reject |
| DATA-19 | ExchangeSharp: Native exchange abstraction and order-book models | `7aebe46b6485` | MIT | Defer |
| DATA-20 | ib_async: IBKR session-readiness and request sequencing | `a99250062f82` | BSD-2-Clause; IBKR protocol artifacts have separate terms | Use as an independent verification engine |
| DATA-21 | CryptoExchange.Net: RateLimitGate and shared native client lifecycle | `3580b944048a` | MIT | Defer |
| DATA-22 | vnpy: BaseGateway event and adapter contracts | `c521d911ad32` | MIT core; gateway/vendor licenses separate | Use as an architectural reference |
| DATA-23 | python-fints: FinTS read-only banking statements and dialog resume | `eda20b4fec2e` | LGPL-3.0-or-later | Defer |
| DATA-24 | libofx: OFX transaction semantics as independent reference | `ea5d1cb71a63` | GPL-2.0-or-later in inspected transaction parser | Use as an independent verification engine |

## Ranked opportunities and coherent batches

Weights follow the requested acceleration 20%, user value 20%, correctness 15%, expansion 10%, compatibility 10%, maintainability 10%, licensing 5%, readiness 5% and performance 5%. Each factor is a subjective 1–5 judgment. The displayed result is weighted points out of 100, **not measured ROI, confidence or feasibility certification**. Effort ranges cover integration and focused validation by an engineer familiar with Meridian; they exclude provider contracts, independent review waiting time and production rollout.

| Opportunity | Scope | Score / 100 | Estimated effort, unmeasured | Recommendation |
|---|---|---:|---|---|
| DATA-OP-10 | Use QuickFIX/n authenticated transport in the existing read-only drop-copy adapter | 87 | 4–8 engineer-days | Proposed security-sensitive batch; independent human review |
| DATA-OP-04 | Extend EDGAR fund look-through to structured derivative legs and securities lending | 81 | 8–15 engineer-days | Proposed subsequent batch |
| DATA-OP-05 | Certify XBRL fact context, unit and dimensional comparability | 80 | 8–15 engineer-days | Proposed subsequent batch |
| DATA-OP-02 | Acquire IMF macro panels with retained dimensions and revision metadata | 79 | 8–15 engineer-days | Proposed subsequent batch |
| DATA-OP-06 | Export international exchange-session snapshots into existing provider calendar contracts | 79 | 5–10 engineer-days | Proposed subsequent batch |
| DATA-OP-08 | Compare indicator mathematics across Skender and TA-Lib on synthetic histories | 79 | 3–6 engineer-days | Proposed subsequent batch |
| DATA-OP-07 | Retain calendar-comparison receipts and expose version drift | 78 | 3–6 engineer-days | Proposed subsequent batch |
| DATA-OP-16 | Verify overlapping provider rate budgets using upstream throttling scenarios | 78 | 2–5 engineer-days | Proposed engineering-only batch |
| DATA-OP-17 | Detect economic-source normalization drift without replacing native providers | 78 | 3–5 engineer-days | Proposed test-only batch |
| DATA-OP-09 | Evaluate incremental indicator state before upgrading the existing library | 77 | 5–10 engineer-days | Benchmark before adoption |
| DATA-OP-11 | Add one crypto venue through a shared native client foundation | 76 | 8–14 engineer-days | Defer until named venue and dependency lock review |
| DATA-OP-12 | Normalize exchange trade, fee and ledger history with CCXT's C# adapter | 75 | 10–18 engineer-days | Defer until venue demand |
| DATA-OP-14 | Acquire FinTS statements through a read-only optional worker | 75 | 12–20 engineer-days | Defer pending institution demand and LGPL distribution review |
| DATA-OP-15 | Differentially verify OFX correction identity, dates and monetary precision | 75 | 5–10 engineer-days | Defer integration until GPL review; native fixtures can proceed |
| DATA-OP-01 | Import ECB research yield curves with explicit curve type and source date | 74 | 6–12 engineer-days | Proposed subsequent batch |
| DATA-OP-13 | Cross-check IBKR handshake and reconnect evidence with an independent client | 74 | 4–8 engineer-days | Proposed test-only batch after protocol-version review |
| DATA-OP-03 | Add FRED release-table discovery without replacing native vintage snapshots | 71 | 4–8 engineer-days | Proposed subsequent batch |

Four coherent follow-up batches emerge:

- **Structured research evidence:** EdgarTools richer N-PORT interpretation plus optional Arelle verification, using retained files and source-aware output. Do not combine with broad provider HTTP replacement.
- **Macroeconomic and curve acquisition:** one IMF or ECB dataset first; typed units/dimensions, retained raw evidence, explicit missing/version outcomes. Add FRED release discovery only where it improves the same research workflow.
- **Calendar and numerical reproducibility:** retained XNYS comparison receipts, one international calendar and bounded indicator differentials. Existing libraries remain optional verification dependencies.
- **Institutional read-only connectivity hardening:** QuickFIX/n authenticated transport and diagnostics; keep economic admission and application-message refusal unchanged. A named crypto venue is a separate future batch with its own dependency decision.

The highest numeric score in this lane is FIX authenticated transport, but its operator need, exact pinned API and security review must be established before selection. Scores do not override unmet licensing or architecture prerequisites. No proposed worker has been implemented here.

## Validation, performance and independent review

**Executed and passed for this research deliverable:** JSON parsing for both registers; 24 unique candidates across 20 repositories and 17 unique opportunities; all 25 candidate fields and 13 required opportunity fields; allowed recommendation values; immutable 40-character commit references; candidate/opportunity ID consistency; all 17 weighted scores independently recomputed; all Meridian evidence files and local Markdown links resolved; and formatting/whitespace checks. Every listed upstream implementation/test/package source was confirmed present in the retrieved source evidence. These checks validate the assessment structure and references, not the proposed integrations.

**Inspected but not executed:** the listed upstream tests and Meridian focused test implementations. **Not attempted:** live provider/broker connectivity, package installation, full transitive vulnerability/license audit, Windows/WPF validation, database changes, benchmarks and production financial acceptance. This documentation-only lane does not claim those outcomes.

No startup, memory, throughput, installation-size or maintenance improvement was measured. Effort avoidance estimates describe plausible original parser, model, protocol or test work avoided; they are not recorded engineering time. Binary floating-point conversions remain approximate unless explicitly validated against an independent decimal expectation. Native integration is not inherently faster than a worker; measure representative total runtime including serialization before claiming an advantage.

Independent review must confirm exact adopted package/source and license, economic units and dates, unsupported outcomes, raw-evidence preservation, synthetic discrepancy detection and optional-runtime failure behavior. Financially consequential implementation belongs at Level 2 or higher under the current repository governance. Proposed external calculations and imported observations remain evidence or research output; Meridian retains authority over canonical identities, governed economics, ledger postings, reconciled state, permissions and approvals.

## Handoff to implementation owners

The register records already implemented foundations, proposed additions, deferred choices and rejected current StockSharp incorporation. No candidate marked for a library or worker is an authorization to skip its recorded prerequisites. Select one concrete workflow, verify the exact distribution to be incorporated, demonstrate independent synthetic expectations and preserve an explicit unavailable result.

The parent assessment owns aggregate strategic prioritization, production changes, validation execution, third-party notices, commit and draft PR. This lane owns only this report and its two JSON files.
